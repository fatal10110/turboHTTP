using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Observability;
using TurboHTTP.Testing;
using TurboHTTP.Transport.Proxy;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #800: redirect, default headers, cache, redaction, record/replay and the proxy connector take their
    /// header names from one Core table. The names each of them acts on are spelled out here, not read from
    /// that table, so a name that drops out of (or slips into) any effective list fails a test.
    /// </summary>
    [TestFixture]
    public class SensitiveHeaderListPinTests
    {
        private static readonly string[] OriginBound =
        {
            "Authorization",
            "Proxy-Authorization",
            "Cookie"
        };

        private static readonly string[] Sensitive =
        {
            "Authorization",
            "Proxy-Authorization",
            "WWW-Authenticate",
            "Proxy-Authenticate",
            "Cookie",
            "Set-Cookie",
            "X-Api-Key",
            "Api-Key",
            "X-Auth-Token",
            "X-Amz-Security-Token",
            "X-Goog-Api-Key",
            "X-CSRF-Token",
            "X-XSRF-Token"
        };

        // Sensitive only by name pattern: redacted, but in no exact list.
        private static readonly string[] PatternOnly =
        {
            "X-Authorization",
            "X-Access-Token",
            "X-Session-Id",
            "X-Client-Secret",
            "X-Signature",
            "X-Password",
            "Ocp-Apim-Subscription-Key"
        };

        private static readonly string[] Harmless =
        {
            "Accept",
            "Accept-Language",
            "User-Agent",
            "Cookie2",
            "X-Trace-Id"
        };

        private static readonly string[] Candidates =
            Sensitive.Concat(PatternOnly).Concat(Harmless).ToArray();

        private static readonly Uri Origin = new Uri("https://origin.test/start");
        private static readonly Uri OtherOrigin = new Uri("https://other.test/final");

        [Test]
        public void Redirect_CrossOriginHop_RemovesExactlyTheOriginBoundNames()
        {
            foreach (var spelling in Spellings())
            {
                using var source = new UHttpRequest(HttpMethod.GET, Origin, HeadersOf(spelling));
                using var hop = RedirectInterceptor.BuildRedirectRequest(
                    source, OtherOrigin, HttpStatusCode.Found, crossOrigin: true);

                AssertNames(OriginBound, name => !hop.Headers.Contains(name));
            }
        }

        [Test]
        public void Redirect_SameOriginHop_RemovesNone()
        {
            using var source = new UHttpRequest(HttpMethod.GET, Origin, HeadersOf(Candidates));
            using var hop = RedirectInterceptor.BuildRedirectRequest(
                source, new Uri(Origin, "/next"), HttpStatusCode.Found, crossOrigin: false);

            AssertNames(Array.Empty<string>(), name => !hop.Headers.Contains(name));
        }

        [Test]
        public void DefaultHeaders_CrossOriginHop_WithholdsExactlyTheOriginBoundNames()
        {
            AssertAsync.Run(async () =>
            {
                foreach (var spelling in Spellings())
                {
                    var hops = new List<HttpHeaders>();
                    var transport = new MockTransport((request, context, ct) =>
                    {
                        hops.Add(request.Headers.Clone());
                        var redirect = request.Uri == Origin;
                        var headers = new HttpHeaders();
                        if (redirect)
                            headers.Set("Location", OtherOrigin.AbsoluteUri);

                        return Task.FromResult(new UHttpResponse(
                            redirect ? HttpStatusCode.Found : HttpStatusCode.OK,
                            headers, Array.Empty<byte>(), context.Elapsed, request));
                    });

                    var pipeline = new TestInterceptorPipeline(
                        new IHttpInterceptor[]
                        {
                            new RedirectInterceptor(),
                            new DefaultHeadersInterceptor(HeadersOf(spelling))
                        },
                        transport);

                    using var start = new UHttpRequest(HttpMethod.GET, Origin);
                    using var response = await pipeline.ExecuteAsync(start, new RequestContext(start));

                    Assert.AreEqual(2, hops.Count);
                    AssertNames(Array.Empty<string>(), name => !hops[0].Contains(name));
                    AssertNames(OriginBound, name => !hops[1].Contains(name));
                }
            });
        }

        [Test]
        public void Cache_SensitiveVaryNames_AreExactlyTheSensitiveNames()
        {
            AssertNames(Sensitive, CacheInterceptor.IsSensitiveVaryHeader);
            AssertNames(Sensitive, name => CacheInterceptor.IsSensitiveVaryHeader(name.ToLowerInvariant()));
            AssertNames(Sensitive, name => CacheInterceptor.IsSensitiveVaryHeader(name.ToUpperInvariant()));
            Assert.IsFalse(CacheInterceptor.IsSensitiveVaryHeader(null));
            Assert.IsFalse(CacheInterceptor.IsSensitiveVaryHeader(string.Empty));
        }

        [Test]
        public void Redaction_DefaultNames_AreExactlyTheSensitiveNames()
        {
            CollectionAssert.AreEquivalent(Sensitive, RedactionPolicy.DefaultSensitiveHeaderNames);
            AssertNames(Sensitive.Concat(PatternOnly), RedactionPolicy.Default.IsSensitiveHeader);
        }

        [Test]
        public void RecordReplay_DefaultNames_AreExactlyTheSensitiveNames()
        {
            var policy = RecordReplayRedactionPolicy.CreateDefault();

            CollectionAssert.AreEquivalent(Sensitive, policy.HeaderNames);
            AssertNames(Sensitive.Concat(PatternOnly), policy.ShouldRedactHeader);
        }

        [Test]
        public void ConnectReply_RedactsExactlyTheSensitiveNames()
        {
            var copy = ProxyConnector.RedactConnectReplyHeaders(HeadersOf(Candidates));

            AssertNames(Sensitive.Concat(PatternOnly), name => copy.Get(name) != "v");
        }

        private static IEnumerable<string[]> Spellings()
        {
            yield return Candidates;
            yield return Candidates.Select(name => name.ToLowerInvariant()).ToArray();
            yield return Candidates.Select(name => name.ToUpperInvariant()).ToArray();
        }

        private static HttpHeaders HeadersOf(IEnumerable<string> names)
        {
            var headers = new HttpHeaders();
            foreach (var name in names)
                headers.Set(name, "v");
            return headers;
        }

        private static void AssertNames(IEnumerable<string> expected, Func<string, bool> isAffected)
        {
            CollectionAssert.AreEquivalent(expected.ToArray(), Candidates.Where(isAffected).ToArray());
        }
    }
}
