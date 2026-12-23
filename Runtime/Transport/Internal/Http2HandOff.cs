using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// The one hand-off of a connection that negotiated <c>h2</c> to the
    /// <see cref="Http2ConnectionManager"/> (#826), for a direct dial and a CONNECT tunnel, on the first
    /// attempt and on the HTTP/1.1 stale retry alike, plus the fallback when a dial or its HTTP/2
    /// preface failed. A failed preface falls back to a connection for the same key the platform
    /// already validated (another request's, or the saturated one an extra dial would have queued on),
    /// never to the failed one (#238, #736, #1180).
    /// </summary>
    internal sealed class Http2HandOff
    {
        private readonly Http2ConnectionManager _manager;

        internal Http2HandOff(Http2ConnectionManager manager)
        {
            _manager = manager;
        }

        /// <summary>
        /// Publishes the connection of <paramref name="lease"/> as an HTTP/2 connection for
        /// <paramref name="host"/>:<paramref name="port"/> (through
        /// <paramref name="proxyHost"/>:<paramref name="proxyPort"/> when the proxy host is set) and
        /// returns the connection the request is sent on: the published one, an existing one the
        /// manager returned instead, or, when the preface could not be written (the server's answer is not
        /// awaited, #714) and the request was not cancelled, the fallback of
        /// <see cref="FallBackAfterFailedDial"/> once <paramref name="request"/> may join it
        /// (<see cref="JoinFallbackAsync"/>). Throws that failure when there is no fallback.
        /// <para>
        /// Owns <paramref name="lease"/>, <paramref name="extraDial"/> and <paramref name="coldDial"/>
        /// from the call on (the caller clears its references first): the lease is disposed and both
        /// claims are released exactly once on every path, before this returns. With
        /// <paramref name="holdPermitUntilPublished"/> the per-host permit stays held until the
        /// connection is published or its preface failed (the direct dial, #736); otherwise it is
        /// released at once (<see cref="ConnectionLease.TransferOwnership"/>, the CONNECT tunnel).
        /// The stale retry passes no claims: its dial was never claimed.
        /// </para>
        /// </summary>
        internal async Task<Http2Connection> PublishAsync(
            ConnectionLease lease,
            bool holdPermitUntilPublished,
            string host,
            int port,
            string proxyHost,
            int proxyPort,
            Http2ConnectionManager.ExtraDialClaim extraDial,
            Http2ConnectionManager.ColdDialClaim coldDial,
            UHttpRequest request,
            RequestContext context,
            CancellationToken ct)
        {
            try
            {
                Http2Connection connection;
                try
                {
                    try
                    {
                        context.RecordEvent(proxyHost == null ? "TransportH2Init" : "TransportProxyH2Init");
                        if (holdPermitUntilPublished)
                            lease.DetachConnection();
                        else
                            lease.TransferOwnership();

                        var stream = lease.Connection.Stream;
                        if (proxyHost == null)
                        {
                            connection = await _manager.GetOrCreateAsync(host, port, stream, ct)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            connection = await _manager.GetOrCreateAsync(host, port, proxyHost, proxyPort, stream, ct)
                                .ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        lease.Dispose();
                    }
                }
                catch
                {
                    connection = FallBackAfterFailedDial(
                        ref extraDial, ref coldDial, host, port, secure: true, context, ct, proxyHost, proxyPort);
                    connection = await JoinFallbackAsync(
                            connection, host, port, request, context, ct, proxyHost, proxyPort)
                        .ConfigureAwait(false);
                    if (connection == null)
                        throw;
                }

                _manager.ReleaseExtraDial(ref extraDial);
                _manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.Http2);
                return connection;
            }
            finally
            {
                // Only reached with a claim left when the fallback itself threw.
                _manager.ReleaseExtraDial(ref extraDial);
                _manager.CompleteColdDial(ref coldDial, FailedColdDialOutcome(ct));
            }
        }

        /// <summary>
        /// A direct dial, or with <paramref name="proxyHost"/> a CONNECT tunnel through that proxy
        /// (#1180), or the HTTP/2 preface on it failed. Completes the cold-dial claim, so the requests
        /// awaiting it dial themselves (or claim again after a cancellation), then, unless this request
        /// was cancelled or timed out, falls back to an HTTP/2 connection for the same key (origin, or
        /// origin through that proxy) another request published meanwhile (#736, #1180), or for an extra
        /// dial to the connection it would have queued on (#238). The fallback is a connection the
        /// platform already validated, never this failed one. Null when there is none: the caller
        /// rethrows the dial failure. The caller passes the result through <see cref="JoinFallbackAsync"/>
        /// before it sends the request.
        /// </summary>
        internal Http2Connection FallBackAfterFailedDial(
            ref Http2ConnectionManager.ExtraDialClaim extraDial,
            ref Http2ConnectionManager.ColdDialClaim coldDial,
            string host,
            int port,
            bool secure,
            RequestContext context,
            CancellationToken ct,
            string proxyHost = null,
            int proxyPort = 0)
        {
            _manager.CompleteColdDial(ref coldDial, FailedColdDialOutcome(ct));
            if (extraDial != null)
                return FallBackAfterFailedExtraDial(ref extraDial, context, ct);

            if (!secure || ct.IsCancellationRequested)
                return null;

            var fallback = GetAcceptingConnection(host, port, proxyHost, proxyPort);
            if (fallback != null)
                context.RecordEvent("TransportH2DialFallback");

            return fallback;
        }

        /// <summary>
        /// Waits until <paramref name="request"/> may be sent on <paramref name="fallback"/>, a connection
        /// another request dialed (<see cref="WaitToJoinAsync"/>); when that one fails first, goes on with the
        /// next one for the key. Returns null when none is left (or <paramref name="fallback"/> is null).
        /// </summary>
        internal async Task<Http2Connection> JoinFallbackAsync(
            Http2Connection fallback,
            string host,
            int port,
            UHttpRequest request,
            RequestContext context,
            CancellationToken ct,
            string proxyHost = null,
            int proxyPort = 0)
        {
            // Ends: a connection that failed no longer accepts streams, so it is never selected again.
            while (fallback != null && !await WaitToJoinAsync(fallback, request, context, ct).ConfigureAwait(false))
                fallback = GetAcceptingConnection(host, port, proxyHost, proxyPort);

            return fallback;
        }

        /// <summary>
        /// Before <paramref name="request"/> joins a connection another request dialed: a request that could
        /// not be sent again after a connection failure (<see cref="RawSocketTransport.ShouldRetryH2Request"/>)
        /// waits until the peer acknowledged our SETTINGS, so a peer that turns out not to speak HTTP/2 costs
        /// only the request that dialed it (#714). Returns false when the connection failed first: nothing was
        /// sent, and the caller looks for another one. Every other request returns true at once.
        /// </summary>
        internal static Task<bool> WaitToJoinAsync(
            Http2Connection connection,
            UHttpRequest request,
            RequestContext context,
            CancellationToken ct)
        {
            var acknowledged = connection.SettingsAcknowledged;
            if (acknowledged.IsCompleted)
                return acknowledged;

            if (request.Method.IsIdempotent() &&
                request.Content.Replayability != RequestBodyReplayability.NonReplayable)
            {
                return s_joinNow;
            }

            context.RecordEvent("TransportH2AwaitSettingsAck");
            return Http2ConnectionManager.WaitForColdDialAsync(acknowledged, ct);
        }

        private static readonly Task<bool> s_joinNow = Task.FromResult(true);

        /// <summary>A connection for the key that still accepts streams, or null (null proxy host: direct).</summary>
        internal Http2Connection GetAcceptingConnection(string host, int port, string proxyHost, int proxyPort)
        {
            return proxyHost == null
                ? _manager.GetAcceptingConnection(host, port)
                : _manager.GetAcceptingConnection(host, port, proxyHost, proxyPort);
        }

        internal static Http2ConnectionManager.ColdDialOutcome FailedColdDialOutcome(CancellationToken ct)
        {
            return ct.IsCancellationRequested
                ? Http2ConnectionManager.ColdDialOutcome.Abandoned
                : Http2ConnectionManager.ColdDialOutcome.Failed;
        }

        /// <summary>
        /// The dial of the extra connection <paramref name="extraDial"/> claimed failed (#238): unless the
        /// request was cancelled or timed out, it falls back to the connection it would have queued on
        /// with one connection per origin (a refused extra connection, e.g. by a per-client connection
        /// cap, must not fail a request the saturated connection can still serve). Releases the claim.
        /// Null when there was no claim, on cancellation, or when no connection accepts streams any more:
        /// the caller rethrows the dial failure.
        /// </summary>
        private Http2Connection FallBackAfterFailedExtraDial(
            ref Http2ConnectionManager.ExtraDialClaim extraDial,
            RequestContext context,
            CancellationToken ct)
        {
            if (extraDial == null || ct.IsCancellationRequested)
            {
                _manager.ReleaseExtraDial(ref extraDial);
                return null;
            }

            var fallback = _manager.ReleaseExtraDialAndFallBack(ref extraDial);
            if (fallback != null)
                context.RecordEvent("TransportH2ExtraDialFallback");

            return fallback;
        }
    }
}
