using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;
using Certs = TurboHTTP.Tests.Transport.Tls.ChainValidationTestCertificates;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #33: the BouncyCastle provider validates the server certificate: chain to a trusted anchor
    /// (<see cref="ServerCertificateVerifier"/>), RFC 6125 host identity, serverAuth EKU, validity.
    /// Leaf checks run on committed certificates through <c>TurboTlsAuthentication.ValidateLeaf</c>;
    /// the chain and host cases also run end to end against the loopback TLS server, whose
    /// self-signed certificate is trusted only through the test anchor.
    /// </summary>
    [TestFixture]
    public class BouncyCastleChainValidationTests
    {
        private static readonly DateTime Now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

        private byte[][] _savedAnchors;
        private NoWindowsRootDownloads _noRootDownloads;

        [SetUp]
        public void SetUp()
        {
            _savedAnchors = ServerCertificateVerifier.SnapshotTestTrustAnchors();
            _noRootDownloads = new NoWindowsRootDownloads();
        }

        [TearDown]
        public void TearDown()
        {
            _noRootDownloads?.Dispose();
            ServerCertificateVerifier.RestoreTestTrustAnchors(_savedAnchors);
        }

        private static void AssertLeafAccepted(byte[] der, string host)
        {
            Assert.DoesNotThrow(() => TlsHostnameValidationTests.InvokeValidateLeaf(der, host, Now));
        }

        private static void AssertLeafRejected(byte[] der, string host, string alert, DateTime? now = null)
        {
            var message = TlsHostnameValidationTests.AssertTlsFatalAlert(
                () => TlsHostnameValidationTests.InvokeValidateLeaf(der, host, now ?? Now));
            StringAssert.Contains(alert, message);
        }

        [Test]
        public void Leaf_TldWildcard_RejectedForExampleCom()
        {
            AssertLeafRejected(Certs.LeafTldWildcard, "example.com", "bad_certificate");
        }

        [Test]
        public void Leaf_IdnHost_MatchesALabelSan()
        {
            AssertLeafAccepted(Certs.LeafIdn, "bücher.example");
            AssertLeafAccepted(Certs.LeafIdn, "xn--bcher-kva.example");
            AssertLeafRejected(Certs.LeafIdn, "bucher.example", "bad_certificate");
        }

        [Test]
        public void Leaf_IpAndTrailingDotHosts_Match()
        {
            AssertLeafAccepted(Certs.LeafLocalhost, "[::1]");
            AssertLeafAccepted(Certs.LeafLocalhost, "127.0.0.1");
            AssertLeafAccepted(Certs.LeafLocalhost, "localhost.");
            AssertLeafRejected(Certs.LeafLocalhost, "127.0.0.2", "bad_certificate");
            AssertLeafRejected(Certs.LeafLocalhost, "[::2]", "bad_certificate");
        }

        [Test]
        public void Leaf_CommonName_NeverIdentifiesHost()
        {
            // #929: a CN-only leaf is rejected (RFC 9525 section 6), as Android's HostnameVerifier does.
            AssertLeafRejected(Certs.LeafCnOnly, "example.com", "bad_certificate");
            AssertLeafRejected(Certs.LeafCnWithSan, "example.com", "bad_certificate");
            AssertLeafAccepted(Certs.LeafCnWithSan, "other.example");
        }

        [Test]
        public void Leaf_WrongHost_Rejected()
        {
            AssertLeafRejected(Certs.LeafLocalhost, "example.com", "bad_certificate");
        }

        [Test]
        public void Leaf_ClientAuthOnlyEku_Rejected()
        {
            AssertLeafRejected(Certs.LeafClientAuthOnly, "localhost", "bad_certificate");
        }

        [Test]
        public void Leaf_ExpiredAndNotYetValid_Rejected()
        {
            AssertLeafRejected(Certs.LeafExpired, "localhost", "certificate_expired");
            AssertLeafRejected(Certs.LeafNotYetValid, "localhost", "certificate_expired");
        }

        [Test]
        public void Loopback_SelfSignedWithoutAnchor_FailsWithAuthenticationException()
        {
            // Linux has no verifier, so the handshake fails with certificate_unknown before any anchor
            // question; VerificationFailClosedTests.Linux_ProductionConfiguration_RejectsWithNoVerifier
            // covers that rejection.
            if (ServerCertificateVerifier.CurrentPlatform == VerifierPlatform.Linux)
            {
                TestRequirements.IgnoreEnvironment("BouncyCastle has no certificate verifier on Linux (#248).");
                return;
            }

            var provider = BouncyCastleLoopbackServer.GetProviderOrFail();
            using var server = StartShortLivedServer();
            if (server == null)
                return;

            // The production configuration has no test anchor.
            ServerCertificateVerifier.RestoreTestTrustAnchors(null);

            var ex = AssertAsync.ThrowsAsync<TlsHandshakeException>(() => HandshakeAsync(provider, server.Port, "localhost"));
            StringAssert.Contains("unknown_ca", ex.ToString());
        }

        [Test]
        public void Loopback_SelfSignedWithoutAnchor_IsCertificateErrorThroughTransport()
        {
            BouncyCastleLoopbackServer.GetProviderOrFail();
            using var server = StartShortLivedServer();
            if (server == null)
                return;

            ServerCertificateVerifier.RestoreTestTrustAnchors(null);

            var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
            {
                using var pool = new TcpConnectionPool(tlsBackend: TlsBackend.BouncyCastle);
                using var transport = new RawSocketTransport(pool, TlsBackend.BouncyCastle);
                var pipeline = new TestInterceptorPipeline(Array.Empty<IHttpInterceptor>(), transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://localhost:{server.Port}/"))
                    .WithTimeout(TimeSpan.FromSeconds(30));
                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));
            });

            if (ServerCertificateVerifier.CurrentPlatform == VerifierPlatform.Linux)
            {
                // No verifier on Linux: without anchors (production) the backend is refused before
                // connecting (#934), a non-retryable InvalidRequest instead of a handshake that rejects.
                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type, ex.Message);
                StringAssert.Contains(ServerCertificateVerifier.LinuxUnsupportedDetail, ex.Message);
                return;
            }

            Assert.AreEqual(UHttpErrorType.CertificateError, ex.HttpError.Type, ex.Message);
        }

        [Test]
        public void Loopback_WrongHost_FailsWithAuthenticationException()
        {
            var provider = BouncyCastleLoopbackServer.GetProviderOrFail();
            using var server = StartServer();
            if (server == null)
                return;

            var ex = AssertAsync.ThrowsAsync<TlsHandshakeException>(() => HandshakeAsync(provider, server.Port, "wrong.example"));
            StringAssert.Contains("bad_certificate", ex.ToString());
        }

        [TestCase("localhost")]
        [TestCase("localhost.")]
        [TestCase("127.0.0.1")]
        [TestCase("[::1]")]
        public void Loopback_AnchoredCertificate_MatchingHost_Succeeds(string host)
        {
            var provider = BouncyCastleLoopbackServer.GetProviderOrFail();
            using var server = StartServer();
            if (server == null)
                return;

            AssertAsync.Run(() => HandshakeAsync(provider, server.Port, host));
        }

        private static BouncyCastleLoopbackServer StartServer()
        {
            var server = BouncyCastleLoopbackServer.TryStartTls(BouncyCastleLoopbackServer.DrainUntilClosed);
            if (server == null)
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
            return server;
        }

        // Self-signed with a validity period Apple accepts (#332; a long period on a certificate issued
        // today fails with bad_certificate, -67901, before the anchor check) and, unlike
        // TestLocalhostCertificate, registering no test anchor when loaded: the "no anchor" cases use
        // this one to reach unknown_ca on every platform.
        private static BouncyCastleLoopbackServer StartShortLivedServer()
        {
            var certificate = TestShortLivedLocalhostCertificate.TryLoad();
            if (certificate == null)
            {
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestShortLivedLocalhostCertificate) could not be loaded in this runtime.");
                return null;
            }

            return BouncyCastleLoopbackServer.StartTls(certificate, BouncyCastleLoopbackServer.DrainUntilClosed);
        }

        private static async Task HandshakeAsync(ITlsProvider provider, int port, string host)
        {
            var stream = await BouncyCastleLoopbackServer.ConnectAsync(port).ConfigureAwait(false);
            TlsResult result;
            try
            {
                using var cts = new CancellationTokenSource(Bound);
                result = await provider.WrapAsync(stream, host, Array.Empty<string>(), cts.Token).ConfigureAwait(false);
            }
            catch
            {
                stream.Dispose();
                throw;
            }

            using (Stream secure = result.SecureStream)
            {
                Assert.IsNotNull(secure);
            }
        }
    }
}
