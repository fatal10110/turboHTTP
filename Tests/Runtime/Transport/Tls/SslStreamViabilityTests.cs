using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #935: the SslStream provider records its own viability diagnostics in
    /// <see cref="SslStreamTlsProvider.WrapAsync"/>, so a handshake started by a CONNECT tunnel or the
    /// WebSocket transport is recorded like a direct one; a later success clears a recorded failure,
    /// and the play-session bootstrap clears it too. #931: the public summary follows the record
    /// without <c>RefreshForTesting</c>.
    /// </summary>
    [TestFixture]
    public sealed class SslStreamViabilityTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [SetUp]
        [TearDown]
        public void ResetProbeState()
        {
            TlsProviderSelector.ResetProbeState();
        }

        [Test]
        public void DirectHandshake_PlatformFailure_IsRecorded_AndTheSummaryFollows()
        {
            var before = TlsPlatformCapabilities.GetSummary();
            Assert.IsFalse(before.IsSystemTlsKnownBroken);
            Assert.AreEqual(TlsBackend.SslStream, before.RecommendedBackend);

            var failure = AssertAsync.ThrowsAsync<TlsHandshakeException>(
                () => PlatformFailingProvider().WrapAsync(new DiscardStream(), "localhost", AlpnProtocols.Http11Only, CancellationToken.None));

            Assert.AreEqual(TlsFailureCategory.PlatformCapability, failure.Category, failure.ToString());
            Assert.IsTrue(TlsProviderSelector.IsSslStreamKnownBroken(),
                "The provider records a platform failure whoever called it.");
            var after = TlsPlatformCapabilities.GetSummary();
            Assert.IsTrue(after.IsSystemTlsKnownBroken, "The summary must follow the record without a refresh call.");
            Assert.AreEqual(TlsBackend.Auto, after.RecommendedBackend);
            Assert.IsFalse(before.IsSystemTlsKnownBroken, "An earlier summary is a snapshot.");
        }

        [Test]
        public void DirectHandshake_NegotiationFailure_IsNotAPlatformFailure()
        {
            var provider = new SslStreamTlsProvider(
                simulateNoAlpn: false,
                handshakeOverride: (ssl, ct) => Task.FromException(new AuthenticationException("handshake_failure alert")));

            var failure = AssertAsync.ThrowsAsync<TlsHandshakeException>(
                () => provider.WrapAsync(new DiscardStream(), "localhost", AlpnProtocols.Http11Only, CancellationToken.None));

            Assert.AreEqual(TlsFailureCategory.Negotiation, failure.Category, failure.ToString());
            Assert.IsFalse(TlsProviderSelector.IsSslStreamKnownBroken());
        }

        [Test]
        public void ProxiedHandshake_PlatformFailure_IsRecorded()
        {
            using var pool = new TcpConnectionPool(
                new TcpConnectionPoolSeams(tlsProviderResolver: _ => PlatformFailingProvider()));
            var connector = new ProxyConnector(pool, http2ThroughConnectTunnels: false);
            var proxyStream = new DiscardStream("HTTP/1.1 200 Connection Established\r\n\r\n");

            AssertAsync.ThrowsAsync<TlsHandshakeException>(async () =>
            {
                using var cts = new CancellationTokenSource(Guard);
                await connector.EstablishConnectTunnelAsync(
                    proxyStream, "origin.example", 443, proxy: null, includeAuth: false, cts.Token).ConfigureAwait(false);
            });

            Assert.IsTrue(proxyStream.Disposed, "The provider owns the tunnel stream on failure (#933).");
            Assert.IsTrue(TlsProviderSelector.IsSslStreamKnownBroken(),
                "A platform failure inside a CONNECT tunnel must be recorded like a direct one.");
            Assert.IsTrue(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken);
        }

        [Test]
        public void WebSocketHandshake_PlatformFailure_IsRecorded()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                AssertAsync.Run(async () =>
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var options = new WebSocketConnectionOptions
                    {
                        HandshakeTimeout = Guard,
                        CloseHandshakeTimeout = TimeSpan.FromMilliseconds(500),
                        PingInterval = TimeSpan.Zero,
                        IdleTimeout = TimeSpan.Zero,
                        TlsProvider = PlatformFailingProvider()
                    };

                    using var transport = new RawSocketWebSocketTransport();
                    var connection = new WebSocketConnection();
                    try
                    {
                        using var guard = new CancellationTokenSource(Guard);
                        Exception failure = null;
                        try
                        {
                            await connection.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/tls"), transport, options, guard.Token)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }

                        Assert.IsInstanceOf<WebSocketException>(failure, failure?.ToString() ?? "ConnectAsync succeeded.");
                        Assert.IsFalse(guard.IsCancellationRequested, "The guard fired: " + failure);
                    }
                    finally
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }
                });

                Assert.IsTrue(TlsProviderSelector.IsSslStreamKnownBroken(),
                    "A platform failure of a wss:// handshake must be recorded like an HTTPS one.");
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public void LaterSuccess_ClearsKnownBroken_AndTheSummaryFollows()
        {
            TlsProviderSelector.RecordSslStreamHandshakeFailure(
                new TlsHandshakeException(TlsFailureCategory.PlatformCapability, "transient"));
            Assert.IsTrue(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken);

            // What WrapAsync records after a successful handshake.
            TlsProviderSelector.MarkSslStreamViable();

            Assert.IsFalse(TlsProviderSelector.IsSslStreamKnownBroken(), "Broken must not be sticky.");
            Assert.IsFalse(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken);
            Assert.AreEqual(TlsBackend.SslStream, TlsPlatformCapabilities.GetSummary().RecommendedBackend);
        }

        [Test]
        public void PlaySessionBootstrap_ClearsKnownBroken()
        {
            TlsProviderSelector.MarkSslStreamBroken(new PlatformNotSupportedException("previous session"));
            Assert.IsTrue(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken);

            // What Unity runs at SubsystemRegistration on every play-mode entry, also without a domain reload.
            TurboHttpBootstrap.RegisterDefaultTransports();

            Assert.IsFalse(TlsProviderSelector.IsSslStreamKnownBroken(),
                "A new play session must not report the previous session's platform failure.");
            Assert.IsFalse(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken);
        }

        private static SslStreamTlsProvider PlatformFailingProvider() =>
            new SslStreamTlsProvider(
                simulateNoAlpn: false,
                handshakeOverride: (ssl, ct) => Task.FromException(
                    new PlatformNotSupportedException("simulated platform TLS gap")));

        /// <summary>Serves a scripted reply, discards writes and records disposal.</summary>
        private sealed class DiscardStream : Stream
        {
            private readonly MemoryStream _reply;
            private int _disposed;

            public DiscardStream(string reply = "")
            {
                _reply = new MemoryStream(Encoding.ASCII.GetBytes(reply));
            }

            public bool Disposed => Volatile.Read(ref _disposed) != 0;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => _reply.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromResult(Read(buffer, offset, count));

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                new ValueTask<int>(_reply.Read(buffer.Span));

            public override void Write(byte[] buffer, int offset, int count) { }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                default;

            public override void Flush() { }

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                Interlocked.Exchange(ref _disposed, 1);
                base.Dispose(disposing);
            }
        }
    }
}
