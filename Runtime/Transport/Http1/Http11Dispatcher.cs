#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// Sends a request over HTTP/1.1 on a leased connection, direct or through a proxy, with the one retry when a
    /// reused connection was stale, and hands the response to the handler. Owns the lease it is given until the
    /// response body source or the pool takes it. Has no mutable state; one per transport, shared by its concurrent
    /// dispatches.
    /// </summary>
    internal sealed class Http11Dispatcher
    {
        private readonly TcpConnectionPool _pool;
        // False: the transport's Dispose ends only its own work on a shared _pool (#663).
        private readonly bool _ownsPool;
        private readonly Http11StaleRetryPolicy _staleRetryPolicy;
        private readonly StreamingOptions _streamingOptions;
        private readonly ProxyConnector _proxyConnector;
        // For a stale retry whose new connection negotiated h2.
        private readonly Http2Dispatcher _h2Dispatcher;
        // The transport lifetime, cancelled first by its Dispose (#858).
        private readonly CancellationToken _lifetimeToken;

        internal Http11Dispatcher(
            TcpConnectionPool pool,
            bool ownsPool,
            StreamingOptions streamingOptions,
            ProxyConnector proxyConnector,
            Http2Dispatcher h2Dispatcher,
            CancellationToken lifetimeToken)
        {
            _pool = pool;
            _ownsPool = ownsPool;
            _staleRetryPolicy = new Http11StaleRetryPolicy(pool.ReusedConnectionFirstByteTimeout);
            _streamingOptions = streamingOptions;
            _proxyConnector = proxyConnector;
            _h2Dispatcher = h2Dispatcher;
            _lifetimeToken = lifetimeToken;
        }

        /// <summary>
        /// The one HTTP/1.1 dispatch with the stale-connection retry, for direct and proxied requests
        /// (#830). The first attempt on <paramref name="lease"/> is armed with the first-byte watchdog
        /// when that connection is reused (<see cref="Http11StaleRetryPolicy.GetFirstByteTimeout"/>). When a
        /// reused connection fails or stays silent before any response byte and the request may be
        /// replayed (RFC 9112 section 9.3.1, RFC 9110 section 9.2.2), it is sent once more on a new
        /// connection from <paramref name="route"/>; that retry is not armed (#821) and is not retried
        /// again. Owns <paramref name="lease"/> and the retry lease: each is disposed, pooled or handed
        /// to the response body exactly once. Returns a delivered result once the response reached
        /// <paramref name="handler"/> (<see cref="ReachedHandler"/>); a proxy-challenge result only for a
        /// Basic 407 consumed under <paramref name="interceptBasicProxyChallenge"/>.
        /// </summary>
        internal Task<LeaseDispatchResult> DispatchHttp11WithStaleRetryAsync(
            Http11RetryRoute route,
            ConnectionLease lease,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken callerToken,
            bool interceptBasicProxyChallenge = false) =>
            DispatchOnLeaseAsync(
                route, lease, request, handler, context, deadline, callerToken, interceptBasicProxyChallenge,
                isRetry: false);

        /// <summary>
        /// One attempt on <paramref name="lease"/>, which it owns, and, unless it <paramref name="isRetry"/>, the
        /// repeat after it.
        /// </summary>
        /// <remarks>
        /// The one async frame of the HTTP/1.1 dispatch of a request that reuses a connection (#120): it awaits the
        /// first response byte itself, between the steps of <see cref="Http11Exchange"/>. A local that lives across
        /// an await costs every request its size, so the token and the exchange options are taken again where needed.
        /// </remarks>
        private async Task<LeaseDispatchResult> DispatchOnLeaseAsync(
            Http11RetryRoute route,
            ConnectionLease lease,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken callerToken,
            bool interceptBasicProxyChallenge,
            bool isRetry)
        {
            var writeState = new Http11RequestWriteState();
            var failure = Http11AttemptFailure.Rethrow;
            try
            {
                // A per-response reader over the connection.
                var reader = new BufferedStreamReader(lease.Connection.Stream);
                ParsedResponseHead parsedHead;
                using (reader.CloseOnCancel(lease.Connection, deadline.Token))
                {
                    try
                    {
                        parsedHead = await Http11Exchange.SendRequestAsync(
                                lease.Connection.Stream,
                                reader,
                                request,
                                CreateExchangeOptions(route, lease, request, deadline, isRetry),
                                context,
                                writeState,
                                deadline.Token)
                            .ConfigureAwait(false);
                        if (parsedHead == null)
                        {
                            Exception waitFailure;
                            try
                            {
                                await Http11Exchange.WaitForFirstByteAsync(
                                        reader,
                                        CreateExchangeOptions(route, lease, request, deadline, isRetry),
                                        writeState,
                                        deadline.Token)
                                    .ConfigureAwait(false);
                                waitFailure = null;
                            }
                            catch (Exception ex)
                            {
                                waitFailure = ex;
                            }

                            parsedHead = await Http11Exchange.ReadHeadAsync(
                                    lease.Connection.Stream,
                                    reader,
                                    request,
                                    CreateExchangeOptions(route, lease, request, deadline, isRetry),
                                    context,
                                    writeState,
                                    waitFailure,
                                    deadline.Token)
                                .ConfigureAwait(false);
                        }
                    }
                    // An expired first-byte bound cancels the token too, but it is a silent connection, not a cancellation.
                    catch (Exception ex) when (
                        ConnectionCancellation.IsFailureFromCancellation(ex, deadline.Token) && !deadline.FirstByteExpired)
                    {
                        throw new OperationCanceledException(
                            "HTTP/1.1 response header read was cancelled.", ex, deadline.Token);
                    }
                }

                // Disposing the registration waits for a running callback; if the token fired after
                // the head was parsed, the connection may already be gone, so it must not reach the
                // body source or the pool.
                if (deadline.Token.IsCancellationRequested)
                {
                    parsedHead.Dispose();
                    deadline.Token.ThrowIfCancellationRequested();
                }

                LeaseDispatchResult result;
                using (parsedHead)
                {
                    SettleKeepAlive(parsedHead, request);

                    if (ShouldRetryWithoutExpectation(parsedHead, request, writeState))
                    {
                        // RFC 9110 Section 10.1.1 (#214): the 417 never reaches the handler. The head and its
                        // unread body go with this lease, which is destroyed (KeepAlive is false, the
                        // body was never sent); RawSocketTransport.DispatchAsync repeats the request without Expect.
                        throw new ExpectationFailedRetrySignal();
                    }

                    if (interceptBasicProxyChallenge && ProxyConnector.IsBasicProxyChallenge(parsedHead))
                    {
                        // The 407 never reaches the handler: the caller retries once with Basic (#236).
                        result = await ConsumeProxyChallengeAsync(parsedHead, lease, context, deadline.Token)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await DeliverResponseAsync(
                                parsedHead, lease, request, handler, context, deadline.Token, callerToken)
                            .ConfigureAwait(false);
                        context.RecordEvent("TransportComplete");
                        result = parsedHead.StatusCode == 407
                            ? LeaseDispatchResult.ProxyAuthenticationRequiredDelivered
                            : LeaseDispatchResult.ResponseDelivered;
                    }
                }

                var completedLease = lease;
                lease = null;
                return CompleteLeaseDispatch(completedLease, result);
            }
            // One filtered clause per try, not two: IL2CPP (Unity 2021.3) emits the clauses of a try that
            // has an exception filter as nested C++ try blocks, so a later clause can catch what an
            // earlier one threw (#320). The policy classifies the failure once, here, and the retry runs
            // after the try statement, outside every clause.
            catch (Exception ex) when (
                !isRetry &&
                (failure = _staleRetryPolicy.ClassifyAttemptFailure(
                    ex,
                    lease != null && lease.Connection.IsReused,
                    request,
                    writeState,
                    deadline.Token)) != Http11AttemptFailure.Rethrow)
            {
                if (failure == Http11AttemptFailure.CommittedNonReplayableBody)
                    throw Http11StaleRetryPolicy.CreateCommittedNonReplayableBodyFailure(ex);

                lease.Dispose();
                lease = null;
            }
            finally
            {
                lease?.Dispose();
            }

            // In a method of its own: what only the retry needs adds nothing to the state of every request (#120).
            return await RetryOnFreshConnectionAsync(
                    route, request, handler, context, deadline, callerToken, interceptBasicProxyChallenge)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The one repeat of <see cref="DispatchHttp11WithStaleRetryAsync"/>, on a new connection from
        /// <paramref name="route"/>, once the first attempt ended and its lease is disposed.
        /// </summary>
        private async Task<LeaseDispatchResult> RetryOnFreshConnectionAsync(
            Http11RetryRoute route,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken callerToken,
            bool interceptBasicProxyChallenge)
        {
            // The first-byte bound cancelled the request's token to end the silent read: the retry gets a new
            // one under the same deadline (#823).
            if (deadline.FirstByteExpired)
                deadline.RenewAfterFirstByteExpiry();
            var ct = deadline.Token;

            context.RecordEvent("TransportRetryStale");
            context.RecordEvent(route.ViaProxyConnection ? "TransportProxyConnecting" : "TransportConnecting");

            ConnectionLease freshLease = null;
            try
            {
                freshLease = await route.AcquireFreshLeaseAsync(_pool, _proxyConnector, context, ct)
                    .ConfigureAwait(false);

                if (route.NegotiatedHttp2(freshLease, _proxyConnector))
                {
                    // The same hand-off as the first attempt; no claims, since this dial was never
                    // claimed (the first attempt's were released when it went HTTP/1.1).
                    await _h2Dispatcher.HandOffToHttp2Async(
                            OwnedReference.Take(ref freshLease),
                            holdPermitUntilPublished: !route.ViaProxyConnection,
                            route.BuildHttp2RouteKey(_proxyConnector),
                            extraDial: null,
                            coldDial: null,
                            request,
                            handler,
                            context,
                            ct,
                            callerToken)
                        .ConfigureAwait(false);
                    return LeaseDispatchResult.ResponseDelivered;
                }

                // Not armed (#821) and not retried again. The request is replayable (the filter of
                // the first attempt retries nothing else), so no committed non-replayable body can fail here.
                return await DispatchOnLeaseAsync(
                        route,
                        OwnedReference.Take(ref freshLease),
                        request,
                        handler,
                        context,
                        deadline,
                        callerToken,
                        interceptBasicProxyChallenge,
                        isRetry: true)
                    .ConfigureAwait(false);
            }
            finally
            {
                freshLease?.Dispose();
            }
        }

        /// <summary>
        /// Settles the lease of a finished attempt and returns
        /// <paramref name="result"/>: a delivered response leaves the lease to its body source; a
        /// consumed proxy challenge pools or destroys it.
        /// </summary>
        private static LeaseDispatchResult CompleteLeaseDispatch(ConnectionLease lease, LeaseDispatchResult result)
        {
            switch (result)
            {
                case LeaseDispatchResult.ResponseDelivered:
                case LeaseDispatchResult.ProxyAuthenticationRequiredDelivered:
                    break;
                case LeaseDispatchResult.ProxyChallengeDrained:
                    lease.ReturnToPool();
                    break;
                default:
                    lease.Dispose();
                    break;
            }

            return result;
        }

        /// <summary>True when the response reached the handler (its body source owns the lease).</summary>
        internal static bool ReachedHandler(LeaseDispatchResult result) =>
            result == LeaseDispatchResult.ResponseDelivered ||
            result == LeaseDispatchResult.ProxyAuthenticationRequiredDelivered;

        /// <summary>Two cases in which the connection is not used again whatever the response says.</summary>
        private static void SettleKeepAlive(ParsedResponseHead head, UHttpRequest request)
        {
            // RFC 9112 Section 9.6: a client that sent "close" sends no further request on this
            // connection, whatever the response says, so it never reaches the pool (#672).
            if (RequestAsksToCloseConnection(request))
                head.KeepAlive = false;

            // RFC 9112 Section 6.1: a client sends Transfer-Encoding only to a server it knows handles
            // HTTP/1.1. An HTTP/1.0 peer's keep-alive is optional to honor (RFC 9112 Section 9.3) and is
            // declined, so its connection never carries a later chunked request (#627).
            if (head.IsHttp10)
                head.KeepAlive = false;
        }

        /// <summary>
        /// Hands the response to <paramref name="handler"/>. From here the body source holds
        /// <paramref name="lease"/>, possibly past this dispatch.
        /// </summary>
        private Task DeliverResponseAsync(
            ParsedResponseHead head,
            ConnectionLease lease,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken)
        {
            // A streamed body outlives the request timeout; its reads are bounded only by the consumer's
            // token and, when set, the idle-read timeout (#1227).
            bool streamingResponse = context.GetState(
                TransportBehaviorFlags.StreamingResponseRequested,
                false);
            var transportBodyReadToken = streamingResponse ? CancellationToken.None : ct;
            // ct is linked to the caller's token, so reads with that token need no source of their own (#642).
            // Only for a buffered collector (BufferedDispatchBridge sets the flag to false), which awaits its
            // reads inside the callback: without the flag a handler may leave a read pending past the dispatch,
            // whose end disposes the source of ct.
            var linkedCallerToken = context.GetState(TransportBehaviorFlags.StreamingResponseRequested, true)
                ? CancellationToken.None
                : callerToken;

            // An owned pool closes the lease in Dispose; on a shared pool this transport's Dispose has to (#663).
            if (!_ownsPool)
                lease.CloseWhenCancelled(_lifetimeToken);

            return EmitParsedResponseHeadAsync(
                head,
                lease,
                handler,
                context,
                transportBodyReadToken,
                context.GetEffectiveTimeout(request),
                _streamingOptions,
                _lifetimeToken,
                streamingResponse ? _streamingOptions.StreamingResponseIdleTimeoutMs : 0,
                linkedCallerToken);
        }

        /// <summary>
        /// Drains the body of an intercepted 407, under dispose-on-cancel like the head read (#162), and tells
        /// whether its connection can be used again. The caller owns <paramref name="head"/>.
        /// </summary>
        private static async Task<LeaseDispatchResult> ConsumeProxyChallengeAsync(
            ParsedResponseHead head, ConnectionLease lease, RequestContext context, CancellationToken ct)
        {
            bool drained;
            using (ConnectionCancellation.RegisterDisposeOnCancel(lease.Connection, ct))
            {
                drained = await ProxyConnector.TryDrainProxyChallengeBodyAsync(head, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            context.RecordEvent("TransportProxyAuthChallenge");
            return drained
                ? LeaseDispatchResult.ProxyChallengeDrained
                : LeaseDispatchResult.ProxyChallengeConnectionUnusable;
        }

        /// <summary>
        /// RFC 9110 Section 10.1.1: a 417 to a request with a 100-continue expectation SHOULD be
        /// repeated without it. Only when the 417 arrived before any body byte was sent (an early
        /// final response; after a 100 or the wait timeout the body went out and the 417 is the
        /// server's answer to the whole request), 100-continue was the only expectation, and the
        /// body can be sent again. The repeat carries no <c>Expect</c>, so a second 417 is returned.
        /// An empty chunked body commits no body byte but its terminator was sent: the message is
        /// complete and the 417 answers it, so it is not repeated either (#665).
        /// </summary>
        internal static bool ShouldRetryWithoutExpectation(
            ParsedResponseHead head,
            UHttpRequest request,
            Http11RequestWriteState requestWriteState)
        {
            return head != null &&
                head.StatusCode == 417 &&
                requestWriteState != null &&
                !requestWriteState.HasCommittedBodyBytes &&
                !requestWriteState.HasWrittenCompleteMessage &&
                ExpectContinueHelper.CanRepeatWithoutExpectation(request);
        }

        private static bool RequestAsksToCloseConnection(UHttpRequest request)
        {
            var values = request.Headers.GetFieldValues("Connection");
            for (int i = 0; i < values.Count; i++)
            {
                if (ExpectContinueHelper.HeaderValueContainsToken(values[i], "close"))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The options of the exchange on <paramref name="lease"/> (<see cref="Http11Exchange"/>), the same for each of
        /// its steps: the transport's streaming options, the first-byte watchdog of a reused connection, and
        /// <see cref="AbortLeaseConnection"/> to end a read the exchange abandons.
        /// </summary>
        private Http11ExchangeOptions CreateExchangeOptions(
            in Http11RetryRoute route,
            ConnectionLease lease,
            UHttpRequest request,
            RequestDeadline deadline,
            bool isRetry)
        {
            // The body writer checks the socket for an early final response (#1164): a peek on plaintext,
            // one head read through the reader on TLS (#1470), where the socket holds ciphertext.
            return new Http11ExchangeOptions(
                _streamingOptions,
                isRetry
                    ? Timeout.InfiniteTimeSpan
                    : _staleRetryPolicy.GetFirstByteTimeout(lease.Connection.IsReused, request),
                AbortLeaseConnection,
                lease,
                lease.Connection.Socket,
                earlyResponseOverTls: lease.Connection.IsSecure,
                route.Hop,
                deadline);
        }

        /// <summary>
        /// Ends a read the exchange gave up on (the first-byte watchdog, a cancelled expect-continue
        /// wait): shuts the socket down, as <see cref="ConnectionCancellation.Close"/> does, because Mono and
        /// IL2CPP ignore a read token once the read is pending, and disposes the lease, which closes the
        /// connection and gives the per-host permit back. Idempotent.
        /// </summary>
        private static readonly Action<object> AbortLeaseConnection = static state =>
        {
            var lease = (ConnectionLease)state;
            try { lease.Connection?.Socket?.Shutdown(SocketShutdown.Both); } catch { /* not connected or already closed */ }
            try { lease.Dispose(); } catch { /* best effort */ }
        };

        private static async Task EmitParsedResponseHeadAsync(
            ParsedResponseHead head,
            ConnectionLease lease,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken transportBodyReadToken,
            TimeSpan requestTimeout,
            StreamingOptions streamingOptions,
            CancellationToken transportLifetimeToken,
            int idleReadTimeoutMs,
            CancellationToken linkedCallerToken)
        {
            if (head == null)
                throw new ArgumentNullException(nameof(head));
            if (lease == null)
                throw new ArgumentNullException(nameof(lease));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            var safeHandler = HandlerCallbackSafetyWrapper.Wrap(handler, context);
            Http11ResponseBodySource bodySource = null;
            try
            {
                bodySource = new Http11ResponseBodySource(
                    head,
                    lease,
                    transportBodyReadToken,
                    requestTimeout,
                    streamingOptions,
                    transportLifetimeToken,
                    idleReadTimeoutMs,
                    linkedCallerToken);

                await safeHandler.OnResponseStartAsync(
                        head.StatusCode,
                        head.Headers,
                        bodySource,
                        context)
                    .ConfigureAwait(false);

                // The handler may keep the body; this dispatch and its linked token source end now.
                bodySource.EndRequestScope();
            }
            catch
            {
                bodySource?.Abort();
                throw;
            }
        }
    }
}
