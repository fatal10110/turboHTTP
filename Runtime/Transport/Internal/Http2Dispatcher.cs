using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// Sends a request on an HTTP/2 connection: one the manager already holds, or one just dialed that negotiated
    /// <c>h2</c> (<see cref="HandOffToHttp2Async"/>). Which connection a request uses is decided by the caller
    /// (<see cref="RawSocketTransport"/> directly, <see cref="Proxy.ProxyDispatcher"/> through a tunnel). Has no mutable
    /// state; one per transport, shared by its concurrent dispatches.
    /// </summary>
    internal sealed class Http2Dispatcher
    {
        private readonly Http2ConnectionManager _h2Manager;
        private readonly Http2HandOff _h2HandOff;
        // The transport lifetime, cancelled first by its Dispose (#858).
        private readonly CancellationToken _lifetimeToken;

        internal Http2Dispatcher(
            Http2ConnectionManager h2Manager,
            Http2HandOff h2HandOff,
            CancellationToken lifetimeToken)
        {
            _h2Manager = h2Manager;
            _h2HandOff = h2HandOff;
            _lifetimeToken = lifetimeToken;
        }

        /// <summary>
        /// The connection a request may use at once, or null when it has to dial, or to wait for a dial or for the
        /// peer's SETTINGS acknowledgment (RawSocketTransport.DispatchAttemptAsync then decides again). Claims nothing.
        /// </summary>
        internal Http2Connection FindReusableHttp2(RouteKey route)
        {
            if (_h2Manager.RequiresHttp11(route))
                return null;

            var connection = _h2Manager.GetIfExists(route);
            var acknowledged = connection?.SettingsAcknowledged;
#pragma warning disable RS0030 // Completed: Result never blocks.
            return acknowledged != null && acknowledged.IsCompleted && acknowledged.Result ? connection : null;
#pragma warning restore RS0030
        }

        /// <summary>
        /// Dispatches on an HTTP/2 connection. After a failure the connection is evicted (instance-exact)
        /// only when it no longer accepts streams; a stream-scoped failure leaves it and its other streams
        /// in place (RFC 9113 Section 5.4.2). <paramref name="inTunnel"/>: the connection runs through a CONNECT
        /// tunnel, so a caller <c>Proxy-Authorization</c> is not sent (#834).
        /// </summary>
        internal async Task DispatchOnH2ConnectionAsync(
            Http2Connection connection,
            UHttpRequest request,
            bool inTunnel,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken)
        {
            try
            {
                await StartOnH2Connection(connection, request, inTunnel, handler, context, ct, callerToken)
                    .ConfigureAwait(false);
            }
            catch (Exception) when (!connection.AcceptsNewStreams)
            {
                _h2Manager.EvictIfUnusable(connection);
                throw;
            }
        }

        // The lifetime token lets a body cancelled by Dispose after the response started report a network error, not
        // the deadline (#1338).
        internal Task StartOnH2Connection(
            Http2Connection connection,
            UHttpRequest request,
            bool inTunnel,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken) =>
            connection.DispatchAsync(
                request,
                handler,
                context,
                ct,
                callerToken,
                _lifetimeToken,
                signalExpectationFailedRetry: true,
                omitProxyAuthorization: inTunnel);

        /// <summary>
        /// Sends <paramref name="request"/> on the HTTP/2 connection made from <paramref name="lease"/>,
        /// which negotiated h2: the one hand-off of a direct dial and a CONNECT tunnel, first attempt and
        /// stale retry alike (<see cref="Http2HandOff.PublishAsync"/>, #826). Owns
        /// <paramref name="lease"/> and both claims from the call on; the stale retry passes none.
        /// <para>
        /// The request goes out before the server has answered the preface (#714). A connection that fails
        /// before the server's SETTINGS (closed at once, not HTTP/2) is still a failed dial: the request moves
        /// to another published connection when it may be sent again, else it fails with the cause and is
        /// not replayed on a new dial.
        /// </para>
        /// </summary>
        internal async Task HandOffToHttp2Async(
            ConnectionLease lease,
            bool holdPermitUntilPublished,
            RouteKey route,
            Http2ConnectionManager.ExtraDialClaim extraDial,
            Http2ConnectionManager.ColdDialClaim coldDial,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken)
        {
            bool hasFallback = extraDial != null;
            var dialedStream = lease.Connection.Stream;
            var connection = await _h2HandOff.PublishAsync(
                    lease,
                    holdPermitUntilPublished,
                    route,
                    extraDial,
                    coldDial,
                    request,
                    context,
                    ct)
                .ConfigureAwait(false);
            Http2RetryableRequestException failure = null;
            try
            {
                // The saturated connection can still take this request, so it is not risked on the new one. When
                // the new one failed, the dispatch below reports the request as not sent.
                if (hasFallback)
                    await Http2HandOff.WaitToJoinAsync(connection, request, context, ct).ConfigureAwait(false);

                await DispatchOnH2ConnectionAsync(connection, request, route.IsTunnel, handler, context, ct, callerToken)
                    .ConfigureAwait(false);
                return;
            }
            // Only for the connection this request dialed: on another request's connection a failure follows the
            // normal retry rules (RawSocketTransport.DispatchAsync).
            catch (Exception ex) when (
                connection.HandshakeFailure != null &&
                connection.RunsOver(dialedStream) &&
                (failure = Http2ReplayPolicy.FindH2Retryable(ex)) != null)
            {
                // Handled below, outside the clause.
            }

            // Not processed means not sent here (the server's SETTINGS never arrived, so no stream was refused):
            // even a one-shot body was not opened.
            if (failure.RequestNotProcessed || Http2ReplayPolicy.ShouldRetryH2Request(failure, request, attempt: 0, ct))
            {
                var fallback = await _h2HandOff.JoinFallbackAsync(
                        _h2HandOff.GetAcceptingConnection(route),
                        route,
                        request,
                        context,
                        ct)
                    .ConfigureAwait(false);
                if (fallback != null)
                {
                    context.RecordEvent(hasFallback ? "TransportH2ExtraDialFallback" : "TransportH2DialFallback");
                    await DispatchOnH2ConnectionAsync(fallback, request, route.IsTunnel, handler, context, ct, callerToken)
                        .ConfigureAwait(false);
                    return;
                }
            }

            throw new UHttpException(connection.HandshakeFailure);
        }
    }
}
