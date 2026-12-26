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
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #906: providers classify a failed handshake with <see cref="TlsHandshakeException.Category"/>
    /// and the transport maps it explicitly. Only a certificate verdict is a
    /// <see cref="UHttpErrorType.CertificateError"/>; negotiation failures such as handshake_failure
    /// and protocol_version are non-retryable <see cref="UHttpErrorType.TlsError"/> (#1351), and the reason
    /// the TLS stack gave reaches <see cref="UHttpError.Message"/>.
    /// </summary>
    [TestFixture]
    public class TlsFailureCategoryTests
    {
        private const byte HandshakeFailure = 40;
        private const byte BadCertificate = 42;
        private const byte ProtocolVersion = 70;

        private sealed class ThrowingTlsProvider : ITlsProvider
        {
            private readonly Exception _failure;

            public ThrowingTlsProvider(Exception failure)
            {
                _failure = failure;
            }

            public string ProviderName => "Throwing";

            public bool IsAlpnSupported() => true;

            public Task<TlsResult> WrapAsync(
                Stream innerStream, string host, string[] alpnProtocols, CancellationToken ct)
            {
                innerStream.Dispose();
                return Task.FromException<TlsResult>(_failure);
            }
        }

        [SetUp]
        [TearDown]
        public void ResetProbeState()
        {
            // A PlatformCapability failure under Auto is recorded in the SslStream diagnostics.
            TlsProviderSelector.ResetProbeState();
        }

        /// <summary>Reads the ClientHello record, answers with one fatal alert record.</summary>
        private static BouncyCastleLoopbackServer StartAlertServer(byte alertDescription)
        {
            return BouncyCastleLoopbackServer.StartRaw(stream =>
            {
                var header = new byte[5];
                BouncyCastleLoopbackServer.ReadExact(stream, header, 5);
                int length = (header[3] << 8) | header[4];
                BouncyCastleLoopbackServer.ReadExact(stream, new byte[length], length);

                // TLSPlaintext { alert(21), legacy_record_version 0x0303, length 2, fatal(2), desc }
                var alert = new byte[] { 0x15, 0x03, 0x03, 0x00, 0x02, 0x02, alertDescription };
                stream.Write(alert, 0, alert.Length);
                stream.Flush();
                BouncyCastleLoopbackServer.DrainUntilClosed(stream);
            });
        }

        private static UHttpException SendThroughTransport(TcpConnectionPool pool, TlsBackend backend, int port)
        {
            return AssertAsync.ThrowsAsync<UHttpException>(async () =>
            {
                using (pool)
                using (var transport = new RawSocketTransport(pool, backend))
                {
                    var pipeline = new TestInterceptorPipeline(Array.Empty<IHttpInterceptor>(), transport);
                    var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://localhost:{port}/"))
                        .WithTimeout(TimeSpan.FromSeconds(30));
                    using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));
                }
            });
        }

        [TestCase(HandshakeFailure, "handshake_failure(40)")]
        [TestCase(ProtocolVersion, "protocol_version(70)")]
        public void BouncyCastle_NegotiationAlert_IsNotACertificateError(byte description, string text)
        {
            BouncyCastleLoopbackServer.GetProviderOrFail();
            using var server = StartAlertServer(description);

            var ex = SendThroughTransport(
                new TcpConnectionPool(tlsBackend: TlsBackend.BouncyCastle), TlsBackend.BouncyCastle, server.Port);

            Assert.AreEqual(UHttpErrorType.TlsError, ex.HttpError.Type, ex.ToString());
            Assert.IsFalse(ex.HttpError.IsRetryable(), "The same handshake gets the same answer.");
            StringAssert.Contains(text, ex.HttpError.Message);
            StringAssert.Contains("received from the server", ex.HttpError.Message);
            var tls = ex.HttpError.InnerException as TlsHandshakeException;
            Assert.IsNotNull(tls, "The classified exception is the cause: " + ex.HttpError.InnerException);
            Assert.AreEqual(TlsFailureCategory.Negotiation, tls.Category);
            Assert.AreEqual(1, server.AcceptedConnections);
        }

        [Test]
        public void BouncyCastle_CertificateAlert_StaysCertificateError()
        {
            BouncyCastleLoopbackServer.GetProviderOrFail();
            using var server = StartAlertServer(BadCertificate);

            var ex = SendThroughTransport(
                new TcpConnectionPool(tlsBackend: TlsBackend.BouncyCastle), TlsBackend.BouncyCastle, server.Port);

            Assert.AreEqual(UHttpErrorType.CertificateError, ex.HttpError.Type, ex.ToString());
            StringAssert.Contains("bad_certificate(42)", ex.HttpError.Message);
        }

        [Test]
        public void BouncyCastle_SentAlert_MessageCarriesTheVerifierReason()
        {
            var provider = BouncyCastleLoopbackServer.GetProviderOrFail();
            using var server = BouncyCastleLoopbackServer.TryStartTls(_ => { });
            if (server == null)
            {
                TestRequirements.IgnoreEnvironment("The committed test certificate could not be loaded in this runtime.");
                return;
            }

            // The host check runs before path validation on every platform; the same path carries
            // the "unsupported on Linux" reason of the verifier (certificate_unknown).
            var ex = AssertAsync.ThrowsAsync<TlsHandshakeException>(async () =>
            {
                var stream = await BouncyCastleLoopbackServer.ConnectAsync(server.Port).ConfigureAwait(false);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await provider.WrapAsync(stream, "wrong.example", new[] { "http/1.1" }, cts.Token)
                    .ConfigureAwait(false);
            });

            Assert.AreEqual(TlsFailureCategory.Certificate, ex.Category);
            StringAssert.Contains("bad_certificate(42) sent to the server", ex.Message);
            StringAssert.Contains("does not match host 'wrong.example'", ex.Message,
                "The reason must be in the outer message, not only in the cause.");
        }

        [TestCase(TlsFailureCategory.Certificate, UHttpErrorType.CertificateError)]
        [TestCase(TlsFailureCategory.Negotiation, UHttpErrorType.TlsError)]
        [TestCase(TlsFailureCategory.PlatformCapability, UHttpErrorType.TlsError)]
        [TestCase(TlsFailureCategory.Configuration, UHttpErrorType.InvalidRequest)]
        public void Transport_MapsEachCategoryExplicitly(TlsFailureCategory category, UHttpErrorType expected)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var failure = new TlsHandshakeException(category, "TLS handshake failed: detail " + category);
                var provider = new ThrowingTlsProvider(failure);

                var ex = SendThroughTransport(new TcpConnectionPool(
                    new TcpConnectionPoolSeams(tlsProviderResolver: _ => provider)), TlsBackend.Auto, port);

                Assert.AreEqual(expected, ex.HttpError.Type, ex.ToString());
                Assert.IsFalse(ex.HttpError.IsRetryable());
                Assert.AreEqual(failure.Message, ex.HttpError.Message);
                Assert.AreSame(failure, ex.HttpError.InnerException);
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public void MissingBouncyCastleModule_IsAConfigurationError()
        {
            var registered = TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(null);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var resolved = Assert.Throws<TlsHandshakeException>(
                    () => TlsProviderSelector.ResolveProvider(TlsBackend.BouncyCastle));
                Assert.AreEqual(TlsFailureCategory.Configuration, resolved.Category);
                StringAssert.Contains(TlsProviderSelector.BouncyCastleDefine, resolved.Message);

                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var ex = SendThroughTransport(
                    new TcpConnectionPool(tlsBackend: TlsBackend.BouncyCastle), TlsBackend.BouncyCastle, port);

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type, ex.ToString());
                StringAssert.Contains(TlsProviderSelector.BouncyCastleDefine, ex.HttpError.Message);
            }
            finally
            {
                listener.Stop();
                TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(registered);
            }
        }

        [Test]
        public void SslStream_CallbackRejection_IsACertificateFailure()
        {
            var failure = SslStreamTlsProvider.ClassifyHandshakeFailure(
                new AuthenticationException("The remote certificate is invalid according to the validation procedure."),
                SslPolicyErrors.RemoteCertificateNameMismatch);

            var tls = failure as TlsHandshakeException;
            Assert.IsNotNull(tls);
            Assert.AreEqual(TlsFailureCategory.Certificate, tls.Category);
            StringAssert.Contains("RemoteCertificateNameMismatch", tls.Message);
            StringAssert.Contains("validation procedure", tls.Message);
        }

        [Test]
        public void SslStream_AuthenticationWithoutCertificateVerdict_IsANegotiationFailure()
        {
            var failure = SslStreamTlsProvider.ClassifyHandshakeFailure(
                new AuthenticationException("Authentication failed because the remote party sent a TLS alert: 'HandshakeFailure'."),
                SslPolicyErrors.None) as TlsHandshakeException;

            Assert.IsNotNull(failure);
            Assert.AreEqual(TlsFailureCategory.Negotiation, failure.Category);
            StringAssert.Contains("HandshakeFailure", failure.Message);
        }

        [Test]
        public void SslStream_PlatformFailures_ArePlatformCapability()
        {
            var sspi = SslStreamTlsProvider.ClassifyHandshakeFailure(
                new AuthenticationException("A call to SSPI failed, see inner exception.",
                    new TypeInitializationException("System.Net.ServicePointManager", null)),
                SslPolicyErrors.None) as TlsHandshakeException;
            var noAlpn = SslStreamTlsProvider.ClassifyHandshakeFailure(
                new PlatformNotSupportedException("no ALPN"), SslPolicyErrors.None) as TlsHandshakeException;

            Assert.AreEqual(TlsFailureCategory.PlatformCapability, sspi?.Category);
            Assert.AreEqual(TlsFailureCategory.PlatformCapability, noAlpn?.Category);
            Assert.IsTrue(TlsProviderSelector.IsPlatformTlsException(sspi), "Diagnostics still see the platform failure.");
        }

        [Test]
        public void SslStream_TransientAndAlreadyClassifiedFailures_PassThrough()
        {
            Assert.IsNull(SslStreamTlsProvider.ClassifyHandshakeFailure(new IOException("reset"), SslPolicyErrors.None));
            Assert.IsNull(SslStreamTlsProvider.ClassifyHandshakeFailure(new OperationCanceledException(), SslPolicyErrors.None));
            Assert.IsNull(SslStreamTlsProvider.ClassifyHandshakeFailure(
                new TlsHandshakeException(TlsFailureCategory.Negotiation, "x"), SslPolicyErrors.RemoteCertificateChainErrors));
        }

        [Test]
        public void SslStream_TlsBelowMinimum_IsANegotiationFailure()
        {
#pragma warning disable SYSLIB0039, CS0618 // TLS 1.1 is named only to prove it is rejected
            var ex = Assert.Throws<TlsHandshakeException>(
                () => SslStreamTlsProvider.EnsureMinimumTlsVersion(SslProtocols.Tls11));
#pragma warning restore SYSLIB0039, CS0618
            Assert.AreEqual(TlsFailureCategory.Negotiation, ex.Category);
        }
    }
}
