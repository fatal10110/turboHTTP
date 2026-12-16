using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #571: request text and the relative-URL error never carry userinfo or query secrets
    /// (RFC 9110 Section 4.2.4; CLAUDE.md section 3).
    /// </summary>
    [TestFixture]
    public class RequestUrlRedactionTests
    {
        [TestCase("https://user:secret@example.com:8443/p/q?token=abc#frag", "GET https://example.com:8443/p/q")]
        [TestCase("https://user:secret@example.com/p?token=abc", "GET https://example.com/p")]
        [TestCase("http://example.com/?token=abc", "GET http://example.com/")]
        [TestCase("http://[::1]:8080/p?token=abc", "GET http://[::1]:8080/p")]
        public void ToString_PrintsSchemeHostPortAndPathOnly(string url, string expected)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri(url));

            var text = request.ToString();

            Assert.AreEqual(expected, text);
            StringAssert.DoesNotContain("secret", text);
            StringAssert.DoesNotContain("token=abc", text);
        }

        [Test]
        public void ToString_RelativeUri_DropsQueryAndFragment()
        {
            var request = new UHttpRequest(HttpMethod.POST, new Uri("/items?api_key=abc#frag", UriKind.Relative));

            Assert.AreEqual("POST /items", request.ToString());
        }

        [TestCase("//user:secret@host/p?x=1", "GET //host/p")]
        [TestCase("//user:secret@host", "GET //host")]
        [TestCase("//user:secret@host#frag", "GET //host")]
        [TestCase("//host/p?token=secret", "GET //host/p")]
        public void ToString_NetworkPathReference_DropsUserinfoAndQuery(string url, string expected)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri(url, UriKind.Relative));

            var text = request.ToString();

            Assert.AreEqual(expected, text);
            StringAssert.DoesNotContain("secret", text);
            StringAssert.DoesNotContain("user", text);
        }

        [Test]
        public void ToString_ClientRequest_DropsUserinfoAndQuery()
        {
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true
            });
            using var request = client.Get("https://user:secret@example.com/p?token=abc");

            var text = request.ToString();

            StringAssert.DoesNotContain("user:secret", text);
            StringAssert.DoesNotContain("token=abc", text);
            StringAssert.Contains("example.com/p", text);
        }

        [TestCase("items?token=abc")]
        [TestCase("/v1/items?api_key=user:secret")]
        public void RelativeUrlWithoutBaseUrl_ExceptionMessageDoesNotEchoTheUrl(string url)
        {
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true
            });

            var ex = Assert.Throws<InvalidOperationException>(() => client.Get(url));

            StringAssert.DoesNotContain("token=abc", ex.Message);
            StringAssert.DoesNotContain("user:secret", ex.Message);
            StringAssert.DoesNotContain("items", ex.Message);
            StringAssert.Contains("BaseUrl", ex.Message);
        }
    }
}
