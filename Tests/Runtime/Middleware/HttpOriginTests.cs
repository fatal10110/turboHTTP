using System;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// The one same-origin comparison used by redirect, auth and cache (#800): scheme, host and port, with scheme
    /// and host case-insensitive and the default port filled in.
    /// </summary>
    public class HttpOriginTests
    {
        [TestCase("https://example.test/a", "https://example.test/b?q=1")]
        [TestCase("https://example.test/", "HTTPS://EXAMPLE.TEST/")]
        [TestCase("https://example.test/", "https://example.test:443/")]
        [TestCase("http://example.test/", "http://example.test:80/")]
        [TestCase("https://user:pw@example.test/", "https://example.test/")]
        [TestCase("https://[::1]:8443/", "https://[::1]:8443/x")]
        public void IsSameOrigin_SameSchemeHostPort_IsTrue(string a, string b)
        {
            Assert.IsTrue(HttpOrigin.IsSameOrigin(new Uri(a), new Uri(b)));
            Assert.IsTrue(HttpOrigin.IsSameOrigin(new Uri(b), new Uri(a)));
            Assert.IsFalse(RedirectInterceptor.IsCrossOrigin(new Uri(a), new Uri(b)));
        }

        [TestCase("https://example.test/", "http://example.test/")]
        [TestCase("https://example.test/", "https://example.test:8443/")]
        [TestCase("https://example.test/", "https://api.example.test/")]
        [TestCase("http://example.test:443/", "https://example.test/")]
        public void IsSameOrigin_DifferentSchemeHostOrPort_IsFalse(string a, string b)
        {
            Assert.IsFalse(HttpOrigin.IsSameOrigin(new Uri(a), new Uri(b)));
            Assert.IsTrue(RedirectInterceptor.IsCrossOrigin(new Uri(a), new Uri(b)));
        }

        [Test]
        public void IsSameOrigin_NullOrRelative_IsNeverSameOrigin()
        {
            var absolute = new Uri("https://example.test/");
            var relative = new Uri("/path", UriKind.Relative);

            Assert.IsFalse(HttpOrigin.IsSameOrigin(null, absolute));
            Assert.IsFalse(HttpOrigin.IsSameOrigin(absolute, null));
            Assert.IsFalse(HttpOrigin.IsSameOrigin(relative, absolute));
            Assert.IsFalse(HttpOrigin.IsSameOrigin(relative, relative));
            Assert.IsTrue(
                RedirectInterceptor.IsCrossOrigin(absolute, relative),
                "A target without an origin is cross-origin, so the hop drops origin-bound headers.");
        }
    }
}
