using System;
using System.Net.Security;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #932: a throwing <see cref="TlsProviderSelector.DiagnosticLogger"/> cannot escape the
    /// viability marks that run inside the connection's handshake try/catch. #930: the capability
    /// summary follows viability transitions recorded after it was first taken. #928: an h2 ALPN
    /// offer refuses TLS renegotiation (RFC 9113 section 9.2.1).
    /// </summary>
    [TestFixture]
    public class TlsSelectorHardeningTests
    {
        private Action<string> _previousLogger;

        [SetUp]
        public void SetUp()
        {
            _previousLogger = TlsProviderSelector.DiagnosticLogger;
            TlsProviderSelector.DiagnosticLogger = null;
            TlsProviderSelector.ResetProbeState();
            TlsPlatformCapabilities.RefreshForTesting();
        }

        [TearDown]
        public void TearDown()
        {
            TlsProviderSelector.DiagnosticLogger = _previousLogger;
            TlsProviderSelector.ResetProbeState();
            TlsPlatformCapabilities.RefreshForTesting();
        }

        // ---- #932 ----------------------------------------------------------------------------

        [Test]
        public void MarkSslStreamViable_ThrowingLogger_DoesNotThrow()
        {
            int calls = 0;
            TlsProviderSelector.DiagnosticLogger = _ =>
            {
                calls++;
                throw new InvalidOperationException("logger failure");
            };

            Assert.DoesNotThrow(TlsProviderSelector.MarkSslStreamViable,
                "A logger failure must not fail a successful handshake.");
            Assert.AreEqual(1, calls, "The logger still receives the transition message.");
        }

        [Test]
        public void MarkSslStreamBroken_ThrowingLogger_DoesNotThrow()
        {
            int calls = 0;
            TlsProviderSelector.DiagnosticLogger = _ =>
            {
                calls++;
                throw new InvalidOperationException("logger failure");
            };

            Assert.DoesNotThrow(() => TlsProviderSelector.MarkSslStreamBroken(new PlatformNotSupportedException("tls")),
                "A logger failure must not replace the TLS error the caller rethrows.");
            Assert.AreEqual(1, calls);
            Assert.IsTrue(TlsProviderSelector.IsSslStreamKnownBroken());
        }

        // ---- #930 ----------------------------------------------------------------------------

        [Test]
        public void GetSummary_AfterMarkSslStreamBroken_ReflectsItWithoutRefresh()
        {
            Assert.IsFalse(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken);

            TlsProviderSelector.MarkSslStreamBroken(new PlatformNotSupportedException("tls"));

            Assert.IsTrue(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken,
                "The cached summary must not hide a failure recorded after it was taken.");
        }

        [Test]
        public void GetSummary_AfterMarkSslStreamBroken_WithThrowingLogger_StillReflectsIt()
        {
            TlsPlatformCapabilities.GetSummary();
            TlsProviderSelector.DiagnosticLogger = _ => throw new InvalidOperationException("logger failure");

            TlsProviderSelector.MarkSslStreamBroken();

            Assert.IsTrue(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken);
        }

        [Test]
        public void GetSummary_AfterResetProbeState_ClearsKnownBroken()
        {
            TlsProviderSelector.MarkSslStreamBroken();
            Assert.IsTrue(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken);

            TlsProviderSelector.ResetProbeState();

            Assert.IsFalse(TlsPlatformCapabilities.GetSummary().IsSystemTlsKnownBroken);
        }

        // ---- #928 ----------------------------------------------------------------------------

        [Test]
        public void SslStream_BuildAlpnOptions_H2Offer_DisallowsRenegotiation()
        {
            var options = SslStreamTlsProvider.BuildAlpnOptions("example.com", new[] { "h2", "http/1.1" });

            Assert.IsFalse(options.AllowRenegotiation,
                "RFC 9113 section 9.2.1: HTTP/2 over TLS 1.2 must not use renegotiation.");
        }

        [Test]
        public void SslStream_BuildAlpnOptions_Http11Offer_KeepsRuntimeDefault()
        {
            var options = SslStreamTlsProvider.BuildAlpnOptions("example.com", new[] { "http/1.1" });

            Assert.AreEqual(new SslClientAuthenticationOptions().AllowRenegotiation, options.AllowRenegotiation);
        }
    }
}
