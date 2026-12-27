using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Transport.Proxy
{
    /// <summary>
    /// Routes a request through an HTTP proxy: forwarded, with the answer to a Basic 407, or inside a CONNECT tunnel
    /// over HTTP/2 or HTTP/1.1. The connections, tunnels and credentials come from <see cref="ProxyConnector"/>. Has no
    /// mutable state; one per transport, shared by its concurrent dispatches.
    /// </summary>
    internal sealed class ProxyDispatcher
    {
        private readonly ProxyConnector _proxyConnector;
        private readonly Http2ConnectionManager _h2Manager;
        private readonly Http2HandOff _h2HandOff;
        private readonly Http2Dispatcher _h2Dispatcher;
        private readonly Http11Dispatcher _http11Dispatcher;

        internal ProxyDispatcher(
            ProxyConnector proxyConnector,
            Http2ConnectionManager h2Manager,
            Http2HandOff h2HandOff,
            Http2Dispatcher h2Dispatcher,
            Http11Dispatcher http11Dispatcher)
        {
            _proxyConnector = proxyConnector;
            _h2Manager = h2Manager;
            _h2HandOff = h2HandOff;
            _h2Dispatcher = h2Dispatcher;
            _http11Dispatcher = http11Dispatcher;
        }

        /// <summary>
        /// Sends a request through an HTTP proxy (forward for HTTP, CONNECT tunnel for HTTPS).
        /// <paramref name="route"/> names the origin; the tunnel path adds the proxy to it.
        /// </summary>
        internal async Task DispatchViaProxyAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RouteKey route,
            bool secure,
            ProxySettings proxy,
            bool allowHttp2,
            RequestDeadline deadline,
            CancellationToken callerToken)
        {
            var ct = deadline.Token; // up to the HTTP/1.1 dispatch, whose stale retry may renew it
            if (proxy?.Address == null)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "Proxy address is required."));
            }

            // Same lookup host as the cleartext check (#378): pool key and DNS use the A-label.
            var proxyHost = WireHost.LookupHost(proxy.Address);
            // An http:// address (RequestProxyResolver): Port is 80 when the URI names none (#828).
            var proxyPort = proxy.Address.Port;

            if (!secure)
            {
                context.RecordEvent("TransportProxyConnecting");

                // Forwarded connections pool apart from direct connections to the proxy host and are
                // shared by every origin; each origin counts against its own per-host permit and all
                // count against the proxy endpoint cap shared with tunnels (#1504).
                var forwardPoolKey = _proxyConnector.GetForwardProxyPoolKey(proxyHost, proxyPort);

                // RFC 9110 section 11.7.1 / RFC 7617: the forwarded request goes out without
                // credentials; Basic answers a Basic 407 challenge once, and only when the body can
                // be sent again (#236). Once a challenge of this proxy was answered successfully with
                // this credential, later requests send it preemptively (RFC 7617 section 2.2, #829), so
                // they are not sent twice and a non-replayable body goes through; a 407 to such a
                // request drops the record. Proxy-Authorization stays on this hop (RFC 9110 section 11.7.2).
                var canSendBasic = proxy.Credentials != null && proxy.AllowPlaintextProxyAuth;
                var basicAuthKey = canSendBasic
                    ? ProxyConnector.BuildForwardProxyAuthKey(
                        _proxyConnector.GetTunnelProxyKeyHost(proxyHost, proxy), proxyPort)
                    : null;
                var preemptiveBasic = basicAuthKey != null && _proxyConnector.HasForwardBasicAuth(basicAuthKey);
                var answerBasicChallenge = canSendBasic &&
                    !preemptiveBasic &&
                    request.Content.Replayability != RequestBodyReplayability.NonReplayable;
                if (preemptiveBasic)
                    context.RecordEvent("TransportProxyAuthPreemptive");

                var outcome = await DispatchProxyHttp11WithRetryAsync(
                        proxyHost,
                        proxyPort,
                        forwardPoolKey,
                        establishTunnel: false,
                        targetHost: route.Host,
                        targetPort: route.Port,
                        proxy,
                        preemptiveBasic ? ProxyConnector.BuildProxyAuthorization(proxy) : null,
                        request,
                        handler,
                        context,
                        deadline,
                        callerToken,
                        interceptBasicProxyChallenge: answerBasicChallenge)
                    .ConfigureAwait(false);
                if (preemptiveBasic)
                {
                    // The proxy rejected the remembered credential: later requests start without it.
                    if (outcome == LeaseDispatchResult.ProxyAuthenticationRequiredDelivered)
                        _proxyConnector.ForgetForwardBasicAuth(basicAuthKey);
                    return;
                }

                if (Http11Dispatcher.ReachedHandler(outcome))
                    return;

                context.RecordEvent("TransportProxyAuthRetry");
                var authenticatedOutcome = await DispatchProxyHttp11WithRetryAsync(
                        proxyHost,
                        proxyPort,
                        forwardPoolKey,
                        establishTunnel: false,
                        targetHost: route.Host,
                        targetPort: route.Port,
                        proxy,
                        ProxyConnector.BuildProxyAuthorization(proxy),
                        request,
                        handler,
                        context,
                        deadline,
                        callerToken)
                    .ConfigureAwait(false);

                // A response other than 407 accepted the credential for this proxy (#829).
                if (authenticatedOutcome == LeaseDispatchResult.ResponseDelivered)
                    _proxyConnector.RememberForwardBasicAuth(basicAuthKey);
                return;
            }

            // Both tunnel keys (pool and HTTP/2) carry the credential discriminator, so a tunnel is
            // reused only with the proxy credentials it was authenticated with (#835). proxyHost stays
            // the dial target; route.ProxyKeyHost is only ever a key.
            route = RouteKey.Tunnel(
                route.Host, route.Port, _proxyConnector.GetTunnelProxyKeyHost(proxyHost, proxy), proxyPort);
            var tunnelPoolKey = _proxyConnector.GetConnectTunnelPoolKey(
                route.ProxyKeyHost, proxyPort, route.Host, route.Port);
            // extraDial: this request opens the one extra tunnel of a saturated tunneled origin (#238).
            // coldDial: this request establishes the first tunnel of a cold tunnel key and the others
            // await it (#1180, as #736 on the direct path). Both are released as soon as the tunnel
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
                    // Only when the tunnel can negotiate h2 at all (#103); decided again on every pass: the
                    // origin may have required HTTP/1.1 meanwhile (#707).
                    offerHttp2 = allowHttp2 &&
                        _proxyConnector.Http2ThroughConnectTunnels &&
                        !_h2Manager.RequiresHttp11(route);
                    if (!offerHttp2)
                        break;

                    // HTTP/2 fast path, checked again after awaiting another request's tunnel.
                    var existingH2 = _h2Manager.GetIfExists(route, out extraDial);
                    if (existingH2 != null)
                    {
                        if (!await Http2HandOff.WaitToJoinAsync(existingH2, request, context, ct).ConfigureAwait(false))
                        {
                            dialOwn = true; // as after a failed cold tunnel it had awaited
                            continue;
                        }

                        context.RecordEvent("TransportProxyH2Reuse");
                        await _h2Dispatcher.DispatchOnH2ConnectionAsync(
                                existingH2,
                                request,
                                inTunnel: true,
                                handler,
                                context,
                                ct,
                                callerToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    // Cold tunnel key: one CONNECT tunnel at a time (RFC 9113 Section 9.1); HTTP/1.1 tunnels
                    // open in parallel. A request whose awaited tunnel did not yield HTTP/2 opens its own
                    // instead of awaiting again.
                    if (extraDial != null || dialOwn)
                        break;

                    var pendingDial = _h2Manager.ClaimOrJoinColdDial(route, out coldDial);
                    if (pendingDial == null)
                        break;

                    context.RecordEvent("TransportProxyH2AwaitDial");
                    dialOwn = !await Http2ConnectionManager.WaitForColdDialAsync(pendingDial, ct)
                        .ConfigureAwait(false);
                }

                context.RecordEvent("TransportProxyConnecting");
                Http2Connection dialFallback = null;
                try
                {
                    lease = await _proxyConnector.AcquirePreparedLeaseAsync(
                            proxyHost,
                            proxyPort,
                            tunnelPoolKey,
                            establishTunnel: true,
                            route.Host,
                            route.Port,
                            proxy,
                            context,
                            ct,
                            offerHttp2: offerHttp2)
                        .ConfigureAwait(false);
                }
                catch
                {
                    dialFallback = _h2HandOff.FallBackAfterFailedDial(
                        ref extraDial, ref coldDial, route, secure: offerHttp2, context, ct);
                    dialFallback = await _h2HandOff.JoinFallbackAsync(dialFallback, route, request, context, ct)
                        .ConfigureAwait(false);
                    if (dialFallback == null)
                        throw;
                }

                if (dialFallback != null)
                {
                    await _h2Dispatcher.DispatchOnH2ConnectionAsync(dialFallback, request, inTunnel: true, handler, context, ct, callerToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (offerHttp2 && _proxyConnector.IsHttp2Tunnel(lease))
                {
                    // The tunnel's permit is released at once; the hand-off owns the lease and both
                    // claims from here.
                    await _h2Dispatcher.HandOffToHttp2Async(
                            OwnedReference.Take(ref lease),
                            holdPermitUntilPublished: false,
                            route,
                            OwnedReference.Take(ref extraDial),
                            OwnedReference.Take(ref coldDial),
                            request,
                            handler,
                            context,
                            ct,
                            callerToken)
                        .ConfigureAwait(false);
                    return;
                }

                _h2Manager.ReleaseExtraDial(ref extraDial);
                _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.NotHttp2);
                context.RecordEvent("TransportProxyH1Dispatch");
                var preparedLease = lease;
                lease = null; // owned by the dispatch from here, on every path
                await DispatchProxyHttp11WithRetryAsync(
                        proxyHost,
                        proxyPort,
                        tunnelPoolKey,
                        establishTunnel: true,
                        route.Host,
                        route.Port,
                        proxy,
                        proxyAuthorization: null,
                        request,
                        handler,
                        context,
                        deadline,
                        callerToken,
                        preparedLease,
                        offerHttp2: offerHttp2)
                    .ConfigureAwait(false);
            }
            finally
            {
                lease?.Dispose();
                _h2Manager.ReleaseExtraDial(ref extraDial);
                _h2Manager.CompleteColdDial(ref coldDial, Http2HandOff.FailedColdDialOutcome(deadline.Token));
            }
        }

        /// <summary>
        /// Dispatches an HTTP/1.1 request through the proxy, retrying once on a new proxy connection
        /// when a reused one turns out stale (<see cref="Http11Dispatcher.DispatchHttp11WithStaleRetryAsync"/>). Returns
        /// how the response ended (<see cref="Http11Dispatcher.ReachedHandler"/>): a proxy-challenge result only when
        /// <paramref name="interceptBasicProxyChallenge"/> is set and the proxy answered with a
        /// Basic 407, which was consumed (connection pooled or closed) without reaching the handler.
        /// <paramref name="preparedLease"/>, when given, is owned by this call from its start.
        /// <paramref name="proxyAuthorization"/> goes out with a forwarded request only
        /// (<see cref="Http11RetryRoute.Hop"/>, #834). With <paramref name="offerHttp2"/> false (a forwarded
        /// request, or #707) a new tunnel offers only <c>http/1.1</c>.
        /// </summary>
        private Task<LeaseDispatchResult> DispatchProxyHttp11WithRetryAsync(
            string proxyHost,
            int proxyPort,
            string poolKeyOverride,
            bool establishTunnel,
            string targetHost,
            int targetPort,
            ProxySettings proxy,
            string proxyAuthorization,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken callerToken,
            ConnectionLease preparedLease = null,
            bool interceptBasicProxyChallenge = false,
            bool offerHttp2 = false)
        {
            var route = Http11RetryRoute.ViaProxy(
                proxyHost,
                proxyPort,
                poolKeyOverride,
                establishTunnel,
                targetHost,
                targetPort,
                proxy,
                proxyAuthorization,
                offerHttp2);
            // Not awaited here: nothing follows the dispatch (#823).
            return preparedLease != null
                ? _http11Dispatcher.DispatchHttp11WithStaleRetryAsync(
                    route, preparedLease, request, handler, context, deadline, callerToken, interceptBasicProxyChallenge)
                : AcquireThenDispatchProxyHttp11Async(
                    route, request, handler, context, deadline, callerToken, interceptBasicProxyChallenge);
        }

        private async Task<LeaseDispatchResult> AcquireThenDispatchProxyHttp11Async(
            Http11RetryRoute route,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken callerToken,
            bool interceptBasicProxyChallenge)
        {
            var lease = await route.AcquirePreparedProxyLeaseAsync(
                    _proxyConnector,
                    skipIdle: false,
                    context,
                    deadline.Token)
                .ConfigureAwait(false);

            return await _http11Dispatcher.DispatchHttp11WithStaleRetryAsync(
                    route, lease, request, handler, context, deadline, callerToken, interceptBasicProxyChallenge)
                .ConfigureAwait(false);
        }
    }
}
