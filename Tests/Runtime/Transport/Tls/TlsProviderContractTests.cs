using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tls;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #933: the <see cref="ITlsProvider"/> contract. Providers are registered per backend, the
    /// built-in SslStream provider is identified by a property (never by
    /// <see cref="ITlsProvider.ProviderName"/>), and every failed <see cref="ITlsProvider.WrapAsync"/>
    /// disposes the inner stream, in both providers, including the checks before the handshake.
    /// </summary>
    [TestFixture]
    public class TlsProviderContractTests
    {
        private static readonly string[] H2Only = { "h2" };

        private ITlsProvider _bouncyCastle;
        private ITlsProvider _sslStream;

        private sealed class DisposeTrackingStream : MemoryStream
        {
            private int _disposed;

            public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

            protected override void Dispose(bool disposing)
            {
                Interlocked.Exchange(ref _disposed, 1);
                base.Dispose(disposing);
            }
        }

        private sealed class StubTlsProvider : ITlsProvider
        {
            public string ProviderName => "SslStream";

            public bool IsAlpnSupported() => false;

            public Task<TlsResult> WrapAsync(Stream innerStream, string host, string[] alpnProtocols, CancellationToken ct) =>
                throw new NotSupportedException();
        }

        [SetUp]
        public void SetUp()
        {
            _bouncyCastle = TlsProviderSelector.ExchangeProviderForTesting(TlsBackend.BouncyCastle, null);
            _sslStream = TlsProviderSelector.ExchangeProviderForTesting(TlsBackend.SslStream, null);
        }

        [TearDown]
        public void TearDown()
        {
            TlsProviderSelector.ExchangeProviderForTesting(TlsBackend.BouncyCastle, _bouncyCastle);
            TlsProviderSelector.ExchangeProviderForTesting(TlsBackend.SslStream, _sslStream);
        }

        // SetUp cleared the slot; the provider the glue registered is the one under test.
        private ITlsProvider RequireBouncyCastle() =>
            _bouncyCastle ?? BouncyCastleLoopbackServer.GetProviderOrFail();

        [Test]
        public void Register_IsKeyedByBackend_AndRejectsAuto()
        {
            var stub = new StubTlsProvider();

            Assert.Throws<ArgumentException>(() => TlsProviderSelector.Register(TlsBackend.Auto, stub));
            Assert.Throws<ArgumentException>(() => TlsProviderSelector.Register((TlsBackend)99, stub));
            Assert.Throws<ArgumentNullException>(() => TlsProviderSelector.Register(TlsBackend.BouncyCastle, null));

            TlsProviderSelector.Register(TlsBackend.BouncyCastle, stub);
            Assert.That(TlsProviderSelector.GetProvider(TlsBackend.BouncyCastle), Is.SameAs(stub));
            Assert.That(TlsProviderSelector.GetProvider(TlsBackend.SslStream), Is.SameAs(SslStreamTlsProvider.Instance),
                "Registering one backend leaves the others alone.");
        }

        [Test]
        public void EmptySslStreamSlot_IsTheBuiltInProvider_ForExplicitAndAuto()
        {
            Assert.That(TlsProviderSelector.GetProvider(TlsBackend.SslStream), Is.SameAs(SslStreamTlsProvider.Instance));
            Assert.That(TlsProviderSelector.GetProvider(TlsBackend.Auto), Is.SameAs(SslStreamTlsProvider.Instance));
        }

        [Test]
        public void Identity_IsAProperty_NotTheProviderName()
        {
            Assert.IsTrue(TlsProviderSelector.IsSslStreamProvider(SslStreamTlsProvider.Instance));
            Assert.AreEqual(TlsBackend.SslStream, ((IBuiltInTlsProvider)SslStreamTlsProvider.Instance).Backend);

            var impostor = new StubTlsProvider();
            Assert.AreEqual("SslStream", impostor.ProviderName);
            Assert.IsFalse(TlsProviderSelector.IsSslStreamProvider(impostor),
                "A third-party provider that reports the name \"SslStream\" is not the platform provider.");
            Assert.IsFalse(TlsProviderSelector.IsSslStreamProvider(null));
        }

        [Test]
        public void BouncyCastle_IdentifiesItsBackend()
        {
            var provider = RequireBouncyCastle();

            Assert.AreEqual(TlsBackend.BouncyCastle, ((IBuiltInTlsProvider)provider).Backend);
            Assert.IsFalse(TlsProviderSelector.IsSslStreamProvider(provider));
        }

        [Test]
        public void BouncyCastle_ArgumentFailure_DisposesInnerStream()
        {
            var provider = RequireBouncyCastle();
            var stream = new DisposeTrackingStream();

            AssertAsync.ThrowsAsync<ArgumentNullException>(() => provider.WrapAsync(stream, null, H2Only, CancellationToken.None));

            Assert.IsTrue(stream.IsDisposed, "WrapAsync owns the inner stream from the call on, also on an argument failure.");
        }

        [Test]
        public void BouncyCastle_PreCanceled_DisposesInnerStream()
        {
            var provider = RequireBouncyCastle();
            var stream = new DisposeTrackingStream();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.That(() => AssertAsync.Run(() => provider.WrapAsync(stream, "localhost", H2Only, cts.Token)),
                Throws.InstanceOf<OperationCanceledException>());

            Assert.IsTrue(stream.IsDisposed);
        }

        [Test]
        public void SslStream_ArgumentFailure_DisposesInnerStream()
        {
            var stream = new DisposeTrackingStream();

            AssertAsync.ThrowsAsync<ArgumentNullException>(
                () => SslStreamTlsProvider.Instance.WrapAsync(stream, "", H2Only, CancellationToken.None));

            Assert.IsTrue(stream.IsDisposed, "WrapAsync owns the inner stream from the call on, also on an argument failure.");
        }

        [Test]
        public void SslStream_PreCanceled_DisposesInnerStream()
        {
            var stream = new DisposeTrackingStream();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.That(() => AssertAsync.Run(() => SslStreamTlsProvider.Instance.WrapAsync(stream, "localhost", H2Only, cts.Token)),
                Throws.InstanceOf<OperationCanceledException>());

            Assert.IsTrue(stream.IsDisposed);
        }

        [Test]
        public void SslStream_AlpnUnavailableBeforeTheHandshake_IsPlatformCapability_AndDisposesInnerStream()
        {
            // No ALPN on this provider and an h2-only offer: the request cannot be served, and this is
            // decided before the SslStream exists (#171).
            var provider = new SslStreamTlsProvider(simulateNoAlpn: true, (ssl, ct) => Task.CompletedTask);
            var stream = new DisposeTrackingStream();

            var ex = AssertAsync.ThrowsAsync<TlsHandshakeException>(
                () => provider.WrapAsync(stream, "localhost", H2Only, CancellationToken.None));

            Assert.AreEqual(TlsFailureCategory.PlatformCapability, ex.Category);
            Assert.IsInstanceOf<PlatformNotSupportedException>(ex.InnerException);
            Assert.IsTrue(stream.IsDisposed);
        }

        [Test]
        public void SslStream_HandshakeFailure_IsClassified_AndDisposesInnerStream()
        {
            var provider = new SslStreamTlsProvider(
                simulateNoAlpn: false,
                (ssl, ct) => Task.FromException(new AuthenticationException("The remote party sent a TLS alert: 'ProtocolVersion'.")));
            var stream = new DisposeTrackingStream();

            var ex = AssertAsync.ThrowsAsync<TlsHandshakeException>(
                () => provider.WrapAsync(stream, "localhost", H2Only, CancellationToken.None));

            Assert.AreEqual(TlsFailureCategory.Negotiation, ex.Category, "The certificate callback never rejected a chain.");
            StringAssert.Contains("ProtocolVersion", ex.Message);
            Assert.IsTrue(stream.IsDisposed);
        }

        [Test]
        public void WebSocket_ProviderResolutionFailure_ClosesTheConnectedSocket()
        {
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var accept = listener.AcceptTcpClientAsync();
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    using var transport = new RawSocketWebSocketTransport(TlsBackend.SslStream);

                    // Not an ITlsProvider: the resolver throws after the TCP connect, before any TLS byte.
                    var options = new WebSocketConnectionOptions { TlsProvider = new object() };
                    ArgumentException failure = null;
                    try
                    {
                        using var connected = await transport.ConnectAsync(
                            new Uri("wss://127.0.0.1:" + port + "/"), options, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (ArgumentException ex)
                    {
                        failure = ex;
                    }

                    Assert.IsNotNull(failure, "A TlsProvider that is not an ITlsProvider must be rejected.");

                    // The old code resolved the provider outside the try that disposes the stream: the
                    // connected socket stayed open and this read never completed (the bound fails it).
                    using var server = await accept.ConfigureAwait(false);
                    int read = await server.GetStream().ReadAsync(new byte[1], 0, 1).ConfigureAwait(false);
                    Assert.AreEqual(0, read, "The client socket was not closed after the resolver failure.");
                }
                finally
                {
                    listener.Stop();
                }
            }, TimeSpan.FromSeconds(30));
        }
    }
}
