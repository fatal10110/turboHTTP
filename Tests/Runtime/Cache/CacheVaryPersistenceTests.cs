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
            AssertAsync.Run(async () =>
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
            });
        }

        [Test]
        public void Restart_UnsafeMethod_InvalidatesEveryVariant_AndNoPrePostVariantIsServed()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage(maxEntries: 100);
                var transport = CreateTransport();

                var first = new CacheInterceptor(new CachePolicy { Storage = storage });
                var firstPipeline = new TestInterceptorPipeline(new[] { first }, transport);
                Assert.AreEqual("v1:gzip", await SendGetAsync(firstPipeline, "gzip"));
                Assert.AreEqual("v2:br", await SendGetAsync(firstPipeline, "br"));
                await DrainAndDisposeAsync(first);

                var second = new CacheInterceptor(new CachePolicy { Storage = storage });
                var nextTick = SetClock(second, out _);
                var secondPipeline = new TestInterceptorPipeline(new[] { second }, transport);

                var post = await SendAsync(secondPipeline, HttpMethod.POST, acceptEncoding: null);
                Assert.AreEqual(HttpStatusCode.Created, post.StatusCode);
                nextTick();

                // The first GET re-registers the Vary signature; the second must still not find the pre-POST "br" entry.
                var gzip = await SendAsync(secondPipeline, HttpMethod.GET, "gzip");
                Assert.AreNotEqual("HIT", gzip.Headers.Get("X-Cache"));
                Assert.AreEqual("v4:gzip", gzip.GetBodyAsString());
                await DrainAsync(second);
                Assert.AreEqual("HIT", (await SendAsync(secondPipeline, HttpMethod.GET, "gzip")).Headers.Get("X-Cache"), "Not stored.");

                var br = await SendAsync(secondPipeline, HttpMethod.GET, "br");
                Assert.AreNotEqual("HIT", br.Headers.Get("X-Cache"), "A pre-POST variant was served after invalidation.");
                Assert.AreEqual("v5:br", br.GetBodyAsString());
                Assert.AreEqual(5, transport.RequestCount);
                await DrainAndDisposeAsync(second);
            });
        }

        [Test]
        public void Restart_NewVariantStore_KeepsPreRestartVariantsRecorded()
        {
            AssertAsync.Run(async () =>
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
                var nextTick = SetClock(third, out var clock);
                var thirdPipeline = new TestInterceptorPipeline(new[] { third }, transport);
                var gzip = await SendAsync(thirdPipeline, HttpMethod.GET, "gzip");
                Assert.AreEqual("HIT", gzip.Headers.Get("X-Cache"));
                Assert.AreEqual("v1:gzip", gzip.GetBodyAsString());

                var post = await SendAsync(thirdPipeline, HttpMethod.POST, acceptEncoding: null);
                Assert.AreEqual(HttpStatusCode.Created, post.StatusCode);
                nextTick();
                await DrainAndDisposeAsync(third);

                var fourth = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock };
                var fourthPipeline = new TestInterceptorPipeline(new[] { fourth }, transport);
                // The br store re-registers the Vary signature, so a surviving pre-POST gzip entry would be found next.
                Assert.AreEqual("v4:br", await SendGetAsync(fourthPipeline, "br"));
                await DrainAsync(fourth);
                Assert.AreEqual("HIT", (await SendAsync(fourthPipeline, HttpMethod.GET, "br")).Headers.Get("X-Cache"), "Not stored.");
                var gzipAfterPost = await SendAsync(fourthPipeline, HttpMethod.GET, "gzip");
                Assert.AreNotEqual("HIT", gzipAfterPost.Headers.Get("X-Cache"), "The pre-restart variant escaped invalidation.");
                Assert.AreEqual("v5:gzip", gzipAfterPost.GetBodyAsString());
                await DrainAndDisposeAsync(fourth);
                Assert.AreEqual(5, transport.RequestCount);
            });
        }

        [Test]
        public void Restart_RecordReadFault_OnStore_DoesNotOverwriteRecord()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new RecordFaultStorage();
                var transport = CreateTransport();

                var first = new CacheInterceptor(new CachePolicy { Storage = storage });
                Assert.AreEqual("v1:gzip", await SendGetAsync(new TestInterceptorPipeline(new[] { first }, transport), "gzip"));
                await DrainAndDisposeAsync(first);

                // The record cannot be read while br is stored: the store must keep the record as it is rather than
                // rewrite it with br alone, which would drop gzip from it.
                storage.FailRecordReads = true;
                var second = new CacheInterceptor(new CachePolicy { Storage = storage });
                Assert.AreEqual("v2:br", await SendGetAsync(new TestInterceptorPipeline(new[] { second }, transport), "br"));
                await DrainAndDisposeAsync(second);
                storage.FailRecordReads = false;
                Assert.Greater(storage.RecordReadFaults, 0, "No record read fault was injected.");

                var third = new CacheInterceptor(new CachePolicy { Storage = storage });
                var nextTick = SetClock(third, out _);
                var thirdPipeline = new TestInterceptorPipeline(new[] { third }, transport);
                var post = await SendAsync(thirdPipeline, HttpMethod.POST, acceptEncoding: null);
                Assert.AreEqual(HttpStatusCode.Created, post.StatusCode);
                nextTick();

                // The br store re-registers the Vary signature, so a surviving pre-POST gzip entry would be found next.
                Assert.AreEqual("v4:br", await SendGetAsync(thirdPipeline, "br"));
                await DrainAsync(third);
                Assert.AreEqual("HIT", (await SendAsync(thirdPipeline, HttpMethod.GET, "br")).Headers.Get("X-Cache"), "Not stored.");
                var gzip = await SendAsync(thirdPipeline, HttpMethod.GET, "gzip");
                Assert.AreNotEqual("HIT", gzip.Headers.Get("X-Cache"), "The record lost gzip, so it escaped invalidation.");
                Assert.AreEqual("v5:gzip", gzip.GetBodyAsString());
                await DrainAndDisposeAsync(third);
                Assert.AreEqual(5, transport.RequestCount);
            });
        }

        [Test]
        public void RecordReadFault_OnInvalidation_StillRemovesIndexedVariants()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new RecordFaultStorage();
                var transport = CreateTransport();

                var interceptor = new CacheInterceptor(new CachePolicy { Storage = storage });
                var pipeline = new TestInterceptorPipeline(new[] { interceptor }, transport);
                Assert.AreEqual("v1:gzip", await SendGetAsync(pipeline, "gzip"));
                Assert.AreEqual("v2:br", await SendGetAsync(pipeline, "br"));
                await DrainAsync(interceptor);

                storage.FailRecordReads = true;
                var post = await SendAsync(pipeline, HttpMethod.POST, acceptEncoding: null);
                Assert.AreEqual(HttpStatusCode.Created, post.StatusCode);
                await DrainAsync(interceptor);
                storage.FailRecordReads = false;
                Assert.Greater(storage.RecordReadFaults, 0, "No record read fault was injected.");

                // The faulted read is removed too: nothing of the base key is left in storage.
                Assert.AreEqual(0, await storage.GetCountAsync());

                var gzip = await SendAsync(pipeline, HttpMethod.GET, "gzip");
                Assert.AreNotEqual("HIT", gzip.Headers.Get("X-Cache"));
                Assert.AreEqual("v4:gzip", gzip.GetBodyAsString());
                await DrainAsync(interceptor);
                var br = await SendAsync(pipeline, HttpMethod.GET, "br");
                Assert.AreNotEqual("HIT", br.Headers.Get("X-Cache"));
                Assert.AreEqual("v5:br", br.GetBodyAsString());
                await DrainAndDisposeAsync(interceptor);
            });
        }

        [Test]
        public void Restart_RecordOverVariantLimit_IsTrimmedOnLoad()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage(maxEntries: 100);
                var transport = CreateTransport();

                var first = new CacheInterceptor(new CachePolicy { Storage = storage });
                var firstPipeline = new TestInterceptorPipeline(new[] { first }, transport);
                Assert.AreEqual("v1:gzip", await SendGetAsync(firstPipeline, "gzip"));
                Assert.AreEqual("v2:br", await SendGetAsync(firstPipeline, "br"));
                Assert.AreEqual("v3:deflate", await SendGetAsync(firstPipeline, "deflate"));
                await DrainAndDisposeAsync(first);
                Assert.AreEqual(4, await storage.GetCountAsync(), "3 variants and the record.");

                // The record lists 3 variants and this process allows 2 (#469): loading it evicts gzip, and the store
                // of a new variant then evicts br.
                var second = new CacheInterceptor(new CachePolicy { Storage = storage }) { MaxVariantsPerBaseKey = 2 };
                Assert.AreEqual("v4:zstd", await SendGetAsync(new TestInterceptorPipeline(new[] { second }, transport), "zstd"));
                await DrainAndDisposeAsync(second);
                Assert.AreEqual(3, await storage.GetCountAsync(), "2 variants and the record.");

                var third = new CacheInterceptor(new CachePolicy { Storage = storage });
                var thirdPipeline = new TestInterceptorPipeline(new[] { third }, transport);
                var deflate = await SendAsync(thirdPipeline, HttpMethod.GET, "deflate");
                Assert.AreEqual("HIT", deflate.Headers.Get("X-Cache"));
                Assert.AreEqual("v3:deflate", deflate.GetBodyAsString());
                var zstd = await SendAsync(thirdPipeline, HttpMethod.GET, "zstd");
                Assert.AreEqual("HIT", zstd.Headers.Get("X-Cache"));
                Assert.AreEqual("v4:zstd", zstd.GetBodyAsString());

                Assert.AreEqual("v5:gzip", await SendGetAsync(thirdPipeline, "gzip"));
                Assert.AreEqual("v6:br", await SendGetAsync(thirdPipeline, "br"));
                await DrainAndDisposeAsync(third);
                Assert.AreEqual(6, transport.RequestCount);
            });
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

        // Sets the interceptor's clock, also returned as "clock" for a later interceptor, and returns the step that moves
        // it one tick. A GET stamped in the clock tick of an invalidation is not stored (RFC 9111 section 4.4), and then
        // the Vary signature is not registered again, so the checks for a surviving pre-POST variant would not look for it.
        private static Action SetClock(CacheInterceptor interceptor, out Func<DateTime> clock)
        {
            var nowUtc = DateTime.UtcNow;
            clock = () => nowUtc;
            interceptor.UtcNowProvider = clock;
            return () => nowUtc = nowUtc.AddTicks(1);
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

        // Fails every read of a variant record while FailRecordReads is set; everything else is a MemoryCacheStorage.
        private sealed class RecordFaultStorage : ICacheStorage
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage(maxEntries: 100);
            private volatile bool _failRecordReads;
            private int _recordReadFaults;

            internal bool FailRecordReads
            {
                get => _failRecordReads;
                set => _failRecordReads = value;
            }

            internal int RecordReadFaults => Volatile.Read(ref _recordReadFaults);

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
            {
                if (_failRecordReads && CacheInterceptor.IsVariantRecordKey(key))
                {
                    Interlocked.Increment(ref _recordReadFaults);
                    throw new InvalidOperationException("Injected variant record read fault.");
                }

                return _inner.GetAsync(key, cancellationToken);
            }

            public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
                => _inner.SetAsync(key, entry, cancellationToken);

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
                => _inner.RemoveAsync(key, cancellationToken);

            public Task ClearAsync(CancellationToken cancellationToken = default)
                => _inner.ClearAsync(cancellationToken);

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
                => _inner.GetCountAsync(cancellationToken);

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
                => _inner.GetSizeAsync(cancellationToken);
        }

        // The storage is caller-owned, so disposing the interceptor keeps it (the restart).
        private static async Task DrainAndDisposeAsync(CacheInterceptor interceptor)
        {
            await DrainAsync(interceptor);
            interceptor.Dispose();
        }
    }
}
