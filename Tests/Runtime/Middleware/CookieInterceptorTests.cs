using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    [TestFixture]
    public class CookieInterceptorTests
    {
        [Test]
        public void CookieInterceptor_AttachesMatchingCookies()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    callCount++;

                    if (callCount == 1)
                    {
                        var headers = new HttpHeaders();
                        headers.Add("Set-Cookie", "session=abc; Path=/; HttpOnly");
                        return Task.FromResult(new UHttpResponse(
                            HttpStatusCode.OK,
                            headers,
                            Array.Empty<byte>(),
                            ctx.Elapsed,
                            req));
                    }

                    StringAssert.Contains("session=abc", req.Headers.Get("Cookie"));
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new CookieInterceptor(new CookieJar());
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var first = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/login"));
                var second = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/profile"));

                await pipeline.ExecuteAsync(first, new RequestContext(first));
                await pipeline.ExecuteAsync(second, new RequestContext(second));

                Assert.AreEqual(2, callCount);
            });
        }

        [Test]
        public void CookieInterceptor_ExcludesDomainAndPathMismatches()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        var headers = new HttpHeaders();
                        headers.Add("Set-Cookie", "api=1; Domain=example.test; Path=/api");
                        return Task.FromResult(new UHttpResponse(
                            HttpStatusCode.OK,
                            headers,
                            Array.Empty<byte>(),
                            ctx.Elapsed,
                            req));
                    }

                    Assert.IsNull(req.Headers.Get("Cookie"));
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new CookieInterceptor(new CookieJar());
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var first = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/api/login"));
                var second = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/other"));

                await pipeline.ExecuteAsync(first, new RequestContext(first));
                await pipeline.ExecuteAsync(second, new RequestContext(second));
            });
        }

        [Test]
        public void CookieInterceptor_DoesNotSendExpiredCookies()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        var headers = new HttpHeaders();
                        headers.Add("Set-Cookie", "session=gone; Path=/; Max-Age=0");
                        return Task.FromResult(new UHttpResponse(
                            HttpStatusCode.OK,
                            headers,
                            Array.Empty<byte>(),
                            ctx.Elapsed,
                            req));
                    }

                    Assert.IsNull(req.Headers.Get("Cookie"));
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new CookieInterceptor(new CookieJar());
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var first = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/login"));
                var second = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/profile"));

                await pipeline.ExecuteAsync(first, new RequestContext(first));
                await pipeline.ExecuteAsync(second, new RequestContext(second));
            });
        }

        [Test]
        public void CookieJar_MaxAgeTakesPrecedenceOverExpires()
        {
            var now = DateTime.UtcNow;
            var clock = new CookieTestClock(now);
            var jar = clock.NewJar();

            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.test/login"),
                new[] { "a=b; Max-Age=3600; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Path=/" });

            clock.UtcNow = now.AddMinutes(30);
            var beforeExpiry = jar.GetCookieHeader(
                new Uri("https://example.test/profile"),
                HttpMethod.GET,
                isCrossSiteRequest: false);
            Assert.AreEqual("a=b", beforeExpiry);

            clock.UtcNow = now.AddHours(2);
            var afterExpiry = jar.GetCookieHeader(
                new Uri("https://example.test/profile"),
                HttpMethod.GET,
                isCrossSiteRequest: false);
            Assert.IsNull(afterExpiry);
        }

        [Test]
        public void CookieInterceptor_HonorsSecureAttribute()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        var headers = new HttpHeaders();
                        headers.Add("Set-Cookie", "sid=secure; Path=/; Secure");
                        return Task.FromResult(new UHttpResponse(
                            HttpStatusCode.OK,
                            headers,
                            Array.Empty<byte>(),
                            ctx.Elapsed,
                            req));
                    }

                    Assert.IsNull(req.Headers.Get("Cookie"));
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new CookieInterceptor(new CookieJar());
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var first = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/login"));
                var second = new UHttpRequest(HttpMethod.GET, new Uri("http://example.test/profile"));

                await pipeline.ExecuteAsync(first, new RequestContext(first));
                await pipeline.ExecuteAsync(second, new RequestContext(second));
            });
        }

        [Test]
        public void CookieJar_RejectsSecureCookiesFromHttpOrigins()
        {
            var now = DateTime.UtcNow;
            var clock = new CookieTestClock(now);
            var jar = clock.NewJar();

            jar.StoreFromSetCookieHeaders(
                new Uri("http://example.test/login"),
                new[] { "sid=secure; Path=/; Secure" });

            clock.UtcNow = now.AddSeconds(1);
            var secureHeader = jar.GetCookieHeader(
                new Uri("https://example.test/profile"),
                HttpMethod.GET,
                isCrossSiteRequest: false);

            Assert.IsNull(secureHeader);
            Assert.AreEqual(0, jar.Count);
        }

        [Test]
        public void CookieJar_EnforcesDomainAndTotalLimits()
        {
            var baseTime = DateTime.UtcNow;
            var clock = new CookieTestClock(baseTime);
            var jar = clock.NewJar(maxCookiesPerDomain: 2, maxTotalCookies: 3);

            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.test/"),
                new[]
                {
                    "c1=1; Path=/",
                    "c2=2; Path=/",
                    "c3=3; Path=/"
                });

            Assert.LessOrEqual(jar.GetDomainCount("example.test"), 2);
            clock.UtcNow = baseTime.AddSeconds(1);
            var exampleCookies = jar.GetCookieHeader(
                new Uri("https://example.test/"),
                HttpMethod.GET,
                isCrossSiteRequest: false);
            Assert.IsFalse(exampleCookies != null && exampleCookies.Contains("c1=1"));

            clock.UtcNow = baseTime.AddSeconds(2);
            jar.StoreFromSetCookieHeaders(
                new Uri("https://other.test/"),
                new[]
                {
                    "o1=1; Path=/",
                    "o2=2; Path=/"
                });

            Assert.LessOrEqual(jar.Count, 3);
        }

        [Test]
        public void CookieJar_ReadPath_SweepsExpiredCookies()
        {
            var now = DateTime.UtcNow;
            var clock = new CookieTestClock(now);
            var jar = clock.NewJar();

            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.test/login"),
                new[] { "sid=1; Path=/; Max-Age=1" });

            Assert.AreEqual(1, jar.Count);

            clock.UtcNow = now.AddSeconds(2);
            var header = jar.GetCookieHeader(
                new Uri("https://example.test/profile"),
                HttpMethod.GET,
                isCrossSiteRequest: false);

            Assert.IsNull(header);
            Assert.AreEqual(0, jar.Count);
        }

        [Test]
        public void CookieJar_UpdatesLastAccessedUtc_ForLruEviction()
        {
            var now = DateTime.UtcNow;
            var clock = new CookieTestClock(now);
            var jar = clock.NewJar(maxCookiesPerDomain: 2, maxTotalCookies: 2);

            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.test/a/login"),
                new[]
                {
                    "a=1; Path=/a",
                    "b=2; Path=/b"
                });

            clock.UtcNow = now.AddSeconds(1);
            var touched = jar.GetCookieHeader(
                new Uri("https://example.test/a/resource"),
                HttpMethod.GET,
                isCrossSiteRequest: false);
            StringAssert.Contains("a=1", touched);

            clock.UtcNow = now.AddSeconds(2);
            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.test/c/login"),
                new[] { "c=3; Path=/c" });

            clock.UtcNow = now.AddSeconds(3);
            var aHeader = jar.GetCookieHeader(
                new Uri("https://example.test/a/next"),
                HttpMethod.GET,
                isCrossSiteRequest: false);
            StringAssert.Contains("a=1", aHeader);

            var bHeader = jar.GetCookieHeader(
                new Uri("https://example.test/b/next"),
                HttpMethod.GET,
                isCrossSiteRequest: false);
            Assert.IsNull(bHeader);

            var cHeader = jar.GetCookieHeader(
                new Uri("https://example.test/c/next"),
                HttpMethod.GET,
                isCrossSiteRequest: false);
            StringAssert.Contains("c=3", cHeader);
        }

        [Test]
        public void CookieInterceptor_RespectsSameSiteForCrossSiteRequests()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        var headers = new HttpHeaders();
                        headers.Add("Set-Cookie", "sid=1; Path=/; SameSite=Strict");
                        return Task.FromResult(new UHttpResponse(
                            HttpStatusCode.OK,
                            headers,
                            Array.Empty<byte>(),
                            ctx.Elapsed,
                            req));
                    }

                    Assert.IsNull(req.Headers.Get("Cookie"));
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new CookieInterceptor(new CookieJar());
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var first = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/login"));
                await pipeline.ExecuteAsync(first, new RequestContext(first));

                var metadata = new Dictionary<string, object>
                {
                    [RequestMetadataKeys.IsCrossSiteRequest] = true
                };
                var second = new UHttpRequest(
                    HttpMethod.GET,
                    new Uri("https://example.test/resource"),
                    metadata: metadata);
                await pipeline.ExecuteAsync(second, new RequestContext(second));
            });
        }

        [Test]
        public void CookieJar_DefaultPath_ExcludesTrailingSlash()
        {
            var now = DateTime.UtcNow;
            var clock = new CookieTestClock(now);
            var jar = clock.NewJar();

            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.test/app/login"),
                new[] { "sid=1" });

            clock.UtcNow = now.AddSeconds(1);
            var atParent = jar.GetCookieHeader(
                new Uri("https://example.test/app"),
                HttpMethod.GET,
                isCrossSiteRequest: false);
            var atSibling = jar.GetCookieHeader(
                new Uri("https://example.test/app/other"),
                HttpMethod.GET,
                isCrossSiteRequest: false);

            StringAssert.Contains("sid=1", atParent);
            StringAssert.Contains("sid=1", atSibling);
        }

        [Test]
        public void CookieJar_RejectsSingleLabelDomainAttribute()
        {
            var now = DateTime.UtcNow;
            var clock = new CookieTestClock(now);
            var jar = clock.NewJar();

            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.com/login"),
                new[] { "sid=1; Domain=com; Path=/" });

            clock.UtcNow = now.AddSeconds(1);
            var header = jar.GetCookieHeader(
                new Uri("https://example.com/profile"),
                HttpMethod.GET,
                isCrossSiteRequest: false);

            Assert.IsNull(header);
        }

        [Test]
        public void CookieJar_RejectsKnownMultiLabelPublicSuffixDomainAttribute()
        {
            var now = DateTime.UtcNow;
            var clock = new CookieTestClock(now);
            var jar = clock.NewJar();

            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.co.uk/login"),
                new[] { "sid=1; Domain=co.uk; Path=/" });

            clock.UtcNow = now.AddSeconds(1);
            var header = jar.GetCookieHeader(
                new Uri("https://example.co.uk/profile"),
                HttpMethod.GET,
                isCrossSiteRequest: false);

            Assert.IsNull(header);
        }

        [Test]
        public void CookieJar_PreservesSurroundingQuotesInCookieValues()
        {
            var now = DateTime.UtcNow;
            var clock = new CookieTestClock(now);
            var jar = clock.NewJar();

            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.test/"),
                new[] { "token=\"abc\"; Path=/" });

            clock.UtcNow = now.AddSeconds(1);
            var header = jar.GetCookieHeader(
                new Uri("https://example.test/resource"),
                HttpMethod.GET,
                isCrossSiteRequest: false);

            Assert.AreEqual("token=\"abc\"", header);
        }

        [Test]
        public void CookieJar_FiltersSameSiteByMethodAndCrossSiteMode()
        {
            var now = DateTime.UtcNow;
            var clock = new CookieTestClock(now);
            var jar = clock.NewJar();

            jar.StoreFromSetCookieHeaders(
                new Uri("https://example.test/login"),
                new[]
                {
                    "strict_cookie=1; Path=/; SameSite=Strict",
                    "lax_cookie=1; Path=/; SameSite=Lax",
                    "none_cookie=1; Path=/; SameSite=None"
                });

            clock.UtcNow = now.AddSeconds(1);
            var crossSiteGet = jar.GetCookieHeader(
                new Uri("https://example.test/data"),
                HttpMethod.GET,
                isCrossSiteRequest: true);
            Assert.IsFalse(crossSiteGet.Contains("strict_cookie=1"));
            StringAssert.Contains("lax_cookie=1", crossSiteGet);
            StringAssert.Contains("none_cookie=1", crossSiteGet);

            clock.UtcNow = now.AddSeconds(2);
            var crossSitePost = jar.GetCookieHeader(
                new Uri("https://example.test/data"),
                HttpMethod.POST,
                isCrossSiteRequest: true);
            Assert.IsFalse(crossSitePost.Contains("strict_cookie=1"));
            Assert.IsFalse(crossSitePost.Contains("lax_cookie=1"));
            StringAssert.Contains("none_cookie=1", crossSitePost);
        }

        [Test]
        public void CookieInterceptor_DoesNotDuplicateCookieNamesWhenMergingExistingHeader()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        var headers = new HttpHeaders();
                        headers.Add("Set-Cookie", "sid=jar; Path=/");
                        return Task.FromResult(new UHttpResponse(
                            HttpStatusCode.OK,
                            headers,
                            Array.Empty<byte>(),
                            ctx.Elapsed,
                            req));
                    }

                    var cookieHeader = req.Headers.Get("Cookie");
                    Assert.IsNotNull(cookieHeader);
                    StringAssert.Contains("sid=manual", cookieHeader);
                    StringAssert.DoesNotContain("sid=jar", cookieHeader);
                    StringAssert.Contains("theme=dark", cookieHeader);

                    var tokens = cookieHeader.Split(';');
                    int sidCount = 0;
                    for (int i = 0; i < tokens.Length; i++)
                    {
                        if (tokens[i].TrimStart().StartsWith("sid=", StringComparison.Ordinal))
                            sidCount++;
                    }

                    Assert.AreEqual(1, sidCount);

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new CookieInterceptor(new CookieJar());
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var first = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/login"));
                await pipeline.ExecuteAsync(first, new RequestContext(first));

                var secondHeaders = new HttpHeaders();
                secondHeaders.Set("Cookie", "sid=manual; theme=dark");
                var second = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/profile"), secondHeaders);
                await pipeline.ExecuteAsync(second, new RequestContext(second));
            });
        }

        [Test]
        public void CookieInterceptor_ImplementsIDisposable()
        {
            Assert.IsTrue(new CookieInterceptor() is IDisposable);
        }
    }
}
