using System;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// The Vary variant index is persisted through ICacheStorage as a per-base-key variant record (#470, RFC 9111
    /// sections 4.1 and 4.4): an interceptor restarted over the same store finds the stored variants on lookup and
    /// removes all of them on invalidation.
    /// </summary>
    [TestFixture]
    public class CacheVaryPersistenceTests
    {
        private static readonly Uri ResourceUri = new Uri("https://example.test/vary-persist");
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

        [Test]
        public void Restart_StoredAcceptEncodingVariants_AreHits()
        {
            Task.Run(async () =>
            {
                var storage = new MemoryCacheStorage(maxEntries: 100);
                var transport = CreateTransport();

                var first = new CacheInterceptor(new CachePolicy { Storage = storage });
                var firstPipeline = new TestInterceptorPipeline(new[] { first }, transport);
                // No Accept-Encoding gives the "accept-encoding=~;" key a DecompressionInterceptor inside the cache produces.
                Assert.AreEqual("v1:", await SendGetAsync(firstPipeline, acceptEncoding: null));
                Assert.AreEqual("v2:gzip", await SendGetAsync(firstPipeline, "gzip"));
                await DrainAndDisposeAsync(first);

                var second = new CacheInterceptor(new CachePolicy { Storage = storage });
                var secondPipeline = new TestInterceptorPipeline(new[] { second }, transport);

                var identity = await SendAsync(secondPipeline, HttpMethod.GET, acceptEncoding: null);
                Assert.AreEqual("HIT", identity.Headers.Get("X-Cache"));
                Assert.AreEqual("v1:", identity.GetBodyAsString());

                var gzip = await SendAsync(secondPipeline, HttpMethod.GET, "gzip");
                Assert.AreEqual("HIT", gzip.Headers.Get("X-Cache"));
                Assert.AreEqual("v2:gzip", gzip.GetBodyAsString());

                Assert.AreEqual(2, transport.RequestCount, "Both variants were served from the store after the restart.");
                await DrainAndDisposeAsync(second);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Restart_UnsafeMethod_InvalidatesEveryVariant_AndNoPrePostVariantIsServed()
        {
            Task.Run(async () =>
            {
                var storage = new MemoryCacheStorage(maxEntries: 100);
                var transport = CreateTransport();

                var first = new CacheInterceptor(new CachePolicy { Storage = storage });
                var firstPipeline = new TestInterceptorPipeline(new[] { first }, transport);
                Assert.AreEqual("v1:gzip", await SendGetAsync(firstPipeline, "gzip"));
                Assert.AreEqual("v2:br", await SendGetAsync(firstPipeline, "br"));
                await DrainAndDisposeAsync(first);

                var second = new CacheInterceptor(new CachePolicy { Storage = storage });
                var secondPipeline = new TestInterceptorPipeline(new[] { second }, transport);

                var post = await SendAsync(secondPipeline, HttpMethod.POST, acceptEncoding: null);
                Assert.AreEqual(HttpStatusCode.Created, post.StatusCode);

                // The first GET re-registers the Vary signature; the second must still not find the pre-POST "br" entry.
                var gzip = await SendAsync(secondPipeline, HttpMethod.GET, "gzip");
                Assert.AreNotEqual("HIT", gzip.Headers.Get("X-Cache"));
                Assert.AreEqual("v4:gzip", gzip.GetBodyAsString());
                await DrainAsync(second);

                var br = await SendAsync(secondPipeline, HttpMethod.GET, "br");
                Assert.AreNotEqual("HIT", br.Headers.Get("X-Cache"), "A pre-POST variant was served after invalidation.");
                Assert.AreEqual("v5:br", br.GetBodyAsString());
                Assert.AreEqual(5, transport.RequestCount);
                await DrainAndDisposeAsync(second);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Restart_NewVariantStore_KeepsPreRestartVariantsRecorded()
        {
            Task.Run(async () =>
            {
                var storage = new MemoryCacheStorage(maxEntries: 100);
                var transport = CreateTransport();

                var first = new CacheInterceptor(new CachePolicy { Storage = storage });
                Assert.AreEqual("v1:gzip", await SendGetAsync(new TestInterceptorPipeline(new[] { first }, transport), "gzip"));
                await DrainAndDisposeAsync(first);

                // A variant stored after a restart must not drop the pre-restart one from the record.
                var second = new CacheInterceptor(new CachePolicy { Storage = storage });
                Assert.AreEqual("v2:br", await SendGetAsync(new TestInterceptorPipeline(new[] { second }, transport), "br"));
                await DrainAndDisposeAsync(second);

                var third = new CacheInterceptor(new CachePolicy { Storage = storage });
                var thirdPipeline = new TestInterceptorPipeline(new[] { third }, transport);
                var gzip = await SendAsync(thirdPipeline, HttpMethod.GET, "gzip");
                Assert.AreEqual("HIT", gzip.Headers.Get("X-Cache"));
                Assert.AreEqual("v1:gzip", gzip.GetBodyAsString());

                var post = await SendAsync(thirdPipeline, HttpMethod.POST, acceptEncoding: null);
                Assert.AreEqual(HttpStatusCode.Created, post.StatusCode);
                await DrainAndDisposeAsync(third);

                var fourth = new CacheInterceptor(new CachePolicy { Storage = storage });
                var fourthPipeline = new TestInterceptorPipeline(new[] { fourth }, transport);
                // The br store re-registers the Vary signature, so a surviving pre-POST gzip entry would be found next.
                Assert.AreEqual("v4:br", await SendGetAsync(fourthPipeline, "br"));
                await DrainAsync(fourth);
                var gzipAfterPost = await SendAsync(fourthPipeline, HttpMethod.GET, "gzip");
                Assert.AreNotEqual("HIT", gzipAfterPost.Headers.Get("X-Cache"), "The pre-restart variant escaped invalidation.");
                Assert.AreEqual("v5:gzip", gzipAfterPost.GetBodyAsString());
                await DrainAndDisposeAsync(fourth);
                Assert.AreEqual(5, transport.RequestCount);
            }).GetAwaiter().GetResult();
        }

        // GET answers "v<request number>:<Accept-Encoding>" with Vary: Accept-Encoding; POST answers 201.
        private static MockTransport CreateTransport()
        {
            int requests = 0;
            return new MockTransport((req, ctx, ct) =>
            {
                var number = Interlocked.Increment(ref requests);
                var headers = new HttpHeaders();
                if (req.Method == HttpMethod.POST)
                {
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.Created, headers, Encoding.UTF8.GetBytes("created"), TimeSpan.Zero, req));
                }

                headers.Set("Cache-Control", "max-age=600");
                headers.Set("Vary", "Accept-Encoding");
                var body = "v" + number.ToString(CultureInfo.InvariantCulture) + ":" + req.Headers.Get("Accept-Encoding");
                return Task.FromResult(new UHttpResponse(
                    HttpStatusCode.OK, headers, Encoding.UTF8.GetBytes(body), TimeSpan.Zero, req));
            });
        }

        private static async Task<string> SendGetAsync(TestInterceptorPipeline pipeline, string acceptEncoding)
        {
            var response = await SendAsync(pipeline, HttpMethod.GET, acceptEncoding);
            Assert.AreNotEqual("HIT", response.Headers.Get("X-Cache"));
            return response.GetBodyAsString();
        }

        private static Task<UHttpResponse> SendAsync(
            TestInterceptorPipeline pipeline,
            HttpMethod method,
            string acceptEncoding)
        {
            var request = new UHttpRequest(method, ResourceUri);
            if (acceptEncoding != null)
                request.Headers.Set("Accept-Encoding", acceptEncoding);
            return pipeline.ExecuteAsync(request, new RequestContext(request));
        }

        // Stores run as background mutations; the next interceptor must see them in storage.
        private static async Task DrainAsync(CacheInterceptor interceptor)
        {
            var deadline = DateTime.UtcNow + DrainTimeout;
            while (interceptor.PendingMutationCount != 0)
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail("Background cache mutations did not drain.");
                await Task.Yield();
            }
        }

        // The storage is caller-owned, so disposing the interceptor keeps it (the restart).
        private static async Task DrainAndDisposeAsync(CacheInterceptor interceptor)
        {
            await DrainAsync(interceptor);
            interceptor.Dispose();
        }
    }
}
