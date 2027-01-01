using System;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Integration
{
    /// <summary>How <see cref="RenegotiationScenario"/> ended. Only <see cref="Refused"/> meets RFC 9113 section 9.2.1.</summary>
    internal enum RenegotiationOutcome
    {
        /// <summary>The server asked for a renegotiation and the client failed the HTTP/2 connection.</summary>
        Refused,

        /// <summary>ALPN did not select h2 (or the runtime cannot tell), so nothing about HTTP/2 was tested.</summary>
        Http2NotNegotiated,

        /// <summary>The client took part in the renegotiation.</summary>
        Renegotiated,

        /// <summary>The client neither failed the connection nor renegotiated before the server ended the connection.</summary>
        EndedByServer,

        /// <summary>The client neither failed the connection nor renegotiated within the bound.</summary>
        NoReaction,

        /// <summary>The request failed, but the HTTP/2 connection stayed open.</summary>
        OnlyTheRequestFailed,

        /// <summary>The run ended without a renegotiation request from the server: not evidence of a refusal.</summary>
        NotRequested
    }

    internal readonly struct RenegotiationResult
    {
        public RenegotiationResult(RenegotiationOutcome outcome, string detail)
        {
            Outcome = outcome;
            Detail = detail;
        }

        public RenegotiationOutcome Outcome { get; }

        public string Detail { get; }

        public override string ToString() => "renegotiation-row: outcome=" + Outcome + " " + Detail;
    }

    /// <summary>
    /// #1474: the client side of the renegotiation row. An SslStream with the options SslStreamTlsProvider builds for an
    /// h2 offer carries an <see cref="Http2Connection"/> to <c>Tools~/h2-interop/RenegotiationServer.cs</c>, which answers
    /// the first request (the connection works) and asks for a TLS 1.2 renegotiation on the second. RFC 9113 section
    /// 9.2.1: the client must fail the connection. No NUnit here: the h2-interop job compiles this file too and runs it
    /// on .NET 8 (row <c>tls12-renegotiation</c>).
    /// </summary>
    internal static class RenegotiationScenario
    {
        /// <param name="host">Host name or IP literal of the server.</param>
        /// <param name="port">Its port.</param>
        /// <param name="allowRenegotiation">
        /// Null: the provider's options as they are. A value replaces <c>AllowRenegotiation</c> in them; true is the
        /// control that shows the server renegotiates with a client that lets it.
        /// </param>
        /// <param name="ct">Bounds the whole run.</param>
        public static async Task<RenegotiationResult> RunAsync(
            string host, int port, bool? allowRenegotiation, CancellationToken ct)
        {
            using var tcp = new TcpClient { NoDelay = true };
            using var abort = ct.Register(state => ((TcpClient)state).Dispose(), tcp);
            await tcp.ConnectAsync(host, port).ConfigureAwait(false);

            var tap = new TlsRecordTap(tcp.GetStream());
            // Trusts any certificate: the server has a throwaway one and the connection carries nothing of value. The
            // product has no such callback; WrapAsync, which applies the strict one, is why this builds its own stream.
            using var tls = new SslStream(tap, leaveInnerStreamOpen: false, (sender, certificate, chain, errors) => true);
            var options = SslStreamTlsProvider.BuildAlpnOptions(host, AlpnProtocols.H2AndHttp11);
            if (allowRenegotiation.HasValue)
                options.AllowRenegotiation = allowRenegotiation.Value;
            await tls.AuthenticateAsClientAsync(options, ct).ConfigureAwait(false);

            string alpn = ReadAlpn(tls);
            string handshake = "tls=" + tls.SslProtocol + " alpn=" + alpn;
            if (alpn != AlpnProtocols.H2)
                return new RenegotiationResult(RenegotiationOutcome.Http2NotNegotiated, handshake);
            if (tls.SslProtocol != SslProtocols.Tls12)
                throw new InvalidOperationException("The server must negotiate TLS 1.2 (TLS 1.3 has no renegotiation): " + handshake);

            tap.WatchFromNow();
            // No liveness PING: the server answers none while it waits, so a client that ignores it would look like a refusal.
            var http2 = new Http2Options { PingInterval = TimeSpan.Zero };
            using var connection = new Http2Connection(tls, http2, new StreamingOptions());
            await connection.InitializeAsync(ct).ConfigureAwait(false);
            await GetAsync(connection, host, port, "/first", ct).ConfigureAwait(false);

            try
            {
                await GetAsync(connection, host, port, "/renegotiate", ct).ConfigureAwait(false);
                return new RenegotiationResult(
                    tap.ClientSentHandshake ? RenegotiationOutcome.Renegotiated : RenegotiationOutcome.NotRequested,
                    handshake + " the server answered the second request");
            }
            catch (Exception ex)
            {
                return new RenegotiationResult(Classify(tap, connection, ct), handshake + " error=" + Describe(ex));
            }
        }

        private static RenegotiationOutcome Classify(TlsRecordTap tap, Http2Connection connection, CancellationToken ct)
        {
            if (tap.ClientSentHandshake)
                return RenegotiationOutcome.Renegotiated;
            if (ct.IsCancellationRequested)
                return RenegotiationOutcome.NoReaction;
            if (!tap.PeerRequestedHandshake)
                return RenegotiationOutcome.NotRequested;
            if (tap.PeerEnded)
                return RenegotiationOutcome.EndedByServer;
            return connection.IsAlive ? RenegotiationOutcome.OnlyTheRequestFailed : RenegotiationOutcome.Refused;
        }

        private static async Task GetAsync(Http2Connection connection, string host, int port, string path, CancellationToken ct)
        {
            var request = new UHttpRequest(HttpMethod.GET, new UriBuilder("https", host, port, path).Uri);
            using var response = await TransportDispatchHelper.CollectResponseAsync(
                connection.DispatchAsync, request, new RequestContext(request), ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidOperationException(path + " answered " + (int)response.StatusCode);
        }

        // Unity's Mono class library (Editor and IL2CPP players) throws here: it has no ALPN (mono#12880).
        private static string ReadAlpn(SslStream tls)
        {
            try
            {
                var protocol = tls.NegotiatedApplicationProtocol;
                return protocol.Protocol.IsEmpty ? "none" : protocol.ToString();
            }
            catch (PlatformNotSupportedException)
            {
                return "unsupported-by-this-runtime";
            }
        }

        private static string Describe(Exception ex)
        {
            string text = ex.GetType().Name + ": " + ex.Message;
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                text += " <- " + inner.GetType().Name + ": " + inner.Message;
            return text;
        }
    }
}
