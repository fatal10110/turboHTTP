#if TURBOHTTP_INTEGRATION_TESTS
using System;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Tests.Transport.Tls;

namespace TurboHTTP.Tests.Integration
{
    /// <summary>
    /// #1474: on this runtime, an SslStream HTTP/2 connection fails when the server asks for a TLS 1.2 renegotiation
    /// (RFC 9113 section 9.2.1). Needs the server <c>Tools~/h2-interop/run.sh --serve-renegotiation</c> starts, named by
    /// <c>TURBOHTTP_H2_RENEGOTIATION_URL</c>; skipped without it. Where the runtime has no ALPN, h2 is never negotiated:
    /// the test is skipped with "h2 not negotiated", which says nothing about the refusal. A run prints one
    /// <c>renegotiation-row:</c> line, unless the TLS handshake, the TLS version or the first request fails: then the
    /// test fails with that exception alone, which says nothing about the refusal either.
    /// </summary>
    [TestFixture]
    public class SslStreamRenegotiationTests
    {
        public const string UrlVariable = "TURBOHTTP_H2_RENEGOTIATION_URL";

        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        [Test]
        [Category("Integration")]
        public void ServerAsksForRenegotiation_Http2ConnectionFails()
        {
            var server = RequireServer();
            AssertAsync.Run(async () =>
            {
                using var bound = new CancellationTokenSource(Bound);
                var result = await RenegotiationScenario.RunAsync(
                    server.DnsSafeHost, server.Port, allowRenegotiation: null, bound.Token).ConfigureAwait(false);
                TestContext.WriteLine(result.ToString());

                if (result.Outcome == RenegotiationOutcome.Http2NotNegotiated)
                {
                    if (AlpnAssert.SslStreamReportsAlpn)
                        Assert.Fail("h2 not negotiated, although this runtime's SslStream has ALPN: " + result);
                    TestRequirements.IgnoreEnvironment(
                        "h2 not negotiated: SslStream has no ALPN on this runtime (mono#12880), so the refusal is unproven here. " + result);
                }

                Assert.AreEqual(RenegotiationOutcome.Refused, result.Outcome, result.ToString());
            });
        }

        private static Uri RequireServer()
        {
            var url = Environment.GetEnvironmentVariable(UrlVariable);
            if (string.IsNullOrEmpty(url))
            {
                TestRequirements.IgnoreEnvironment(
                    UrlVariable + " is unset: no renegotiation server (start one with Tools~/h2-interop/run.sh --serve-renegotiation).");
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var server) || server.Scheme != Uri.UriSchemeHttps)
                Assert.Fail(UrlVariable + " must be an absolute https URL, got '" + url + "'.");
            return server;
        }
    }
}
#endif
