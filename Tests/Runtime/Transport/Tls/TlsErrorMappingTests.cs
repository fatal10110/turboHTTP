using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #827, #934: the TLS provider is resolved before DNS and before any socket (direct and through a
    /// CONNECT tunnel), and a backend the build lacks or this platform cannot use (BouncyCastle on Linux,
    /// which has no certificate verifier) is a non-retryable InvalidRequest with a message naming the
    /// cause; IsBouncyCastleAvailable and the HTTP/2 capability probe report it unavailable there.
    /// </summary>
    [TestFixture]
    public sealed class TlsErrorMappingTests
    {
        private ITlsProvider _registeredBouncyCastle;
        private byte[][] _savedAnchors;

        [SetUp]
        public void SetUp()
        {
            _registeredBouncyCastle = TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(null);
            // Production state: no test trust anchors (they make BouncyCastle usable on Linux).
            _savedAnchors = ServerCertificateVerifier.SnapshotTestTrustAnchors();
            ServerCertificateVerifier.RestoreTestTrustAnchors(null);
        }

        [TearDown]
        public void TearDown()
        {
            ServerCertificateVerifier.RestoreTestTrustAnchors(_savedAnchors);
            TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(_registeredBouncyCastle);
        }

        [Test]
        public void BuiltInBouncyCastle_IsUnusableOnLinux_AndTheCapabilityProbeReportsNoHttp2()
        {
            var builtIn = new BuiltInBouncyCastleStub();

            Assert.IsFalse(TlsProviderSelector.IsBouncyCastleUsable(builtIn, VerifierPlatform.Linux));
            Assert.IsTrue(TlsProviderSelector.IsBouncyCastleUsable(builtIn, VerifierPlatform.Windows));
            Assert.IsTrue(TlsProviderSelector.IsBouncyCastleUsable(builtIn, VerifierPlatform.MacOS));
            Assert.IsTrue(TlsProviderSelector.IsBouncyCastleUsable(builtIn, VerifierPlatform.Other));
            Assert.IsFalse(TlsProviderSelector.IsBouncyCastleUsable(null, VerifierPlatform.Windows));
            // A provider that is not the built-in one does not verify through ServerCertificateVerifier.
            Assert.IsTrue(TlsProviderSelector.IsBouncyCastleUsable(new StubProvider(), VerifierPlatform.Linux));

            // The HTTP/2 probe (RawSocketTransport.ProbeCapabilities) reads IsBouncyCastleAvailable.
            Assert.AreEqual(TransportCapabilities.None, RawSocketTransport.CapabilitiesFor(
                sslStreamAlpn: false,
                TlsProviderSelector.IsBouncyCastleUsable(builtIn, VerifierPlatform.Linux)));

            // On this host IsBouncyCastleAvailable agrees with the platform rule.
            TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(builtIn);
            Assert.AreEqual(
                ServerCertificateVerifier.CurrentPlatform != VerifierPlatform.Linux,
                TlsProviderSelector.IsBouncyCastleAvailable());
        }

        [Test]
        public void BuiltInBouncyCastle_OnLinux_IsUsableOnlyWithTestTrustAnchors()
        {
            // With test anchors (loopback fixtures, the interop harnesses) the Linux verifier accepts the
            // chains to those anchors, so it does not reject every chain and the provider is not refused.
            var builtIn = new BuiltInBouncyCastleStub();
            Assert.IsTrue(TlsProviderSelector.IsBouncyCastleUsable(builtIn, VerifierPlatform.Linux, testTrustAnchors: true));
            Assert.IsFalse(TlsProviderSelector.IsBouncyCastleUsable(null, VerifierPlatform.Linux, testTrustAnchors: true));

            TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(builtIn);
            Assert.Throws<TlsHandshakeException>(
                () => TlsProviderSelector.ResolveProvider(TlsBackend.BouncyCastle, VerifierPlatform.Linux));
            TlsPlatformCapabilities.GetSummary();

            ServerCertificateVerifier.AddTestTrustAnchor(new byte[] { 0x30, 0x00 });
            Assert.AreSame(builtIn, TlsProviderSelector.ResolveProvider(TlsBackend.BouncyCastle, VerifierPlatform.Linux));
            Assert.IsTrue(TlsProviderSelector.IsBouncyCastleAvailable());
            // The cached capability summary follows the anchors (it would be stale on Linux otherwise).
            Assert.AreEqual(TlsProviderSelector.IsBouncyCastleAvailable(), TlsPlatformCapabilities.GetSummary().IsBouncyCastleAvailable);

            // Cleared again (production): refused before connecting.
            ServerCertificateVerifier.RestoreTestTrustAnchors(null);
            Assert.Throws<TlsHandshakeException>(
                () => TlsProviderSelector.ResolveProvider(TlsBackend.BouncyCastle, VerifierPlatform.Linux));
            Assert.AreEqual(TlsProviderSelector.IsBouncyCastleAvailable(), TlsPlatformCapabilities.GetSummary().IsBouncyCastleAvailable);
        }

        [Test]
        public void BouncyCastleOnLinux_IsAConfigurationError_ReportedAsNonRetryableInvalidRequest()
        {
            TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(new BuiltInBouncyCastleStub());

            var tls = Assert.Throws<TlsHandshakeException>(
                () => TlsProviderSelector.ResolveProvider(TlsBackend.BouncyCastle, VerifierPlatform.Linux));
            Assert.AreEqual(TlsFailureCategory.Configuration, tls.Category);
            StringAssert.Contains("unsupported on Linux", tls.Message);

            var error = MapToHttpError(tls);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, error.Type);
            Assert.IsFalse(error.IsRetryable());
            StringAssert.Contains("unsupported on Linux", error.Message);

            // Elsewhere the same registration resolves.
            Assert.IsNotNull(TlsProviderSelector.ResolveProvider(TlsBackend.BouncyCastle, VerifierPlatform.Windows));
        }

        [Test]
        public void MissingBouncyCastleModule_NamesTheDefine_NotARegistrationCallThatCannotExist()
        {
            var tls = Assert.Throws<TlsHandshakeException>(
                () => TlsProviderSelector.ResolveProvider(TlsBackend.BouncyCastle));
            Assert.AreEqual(TlsFailureCategory.Configuration, tls.Category);
            StringAssert.Contains(TlsProviderSelector.BouncyCastleDefine, tls.Message);
            Assert.That(tls.Message, Does.Not.Contain("EnsureRegistered"));

            var error = MapToHttpError(tls);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, error.Type);
            Assert.IsFalse(error.IsRetryable());
        }

        [Test]
        public void ProviderResolutionFailures_AreNonRetryable_AndKeepTheirMessage()
        {
            // #827: the missing provider (Configuration) and no usable platform TLS under Auto
            // (PlatformCapability, from PlatformNotSupportedException) are never retryable network errors.
            var configuration = MapToHttpError(new TlsHandshakeException(
                TlsFailureCategory.Configuration, "backend missing", new InvalidOperationException("backend missing")));
            Assert.AreEqual(UHttpErrorType.InvalidRequest, configuration.Type);
            Assert.IsFalse(configuration.IsRetryable());
            Assert.AreEqual("backend missing", configuration.Message);

            var platform = MapToHttpError(new TlsHandshakeException(
                TlsFailureCategory.PlatformCapability, "no platform TLS", new PlatformNotSupportedException("no platform TLS")));
            Assert.AreEqual(UHttpErrorType.TlsError, platform.Type);
            Assert.IsFalse(platform.IsRetryable());
            Assert.AreEqual("no platform TLS", platform.Message);
        }

        [Test]
        public void Pool_ResolvesTheProvider_BeforeConnecting()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                int resolverCalls = 0;
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(tlsProviderResolver: backend =>
                    {
                        Interlocked.Increment(ref resolverCalls);
                        throw new TlsHandshakeException(TlsFailureCategory.Configuration, "backend missing");
                    }), tlsBackend: TlsBackend.BouncyCastle);

                var tls = AssertAsync.ThrowsAsync<TlsHandshakeException>(async () =>
                {
                    using var lease = await pool.GetConnectionAsync("127.0.0.1", port, secure: true, CancellationToken.None);
                });

                Assert.AreEqual(TlsFailureCategory.Configuration, tls.Category);
                Assert.AreEqual(1, Volatile.Read(ref resolverCalls));
                // A completed TCP connect sits in the backlog until accepted: none may have been made.
                Assert.IsFalse(listener.Pending(), "A TCP connection was opened for an unusable TLS backend.");
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public void DirectHttps_WithAnUnusableBackend_FailsAsInvalidRequest_WithoutAConnection()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var transport = new RawSocketTransport(tlsBackend: TlsBackend.BouncyCastle);
                var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://127.0.0.1:{port}/"))
                    .WithTimeout(TimeSpan.FromSeconds(30));

                var ex = SendExpectingFailure(transport, request);

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type, ex.ToString());
                Assert.IsFalse(ex.HttpError.IsRetryable());
                StringAssert.Contains(TlsProviderSelector.BouncyCastleDefine, ex.HttpError.Message);
                Assert.IsFalse(listener.Pending(), "A TCP connection was opened for an unusable TLS backend.");
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public void ProxiedHttps_WithAnUnusableBackend_FailsAsInvalidRequest_WithoutAProxyConnection()
        {
            var proxyListener = new TcpListener(IPAddress.Loopback, 0);
            proxyListener.Start();
            try
            {
                int proxyPort = ((IPEndPoint)proxyListener.LocalEndpoint).Port;
                using var transport = new RawSocketTransport(tlsBackend: TlsBackend.BouncyCastle);
                var proxy = new ProxySettings
                {
                    Address = new Uri("http://127.0.0.1:" + proxyPort),
                    UseEnvironmentVariables = false
                };
                // Before #827 the CONNECT went out and waited for a reply the listener never sends,
                // so the old code fails this test by its timeout.
                var request = TestHelpers.AllowLoopbackCleartext(
                    new UHttpRequest(HttpMethod.GET, new Uri("https://origin.example/secure"))
                        .WithTimeout(TimeSpan.FromSeconds(5))
                        .WithMetadata(RequestMetadataKeys.ProxySettings, proxy));

                var ex = SendExpectingFailure(transport, request);

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type, ex.ToString());
                StringAssert.Contains(TlsProviderSelector.BouncyCastleDefine, ex.HttpError.Message);
                Assert.IsFalse(proxyListener.Pending(), "A proxy connection was opened for an unusable TLS backend.");
            }
            finally
            {
                proxyListener.Stop();
            }
        }

        private static UHttpError MapToHttpError(Exception failure)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"));
            using var caller = new CancellationTokenSource();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            var mapped = RawSocketTransport.MapDispatchAttemptFailure(
                failure, request, new RequestContext(request), timeout, caller.Token);
            Assert.IsInstanceOf<UHttpException>(mapped);
            Assert.AreSame(failure, mapped.InnerException);
            return ((UHttpException)mapped).HttpError;
        }

        private static UHttpException SendExpectingFailure(RawSocketTransport transport, UHttpRequest request)
        {
            return AssertAsync.ThrowsAsync<UHttpException>(async () =>
            {
                var pipeline = new TestInterceptorPipeline(Array.Empty<IHttpInterceptor>(), transport);
                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));
            });
        }

        /// <summary>A provider never asked to handshake.</summary>
        private class StubProvider : ITlsProvider
        {
            public string ProviderName => "Stub";

            public Task<TlsResult> WrapAsync(Stream innerStream, string host, string[] alpnProtocols,
                CancellationToken ct) => throw new NotSupportedException();

            public bool IsAlpnSupported() => true;
        }

        /// <summary>Stands in for the built-in BouncyCastle provider (identity by IBuiltInTlsProvider, #933).</summary>
        private sealed class BuiltInBouncyCastleStub : StubProvider, IBuiltInTlsProvider
        {
            public TlsBackend Backend => TlsBackend.BouncyCastle;
        }
    }
}
