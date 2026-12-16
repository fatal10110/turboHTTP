using System;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// #466: CachePolicy.PartitionKeyProvider makes the partition part of the cache key, so a response stored for
    /// one identity is never served to another, and the partition id never reaches storage keys or events.
    /// </summary>
    public class CachePartitionTests
    {
        private const string Alice = "alice@example.test";
        private const string Bob = "bob@example.test";
        private static readonly Uri Target = new Uri("https://api.example.test/profile");

        [Test]
        public void EntryOfOnePartition_IsNotReturnedForAnother()
        {
            AssertAsync.Run(async () =>
            {
                string current = Alice;
                var transport = CacheableTransport();
                var pipeline = Pipeline(new CachePolicy
                {
                    Storage = new MemoryCacheStorage(),
                    PartitionKeyProvider = _ => current
                }, transport);

                await SendAsync(pipeline, HttpMethod.GET);
                await SendAsync(pipeline, HttpMethod.GET);
                Assert.AreEqual(1, transport.RequestCount, "alice: miss, then hit");

                current = Bob;
                await SendAsync(pipeline, HttpMethod.GET);
                Assert.AreEqual(2, transport.RequestCount, "bob never gets alice's entry");
                await SendAsync(pipeline, HttpMethod.GET);
                Assert.AreEqual(2, transport.RequestCount, "bob: hit on his own entry");

                current = null;
                await SendAsync(pipeline, HttpMethod.GET);
                Assert.AreEqual(3, transport.RequestCount, "the shared partition is separate too");

                current = Alice;
                await SendAsync(pipeline, HttpMethod.GET);
                Assert.AreEqual(3, transport.RequestCount, "alice's entry is still hers");
            });
        }

        [Test]
        public void PartitionId_NeverReachesStorageKeysOrEvents()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new CacheVarySecretKeyTests.RecordingStorage();
                var pipeline = Pipeline(new CachePolicy
                {
                    Storage = storage,
                    PartitionKeyProvider = _ => Alice
                }, CacheableTransport());

                var miss = await SendAsync(pipeline, HttpMethod.GET);
                var hit = await SendAsync(pipeline, HttpMethod.GET);

                Assert.Greater(storage.SetCount, 0, "the response was stored");
                storage.AssertNoneContains(Alice);
                foreach (var key in storage.Seen)
                {
                    if (key != null && key.Contains("|"))
                        StringAssert.StartsWith("p:", key, "a partitioned storage key");
                }

                Assert.AreEqual("GET https://api.example.test/profile", FindKey(miss, "CacheMiss"));
                Assert.AreEqual("GET https://api.example.test/profile", FindKey(hit, "CacheHit"));
            });
        }

        [Test]
        public void NoProviderOrEmptyPartition_UsesTheUnpartitionedKey()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new CacheVarySecretKeyTests.RecordingStorage();
                var transport = CacheableTransport();
                var pipeline = Pipeline(new CachePolicy
                {
                    Storage = storage,
                    PartitionKeyProvider = _ => string.Empty
                }, transport);

                await SendAsync(pipeline, HttpMethod.GET);
                await SendAsync(pipeline, HttpMethod.GET);

                Assert.AreEqual(1, transport.RequestCount);
                CollectionAssert.Contains(storage.Seen, "GET https://api.example.test/profile|~");
            });
        }

        [Test]
        public void UnsafeRequest_InvalidatesOwnAndSharedPartition_NotOthers()
        {
            AssertAsync.Run(async () =>
            {
                string current = Alice;
                var transport = CacheableTransport();
                var pipeline = Pipeline(new CachePolicy
                {
                    Storage = new MemoryCacheStorage(),
                    PartitionKeyProvider = _ => current
                }, transport);

                await SendAsync(pipeline, HttpMethod.GET);
                current = Bob;
                await SendAsync(pipeline, HttpMethod.GET);
                current = null;
                await SendAsync(pipeline, HttpMethod.GET);
                Assert.AreEqual(3, transport.RequestCount);

                current = Alice;
                await SendAsync(pipeline, HttpMethod.POST);
                Assert.AreEqual(4, transport.RequestCount);

                await SendAsync(pipeline, HttpMethod.GET);
                Assert.AreEqual(5, transport.RequestCount, "alice's entry was invalidated");
                current = null;
                await SendAsync(pipeline, HttpMethod.GET);
                Assert.AreEqual(6, transport.RequestCount, "the shared entry was invalidated");
                current = Bob;
                await SendAsync(pipeline, HttpMethod.GET);
                Assert.AreEqual(6, transport.RequestCount, "bob's partition is a separate cache");
            });
        }

        private static MockTransport CacheableTransport()
        {
            var headers = new HttpHeaders();
            headers.Set("Cache-Control", "max-age=60");
            return new MockTransport(HttpStatusCode.OK, headers, Encoding.UTF8.GetBytes("profile"));
        }

        private static TestInterceptorPipeline Pipeline(CachePolicy policy, MockTransport transport)
            => new TestInterceptorPipeline(new[] { new CacheInterceptor(policy) }, transport);

        private static async Task<RequestContext> SendAsync(TestInterceptorPipeline pipeline, HttpMethod method)
        {
            var body = method == HttpMethod.POST ? Encoding.UTF8.GetBytes("{}") : null;
            var request = new UHttpRequest(method, Target, new HttpHeaders(), body);
            var context = new RequestContext(request);
            var response = await pipeline.ExecuteAsync(request, context);
            response.Dispose();
            return context;
        }

        private static string FindKey(RequestContext context, string eventName)
        {
            foreach (var evt in context.Timeline)
            {
                if (evt.Name == eventName)
                    return evt.Data["key"] as string;
            }

            Assert.Fail(eventName + " not recorded");
            return null;
        }
    }
}
