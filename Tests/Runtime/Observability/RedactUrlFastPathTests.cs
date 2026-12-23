using System;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// URL redaction returns the input instance when the URL has nothing to redact (#1050), and still rewrites
    /// every URL that has user-info, a query or (redacting everything) a fragment.
    /// </summary>
    [TestFixture]
    public sealed class RedactUrlFastPathTests
    {
        [TestCase("https://example.com/api/items")]
        [TestCase("https://example.com/users/@me")]
        [TestCase("https://example.com/a@b/c@d")]
        [TestCase("https://example.com:8443/@")]
        [TestCase("//example.com/users/@me")]
        [TestCase("/users/@me")]
        [TestCase("mailto:someone@example.com")]
        public void NothingToRedact_ReturnsTheSameInstance(string url)
        {
            Assert.AreSame(url, RedactionPolicy.Default.RedactUrl(url));
        }

        [TestCase("https://u:p@example.com/users/@me", "https://[REDACTED]@example.com/users/@me")]
        [TestCase("https://u@example.com", "https://[REDACTED]@example.com")]
        [TestCase("https://a@b@example.com/", "https://[REDACTED]@example.com/")]
        [TestCase("https://@example.com/", "https://[REDACTED]@example.com/")]
        [TestCase("//u:p@example.com/x", "//[REDACTED]@example.com/x")]
        [TestCase("https://example.com/users/@me?a=1", "https://example.com/users/@me?a=[REDACTED]")]
        [TestCase("https://example.com/users/@me?", "https://example.com/users/@me?")]
        [TestCase("https://example.com/users/@me#secret", "https://example.com/users/@me")]
        [TestCase("https://example.com/users#u@h", "https://example.com/users")]
        [TestCase("https://u:p@example.com/#f", "https://[REDACTED]@example.com/")]
        public void SomethingToRedact_IsRewritten(string url, string expected)
        {
            Assert.AreEqual(expected, RedactionPolicy.Default.RedactUrl(url));
        }

        [TestCase("https://example.com/users/@me#frag", "https://example.com/users/@me#frag")]
        [TestCase("https://example.com/users#u@h?a=1", "https://example.com/users#u@h?a=1")]
        [TestCase("https://u:p@example.com/users#frag", "https://[REDACTED]@example.com/users#frag")]
        [TestCase("https://example.com/users/@me?a=1&token=2#frag", "https://example.com/users/@me?a=1&token=[REDACTED]#frag")]
        public void WithAPredicate_KeepsTheFragment(string url, string expected)
        {
            Assert.AreEqual(expected, UrlRedaction.RedactUrl(url, static name => name == "token"));
        }

        [Test]
        public void EmbeddedUrlWithNothingToRedact_ReturnsTheSameText()
        {
            const string text = "GET https://example.com/users/@me failed";

            Assert.AreSame(text, UrlRedaction.RedactUrlsInText(text));
        }

#if NETCOREAPP
        [TestCase("https://example.com/api/items")]
        [TestCase("https://example.com/users/@me")]
        public void NothingToRedact_AllocatesNothing(string url)
        {
            var uri = new Uri(url);

            var fromString = ThreadAllocations.PerRun(() => RedactionPolicy.Default.RedactUrl(url));
            var fromUri = ThreadAllocations.PerRun(() => RedactionPolicy.Default.RedactUrl(uri));

            TestContext.Out.WriteLine(
                "redact_url url=" + url + " string_bytes=" + fromString + " uri_bytes=" + fromUri);
            Assert.AreEqual(0, fromString);
            Assert.AreEqual(0, fromUri);
        }
#endif
    }
}
