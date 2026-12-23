using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.WebSocket;

namespace TurboHTTP.WebSocket.Transport
{
    internal static class ProxyTunnelConnector
    {
        /// <summary>
        /// Sends CONNECT over <paramref name="stream"/> (the cleartext leg to an http:// proxy) and
        /// returns the tunnel's stream once the proxy reports a 2xx. On a 407 the request is retried once
        /// with Basic credentials, and only when the proxy offers the Basic scheme
        /// (RFC 9110 section 11.7.1) and both <paramref name="allowCleartextCredentials"/> and
        /// <see cref="WebSocketProxySettings.AllowPlaintextProxyAuth"/> permit sending them unencrypted
        /// (RFC 7617 section 4). The exchange is the HTTP transport's
        /// (<see cref="ProxyConnector.NegotiateConnectAsync"/>, #1088); this method maps its outcome to
        /// <see cref="WebSocketException"/>.
        /// </summary>
        /// <returns>
        /// The tunnel stream (<see cref="ProxyConnector.ConnectNegotiation.Tunnel"/>: used instead of
        /// <paramref name="stream"/>, and disposing it disposes that one), or <c>null</c> when the Basic
        /// 407 cannot be answered on this connection (#229,
        /// <see cref="ConnectReply.CanRetryOnSameConnection"/>): the caller disposes
        /// <paramref name="stream"/> and calls again on a new proxy connection with
        /// <paramref name="includeAuth"/>. <paramref name="stream"/> is never disposed here.
        /// </returns>
        public static async Task<Stream> EstablishAsync(
            Stream stream,
            Uri targetUri,
            WebSocketProxySettings proxySettings,
            bool allowCleartextCredentials,
            bool includeAuth,
            CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (targetUri == null)
                throw new ArgumentNullException(nameof(targetUri));
            if (proxySettings == null)
                throw new ArgumentNullException(nameof(proxySettings));

            int targetPort = targetUri.IsDefaultPort
                ? (string.Equals(targetUri.Scheme, "wss", StringComparison.OrdinalIgnoreCase) ? 443 : 80)
                : targetUri.Port;

            // #309: authority-form uri-host ":" port (RFC 9110 Section 9.3.6) with the same wire host
            // as the handshake Host header. ConnectAsync has already rejected an invalid host before
            // any socket; this guards direct callers.
            if (!WireHost.TryFromUri(targetUri, out var targetHost, out var hostError))
                throw new WebSocketException(WebSocketError.HandshakeFailed, hostError);

            string authority = targetHost + ":" + targetPort.ToString(CultureInfo.InvariantCulture);

            // RFC 7617 section 4: Basic over an unencrypted proxy leg exposes the credentials; it needs
            // both cleartext opt-ins (#85, #1157). Without them a 407 is never answered.
            string proxyAuthorization = null;
            if (proxySettings.Credentials.HasValue && allowCleartextCredentials && proxySettings.AllowPlaintextProxyAuth)
            {
                var credentials = proxySettings.Credentials.Value;
                proxyAuthorization = ProxyConnector.BuildBasicProxyAuthorization(credentials.Username, credentials.Password);
            }

            ProxyConnector.ConnectNegotiation negotiation;
            try
            {
                negotiation = await ProxyConnector.NegotiateConnectAsync(
                        stream, authority, proxyAuthorization, includeAuth, ct)
                    .ConfigureAwait(false);
            }
            catch (UHttpException ex) when (!(ex is WebSocketException))
            {
                throw new WebSocketException(WebSocketError.ProxyTunnelFailed, ex.HttpError.Message, ex);
            }

            if (negotiation.AttemptedAuth)
            {
                TurboDiagnostics.Log(
                    "[TurboHTTP] Used Basic proxy authentication over an unencrypted proxy connection.");
            }

            // #1088: a Basic 407 the proxy will not follow with another CONNECT on this connection
            // (Connection: close, a body without a known length) is answered on a new one, as the
            // HTTP transport does.
            if (negotiation.NeedsReconnect)
                return null;

            var response = negotiation.Reply;
            int status = response.StatusCode;

            // RFC 9110 section 9.3.6: any 2xx switches to tunnel mode right after the header
            // block, so every following byte (including any the proxy announced with Content-Length)
            // is served by the tunnel stream, those that arrived with the reply first (#166, #625).
            if (response.IsTunnelEstablished)
                return negotiation.Tunnel;

            if (status == 407)
            {
                if (!proxySettings.Credentials.HasValue)
                {
                    throw WebSocketException.ForProxyReply(
                        WebSocketError.ProxyAuthenticationRequired,
                        "Proxy authentication is required (407) but no credentials were configured.",
                        status,
                        ProxyConnector.RedactConnectReplyHeaders(response.Headers));
                }

                if (negotiation.AttemptedAuth)
                {
                    throw WebSocketException.ForProxyReply(
                        WebSocketError.ProxyTunnelFailed,
                        "Proxy rejected CONNECT after Basic authentication.",
                        status,
                        ProxyConnector.RedactConnectReplyHeaders(response.Headers));
                }

                // RFC 9110 section 11.7.1: answer only a challenge the client supports. Basic
                // credentials go out only when the proxy offers Basic (#85).
                if (!AuthChallengeParser.OffersScheme(response.Headers.GetValues("Proxy-Authenticate"), "Basic"))
                {
                    throw WebSocketException.ForProxyReply(
                        WebSocketError.ProxyAuthenticationRequired,
                        "Proxy authentication is required (407) but the proxy does not offer the Basic scheme; " +
                        "credentials were not sent.",
                        status,
                        ProxyConnector.RedactConnectReplyHeaders(response.Headers));
                }

                if (!allowCleartextCredentials)
                {
                    throw WebSocketException.ForProxyReply(
                        WebSocketError.CleartextNotPermitted,
                        "Proxy requires Basic authentication, which would send the credentials over a cleartext " +
                        "proxy connection; credentials were not sent. Set WebSocketConnectionOptions.AllowCleartext = true to allow it.",
                        status,
                        ProxyConnector.RedactConnectReplyHeaders(response.Headers));
                }

                // #1157: the same consent flag as the HTTP client (ProxySettings.AllowPlaintextProxyAuth).
                if (!proxySettings.AllowPlaintextProxyAuth)
                {
                    throw WebSocketException.ForProxyReply(
                        WebSocketError.CleartextNotPermitted,
                        "Proxy requires Basic authentication, which would send the credentials over a cleartext " +
                        "proxy connection; credentials were not sent. Set ProxySettings.AllowPlaintextProxyAuth = true to allow it.",
                        status,
                        ProxyConnector.RedactConnectReplyHeaders(response.Headers));
                }
            }

            throw WebSocketException.ForProxyReply(
                WebSocketError.ProxyTunnelFailed,
                "Proxy CONNECT failed with status code " + status + ".",
                status,
                ProxyConnector.RedactConnectReplyHeaders(response.Headers));
        }
    }
}
