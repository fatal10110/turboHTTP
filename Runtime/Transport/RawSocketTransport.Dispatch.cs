using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Transport
{
    // One dispatch: its deadline, its attempts and their repeats, and the routing of an attempt to a proxy,
    // HTTP/2 or HTTP/1.1.
    public sealed partial class RawSocketTransport
    {
        /// <summary>
        /// Sends <paramref name="request"/> over HTTP/1.1 or HTTP/2 (direct, or through the proxy
        /// <c>RequestProxyResolver.ResolveForDispatch</c> selects for the request: a request-level
        /// <see cref="RequestMetadataKeys.ProxySettings"/> override, else the client's proxy policy) and reports the response to
        /// <paramref name="handler"/>. Network and protocol failures reach the handler as
        /// <see cref="UHttpException"/>; HTTP error statuses are normal responses. Thread-safe: any number
        /// of dispatches may run concurrently. <paramref name="context"/>'s <see cref="RequestContext.Request"/>
        /// is <paramref name="request"/> for the whole dispatch: the transport's wire-level copies (an
        /// automatic <c>Expect: 100-continue</c>, its repeat without it after a 417) are never published
        /// through the context (#667); <see cref="IHttpHandler.OnRequestStart"/> receives the request as
        /// sent. A handler whose own <see cref="IHttpHandler.OnResponseError"/> throws gets no second
        /// error callback: its exception is rethrown from this method (#668).
        /// </summary>
        /// <param name="request">The request.</param>
        /// <param name="handler">Receives the response events; must not be null.</param>
        /// <param name="context">Per-request state; must not be null.</param>
        /// <param name="cancellationToken">Cancels the dispatch; timeouts are enforced through it.</param>
        /// <exception cref="ArgumentNullException"><paramref name="handler"/> or <paramref name="context"/> is null.</exception>
        public async Task DispatchAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken = default)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            request = RequestPreflight.PrepareEffectiveRequest(request, context, _streamingOptions);

            context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);

            try
            {
                handler.OnRequestStart(request, context);
            }
            catch (Exception ex)
            {
                context.RecordEvent("RequestFailed");
                handler.OnResponseError(
                    ex as UHttpException
                    ?? new UHttpException(new UHttpError(
                        UHttpErrorType.Unknown,
                        ex.Message,
                        ex)),
                    context);
                return;
            }

            // The one async frame of the transport around a request that reuses a connection (#1956, #120): it owns
            // the deadline and awaits the first attempt; repeats and cold paths have their own methods. A local that
            // lives across the await costs every request its size.
            try
            {
                using var deadline = StartDeadline(request, context, cancellationToken);
                var dialHost = RequestPreflight.PrepareAttempts(request, context, out var proxy);
                Http2Connection reused = null;
                bool needsMapping = false;
                Exception failure;
                try
                {
                    await StartFirstAttempt(
                            request, handler, context, dialHost, proxy, deadline, cancellationToken,
                            out reused, out needsMapping)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    failure = needsMapping
                        ? EndFailedReuse(ex, reused, request, context, deadline, cancellationToken)
                        : ex;
                    if (!CanRepeat(failure, request, h2Attempt: 0, deadline))
                    {
                        if (!needsMapping)
                            throw;

                        ExceptionDispatchInfo.Capture(failure).Throw();
                    }
                }

                await RepeatAttemptsAsync(
                        failure, request, handler, context, dialHost, proxy, deadline, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HandlerCallbackException handlerFault)
            {
                // #668, #1465: the handler's own OnResponseError threw while the safety wrapper (HTTP/1.1) or
                // the HTTP/2 stream reported a failure, so it already had its terminal callback: surface its
                // exception, never report again (architecture.md, "Handler callbacks"). The only place that
                // records RequestFailed for it.
                context.RecordEvent("RequestFailed");
                ExceptionDispatchInfo.Capture(handlerFault.InnerException ?? handlerFault).Throw();
                throw;
            }
            catch (UHttpException ex)
            {
                context.RecordEvent("RequestFailed");
                handler.OnResponseError(ex, context);
            }
            catch (OperationCanceledException)
            {
                context.RecordEvent("RequestCancelled");
                throw;
            }
        }

        /// <summary>
        /// Creates the deadline of a dispatch. The caller disposes it once the exchange has ended, repeats included.
        /// </summary>
        private RequestDeadline StartDeadline(
            UHttpRequest request, RequestContext context, CancellationToken cancellationToken)
        {
            // #824: a disposed transport and an unusable timeout fail through handler.OnResponseError as
            // UHttpException(InvalidRequest), never as a raw exception out of DispatchAsync.
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The transport has been disposed.",
                    new ObjectDisposedException(nameof(RawSocketTransport))));
            }

            var timeout = context.GetEffectiveTimeout(request);
            bool enforceTimeout = RequestPreflight.IsTimerTimeout(timeout);

            // The transport lifetime is linked in: Dispose cancels it (#858). One source and one timer for the
            // whole request, the first-byte bound included (#823).
            return new RequestDeadline(
                enforceTimeout ? timeout : Timeout.InfiniteTimeSpan, cancellationToken, _lifetimeCts.Token);
        }

        /// <summary>
        /// Starts the first attempt. A request that can use an open connection right away gets the task of that
        /// exchange, with no async layer between: an HTTP/2 connection, which is <paramref name="reused"/>, or an idle
        /// HTTP/1.1 connection (#120). <paramref name="needsMapping"/> is then true, and the caller passes a failure
        /// through <see cref="EndFailedReuse"/>. Every other request, and one that has to wait or to dial, takes
        /// <see cref="DispatchAttemptAsync"/>, which maps its own failure.
        /// </summary>
        private Task StartFirstAttempt(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            string dialHost,
            ProxySettings proxy,
            RequestDeadline deadline,
            CancellationToken cancellationToken,
            out Http2Connection reused,
            out bool needsMapping)
        {
            var secure = RequestPreflight.IsHttps(request);
            var allowHttp2 = secure && _http2Enabled;
            var route = RouteKey.Direct(dialHost, request.Uri.Port);
            reused = allowHttp2 && proxy == null ? _h2Dispatcher.FindReusableHttp2(route) : null;
            needsMapping = proxy == null;
            if (reused != null)
            {
                // Direct: a caller Proxy-Authorization never goes out (#833).
                var directRequest = ProxyConnector.PrepareDirectRequest(request);
                context.RecordEvent("TransportH2Reuse");
                return _h2Dispatcher.StartOnH2Connection(
                    reused, directRequest, inTunnel: false, handler, context, deadline.Token, cancellationToken);
            }

            if (proxy == null)
            {
                var direct = ProxyConnector.PrepareDirectRequest(request);
                var lease = TryTakeIdleHttp11(route, secure, allowHttp2, deadline.Token, out var retryRoute);
                if (lease != null)
                {
                    context.RecordEvent("TransportConnecting");
                    return _http11Dispatcher.DispatchHttp11WithStaleRetryAsync(
                        retryRoute, lease, direct, handler, context, deadline, cancellationToken);
                }
            }

            needsMapping = false;
            return DispatchAttemptAsync(
                request, handler, context, route, secure, proxy, allowHttp2, deadline, cancellationToken);
        }

        /// <summary>
        /// An idle connection the request may use for HTTP/1.1 without a wait, a dial or a claim, or null with nothing
        /// taken: then <see cref="DispatchAttemptAsync"/> decides, which would take the same connection from the pool.
        /// Never for an origin that may still negotiate HTTP/2: its requests share one dial (#736).
        /// </summary>
        private ConnectionLease TryTakeIdleHttp11(
            RouteKey route, bool secure, bool allowHttp2, CancellationToken ct, out Http11RetryRoute retryRoute)
        {
            retryRoute = default;
            if (ct.IsCancellationRequested || (allowHttp2 && !_h2Manager.IsKnownHttp11(route)))
                return null;

            bool offerHttp2 = allowHttp2 && !_h2Manager.RequiresHttp11(route);
            var lease = _pool.TryGetIdleConnection(route.Host, route.Port, secure);
            if (lease != null && offerHttp2 && lease.Connection.NegotiatedAlpnProtocol == AlpnProtocols.H2)
            {
                // An HTTP/2 hand-off, which has claims to settle: DispatchAttemptAsync takes it again.
                lease.ReturnToPool();
                return null;
            }

            retryRoute = Http11RetryRoute.Direct(route.Host, route.Port, secure, offerHttp2);
            return lease;
        }

        /// <summary>
        /// After a failure on the connection <see cref="StartFirstAttempt"/> reused: evicts an HTTP/2 one
        /// (<paramref name="connection"/>, null for HTTP/1.1) when it takes no more streams, then maps the failure,
        /// both before the decision to repeat the request.
        /// </summary>
        private Exception EndFailedReuse(
            Exception failure,
            Http2Connection connection,
            UHttpRequest request,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken cancellationToken)
        {
            if (connection != null && !connection.AcceptsNewStreams)
                _h2Manager.EvictIfUnusable(connection);

            return DispatchFailureMapper.MapDispatchAttemptFailure(
                failure,
                request,
                context,
                deadline.Source,
                cancellationToken,
                transportDisposed: _lifetimeCts.IsCancellationRequested);
        }

        /// <summary>
        /// True when a failed attempt is repeated: an early 417 without <c>Expect</c>, or an HTTP/2 failure
        /// <see cref="Http2ReplayPolicy.ShouldRetryH2Request"/> allows, unless the transport was disposed.
        /// </summary>
        private bool CanRepeat(Exception failure, UHttpRequest request, int h2Attempt, RequestDeadline deadline) =>
            failure is ExpectationFailedRetrySignal ||
            (Volatile.Read(ref _disposed) == 0 &&
             Http2ReplayPolicy.ShouldRetryH2Request(Http2ReplayPolicy.FindH2Retryable(failure), request, h2Attempt, deadline.Token));

        /// <summary>
        /// Repeats a request whose first attempt ended with <paramref name="failure"/>, for which
        /// <see cref="CanRepeat"/> returned true.
        /// </summary>
        private async Task RepeatAttemptsAsync(
            Exception failure,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            string dialHost,
            ProxySettings proxy,
            RequestDeadline deadline,
            CancellationToken cancellationToken)
        {
            // An HTTP/2 failure marked retryable (stream refused or above a GOAWAY
            // last-stream-id, or the connection failed before the response started) is replayed on a
            // fresh attempt, bounded, within the same timeout; after HTTP_1_1_REQUIRED (RFC 9113 Section 7,
            // #707) that attempt and any later one use HTTP/1.1 only. An early 417 to a replayable request is
            // repeated once without Expect (RFC 9110 Section 10.1.1; HTTP/1.1 #214, HTTP/2 #391): the copy
            // has no Expect header, so it cannot raise the signal again. One filtered clause, not two:
            // IL2CPP nests the clauses of a filtered try (#320).
            var secure = RequestPreflight.IsHttps(request);
            bool allowHttp2 = secure && _http2Enabled;
            int h2Attempt = 0;
            while (true)
            {
                if (failure is ExpectationFailedRetrySignal)
                {
                    // Dispatch input only, like the injected copy (#667): context.Request stays the
                    // caller's request.
                    context.RecordEvent("TransportExpectationFailedRetry");
                    request = request.CreateDerived().WithExpectContinue(false);
                }
                else
                {
                    var h2Failure = Http2ReplayPolicy.FindH2Retryable(failure);
                    if (h2Failure.Http11Required)
                        allowHttp2 = false;
                    context.RecordEvent(h2Failure.Http11Required
                        ? "TransportH2Http11RequiredRetry"
                        : h2Failure.RequestNotProcessed
                            ? "TransportH2RetryUnprocessed"
                            : "TransportH2StaleRetry");
                    h2Attempt++;
                }

                try
                {
                    await DispatchAttemptAsync(
                            request,
                            handler,
                            context,
                            RouteKey.Direct(dialHost, request.Uri.Port),
                            secure,
                            proxy,
                            allowHttp2,
                            deadline,
                            cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (CanRepeat(ex, request, h2Attempt, deadline))
                {
                    failure = ex;
                }
            }
        }

        private async Task DispatchAttemptAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RouteKey route,
            bool secure,
            ProxySettings proxy,
            bool allowHttp2,
            RequestDeadline deadline,
            CancellationToken cancellationToken)
        {
            var ct = deadline.Token; // up to the HTTP/1.1 dispatch, whose stale retry may renew it
            try
            {
                if (proxy != null)
                {
                    await _proxyDispatcher.DispatchViaProxyAsync(
                        request,
                        handler,
                        context,
                        route,
                        secure,
                        proxy,
                        allowHttp2,
                        deadline,
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                // Direct: no proxy hop, so a caller Proxy-Authorization never goes out, over HTTP/1.1
                // and HTTP/2 alike (RFC 9110 section 11.7.2, #833).
                request = ProxyConnector.PrepareDirectRequest(request);

                // extraDial: this request dials the one extra connection of a saturated origin
                // (MaxConnectionsPerOrigin > 1, #238). coldDial: this request dials the first connection of
                // a cold origin and the others await it (#736). Both are released as soon as the dial
                // ended, and by the finally below on every other path.
                Http2ConnectionManager.ExtraDialClaim extraDial = null;
                Http2ConnectionManager.ColdDialClaim coldDial = null;
                ConnectionLease lease = null;
                try
                {
                    bool dialOwn = false;
                    bool offerHttp2;
                    while (true)
                    {
                        // Decided again on every pass: the origin may have required HTTP/1.1 meanwhile (#707).
                        offerHttp2 = allowHttp2 && !_h2Manager.RequiresHttp11(route);

                        // 4a. HTTP/2 fast path (TLS only), checked again after awaiting another request's
                        // dial and after a permit wait that an HTTP/2 publish made unnecessary.
                        if (offerHttp2)
                        {
                            var h2Conn = _h2Manager.GetIfExists(route, out extraDial);
                            if (h2Conn != null)
                            {
                                if (!await Http2HandOff.WaitToJoinAsync(h2Conn, request, context, ct).ConfigureAwait(false))
                                {
                                    dialOwn = true; // as after a failed cold dial it had awaited
                                    continue;
                                }

                                context.RecordEvent("TransportH2Reuse");
                                await _h2Dispatcher.DispatchOnH2ConnectionAsync(h2Conn, request, inTunnel: false, handler, context, ct, cancellationToken)
                                    .ConfigureAwait(false);
                                return;
                            }

                            // Cold origin: one dial at a time (RFC 9113 Section 9.1). A request whose
                            // awaited dial did not yield HTTP/2 dials itself instead of awaiting again.
                            if (extraDial == null && !dialOwn)
                            {
                                var pendingDial = _h2Manager.ClaimOrJoinColdDial(route, out coldDial);
                                if (pendingDial != null)
                                {
                                    context.RecordEvent("TransportH2AwaitDial");
                                    dialOwn = !await Http2ConnectionManager.WaitForColdDialAsync(pendingDial, ct)
                                        .ConfigureAwait(false);
                                    continue;
                                }
                            }
                        }

                        // 4b. Get connection lease (semaphore permit owned by lease)
                        context.RecordEvent("TransportConnecting");
                        Http2Connection dialFallback = null;
                        try
                        {
                            lease = await _pool.GetConnectionOrSkipAsync(
                                    route.Host, route.Port, secure, offerHttp2 ? _h2UsableAfterPermitWait : null, ct, offerHttp2)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            dialFallback = _h2HandOff.FallBackAfterFailedDial(ref extraDial, ref coldDial, route, offerHttp2, context, ct);
                            dialFallback = await _h2HandOff.JoinFallbackAsync(dialFallback, route, request, context, ct)
                                .ConfigureAwait(false);
                            if (dialFallback == null)
                                throw;
                        }

                        if (dialFallback != null)
                        {
                            await _h2Dispatcher.DispatchOnH2ConnectionAsync(dialFallback, request, inTunnel: false, handler, context, ct, cancellationToken)
                                .ConfigureAwait(false);
                            return;
                        }

                        if (lease != null)
                            break;

                        // An HTTP/2 connection was published, or the origin required HTTP/1.1, while this request
                        // waited for the per-host permit: use that instead of dialing for HTTP/2.
                        _h2Manager.ReleaseExtraDial(ref extraDial);
                        _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.Http2);
                    }

                    // 4c. Protocol routing based on ALPN. h2 reported although it was not offered is not
                    // trusted, as in a tunnel (ProxyConnector.IsHttp2Tunnel).
                    if (offerHttp2 && lease.Connection.NegotiatedAlpnProtocol == AlpnProtocols.H2)
                    {
                        // The permit stays held until the connection is published or its preface failed:
                        // a request woken by an earlier release would find no connection yet and dial a
                        // redundant one (#736). The hand-off owns the lease and both claims from here.
                        await _h2Dispatcher.HandOffToHttp2Async(
                                OwnedReference.Take(ref lease),
                                holdPermitUntilPublished: true,
                                route,
                                OwnedReference.Take(ref extraDial),
                                OwnedReference.Take(ref coldDial),
                                request,
                                handler,
                                context,
                                ct,
                                cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    _h2Manager.ReleaseExtraDial(ref extraDial);
                    _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.NotHttp2);

                    // 4d. HTTP/1.1 path
                    var h1Lease = lease;
                    lease = null; // the stale-retry routine owns it now
                    await _http11Dispatcher.DispatchHttp11WithStaleRetryAsync(
                            Http11RetryRoute.Direct(route.Host, route.Port, secure, offerHttp2),
                            h1Lease,
                            request,
                            handler,
                            context,
                            deadline,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    lease?.Dispose();
                    _h2Manager.ReleaseExtraDial(ref extraDial);
                    _h2Manager.CompleteColdDial(ref coldDial, Http2HandOff.FailedColdDialOutcome(deadline.Token));
                }
            }
            catch (Exception ex)
            {
                // One clause that maps, not a ladder of filtered clauses: IL2CPP (Unity 2021.3) emits the
                // clauses of a try that has an exception filter as nested C++ try blocks, so the exception
                // one clause threw was caught by a later one (a replayable HTTP/2 failure lost its type and
                // was not replayed, a cancellation became Unknown) (#320).
                ExceptionDispatchInfo.Capture(
                        DispatchFailureMapper.MapDispatchAttemptFailure(
                            ex,
                            request,
                            context,
                            deadline.Source,
                            cancellationToken,
                            transportDisposed: _lifetimeCts.IsCancellationRequested))
                    .Throw();
                throw;
            }
        }
    }
}
