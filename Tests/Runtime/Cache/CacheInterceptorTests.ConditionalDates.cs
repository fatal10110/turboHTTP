using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    // #1590: If-Modified-Since is generated as an IMF-fixdate (RFC 9110 section 5.6.7) from the stored Last-Modified,
    // and omitted when the stored value is not an HTTP-date (an origin ignores it, section 13.1.3).
    public partial class CacheInterceptorTests
    {
        [TestCase("Tue, 01 Dec 2026 00:00:00 GMT", "Tue, 01 Dec 2026 00:00:00 GMT")]
        [TestCase("Tuesday, 01-Dec-26 00:00:00 GMT", "Tue, 01 Dec 2026 00:00:00 GMT")]
        [TestCase("Tue Dec  1 00:00:00 2026", "Tue, 01 Dec 2026 00:00:00 GMT")]
        public void CacheInterceptor_Revalidation_SendsIfModifiedSinceAsImfFixdate(string lastModified, string expected)
        {
            var sent = RevalidateWithLastModified(lastModified);

            Assert.AreEqual(expected, sent);
        }

        [TestCase("not a date")]
        [TestCase("2026-12-01T00:00:00Z")]
        public void CacheInterceptor_Revalidation_OmitsIfModifiedSinceForInvalidLastModified(string lastModified)
        {
            // The ETag makes the entry revalidatable: this Last-Modified alone is not a validator (#1631).
            var sent = RevalidateWithLastModified(lastModified, eTag: "\"v1\"");

            Assert.IsNull(sent);
        }

        // Primes an entry (no-cache, so every reuse revalidates) with a Last-Modified and an optional ETag, and
        // returns the If-Modified-Since of the revalidation request.
        private static string RevalidateWithLastModified(string lastModified, string eTag = null)
        {
            return Task.Run(async () =>
            {
                using var storage = new MemoryCacheStorage(maxEntries: 10);
                using var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                var sentIfModifiedSince = new List<string>();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    lock (sentIfModifiedSince)
                    {
                        sentIfModifiedSince.Add(req.Headers.Get("If-Modified-Since"));
                    }

                    var headers = new HttpHeaders();
                    headers.Set("Cache-Control", "no-cache");
                    headers.Set("Last-Modified", lastModified);
                    if (eTag != null)
                        headers.Set("ETag", eTag);
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        headers,
                        Encoding.UTF8.GetBytes("payload"),
                        TimeSpan.Zero,
                        req));
                });
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                var uri = new Uri("https://example.test/conditional-date");

                var first = new UHttpRequest(HttpMethod.GET, uri);
                using (await pipeline.ExecuteAsync(first, new RequestContext(first)))
                {
                }

                await WaitUntilAsync(
                    async () => await storage.GetCountAsync() == 1 && middleware.PendingMutationCount == 0,
                    TimeSpan.FromSeconds(10),
                    "The primed response was not stored.");

                var second = new UHttpRequest(HttpMethod.GET, uri);
                var secondContext = new RequestContext(second);
                using (await pipeline.ExecuteAsync(second, secondContext))
                {
                }

                Assert.AreEqual(2, transport.RequestCount);
                Assert.IsTrue(
                    secondContext.Timeline.Any(evt => evt.Name == "CacheRevalidate"),
                    "The stored entry was not revalidated.");
                lock (sentIfModifiedSince)
                {
                    Assert.IsNull(sentIfModifiedSince[0], "The priming request carried a validator.");
                    return sentIfModifiedSince[1];
                }
            }).GetAwaiter().GetResult();
        }
    }
}
