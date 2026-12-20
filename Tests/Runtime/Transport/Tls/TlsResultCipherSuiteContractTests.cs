using System;
using System.Text.RegularExpressions;
using System.Threading;
using NUnit.Framework;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #936: <c>TlsResult.CipherSuite</c> holds what its documentation says. The BouncyCastle provider
    /// fills the negotiated suite's IANA code point as <c>0x</c> plus four uppercase hex digits, one of
    /// the suites it offers (TurboTlsClient.OfferedCipherSuites); it is not an IANA suite name.
    /// </summary>
    [TestFixture]
    public class TlsResultCipherSuiteContractTests
    {
        // TurboTlsClient.OfferedCipherSuites (RFC 8446 B.4, RFC 5289, RFC 7905).
        private static readonly string[] OfferedCodePoints =
        {
            "0x1303", "0x1301", "0x1302", "0xCCA9", "0xC02B", "0xC02C", "0xCCA8", "0xC02F", "0xC030",
        };

        [Test]
        public void BouncyCastle_CipherSuite_IsTheNegotiatedCodePointInHex()
        {
            using var server = BouncyCastleLoopbackServer.TryStartTlsAsync(BouncyCastleLoopbackServer.DrainUntilClosedAsync);
            if (server == null)
            {
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
                return;
            }

            // After the server: loading the test certificate registers the anchor BouncyCastle needs on Linux (#934).
            var provider = BouncyCastleLoopbackServer.GetProviderOrFail();

            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var inner = await BouncyCastleLoopbackServer.ConnectAsync(server.Port);
                var tls = await provider.WrapAsync(inner, "localhost", Array.Empty<string>(), cts.Token);
                using var secure = tls.SecureStream;

                Assert.AreEqual("BouncyCastle", tls.ProviderName);
                StringAssert.IsMatch("^0x[0-9A-F]{4}$", tls.CipherSuite ?? "<null>");
                CollectionAssert.Contains(OfferedCodePoints, tls.CipherSuite);
                Assert.IsFalse(Regex.IsMatch(tls.CipherSuite, "^TLS_"), "CipherSuite is a code point, not an IANA name.");
            });

            Assert.IsNull(server.HandlerError, server.HandlerError?.ToString());
        }
    }
}
