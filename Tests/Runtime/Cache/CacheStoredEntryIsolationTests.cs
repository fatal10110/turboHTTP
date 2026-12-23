using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// A storage hands out its stored entry without a copy (#488): neither a served response nor a caller of
    /// <see cref="MemoryCacheStorage.GetAsync"/> can change it.
    /// </summary>
    [TestFixture]
    public sealed class CacheStoredEntryIsolationTests
    {
        private const string BaseKey = "GET https://example.test/isolation";
        private const string StorageKey = BaseKey + "|~";
        private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(10);
        private static readonly Uri Resource = new Uri("https://example.test/isolation");

        [Test]
        public void MemoryStorage_ReturnsTheStoredEntryItself_ReadOnly()
        {
            AssertAsync.Run(async () =>
            {
                using var storage = new MemoryCacheStorage();
                await storage.SetAsync("k", Entry("k"));

                var stored = await storage.GetAsync("k");

                Assert.AreSame(stored, await storage.GetAsync("k"), "GetAsync copied the entry.");
                Assert.Throws<InvalidOperationException>(() => stored.Headers.Set("X-Multi", "changed"));
                Assert.Throws<InvalidOperationException>(() => stored.Headers.Add("X-Multi", "changed"));
                Assert.Throws<InvalidOperationException>(() => stored.Headers.Remove("X-Multi"));
                Assert.Throws<InvalidOperationException>(() => stored.Headers.Clear());
                Assert.Throws<InvalidOperationException>(() => stored.Trailers.Set("X-Trailer", "changed"));
                Assert.IsFalse(stored.VaryHeaders is string[], "The Vary names can be cast to a mutable array.");
                AssertUnchanged(stored);
            });
        }

        [Test]
        public void MemoryStorage_KeepsItsOwnCopy_AndCloneCanBeChanged()
        {
            AssertAsync.Run(async () =>
            {
                using var storage = new MemoryCacheStorage();
                var original = Entry("k");
                await storage.SetAsync("k", original);

                original.Headers.Add("X-Multi", "three");
                original.Trailers.Set("X-Trailer", "changed");
                var clone = (await storage.GetAsync("k")).Clone();
                clone.Headers.Add("X-Multi", "three");
                clone.Headers.Remove("Cache-Control");
                clone.Trailers.Set("X-Trailer", "changed");

                AssertUnchanged(await storage.GetAsync("k"));
            });
        }

        [TestCase(true, TestName = "Hit_ConsumerChangesHeadersAndTrailers_StoredEntryIsUnchanged_MemoryStorage")]
        [TestCase(false, TestName = "Hit_ConsumerChangesHeadersAndTrailers_StoredEntryIsUnchanged_SharingStorage")]
        public void Hit_ConsumerChangesHeadersAndTrailers_StoredEntryIsUnchanged(bool memoryStorage)
        {
            AssertAsync.Run(async () =>
            {
                ICacheStorage storage = memoryStorage ? new MemoryCacheStorage() : new SharingStorage();
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
                Store(cache, vary: null);
                var stored = await storage.GetAsync(StorageKey);
                Assert.IsNotNull(stored, "The response was not stored.");

                for (var hit = 0; hit < 2; hit++)
                {
                    var consumer = await HitAsync(cache);
                    CollectionAssert.AreEqual(new[] { "one", "two" }, consumer.Headers.GetValues("X-Multi"));
                    Assert.AreEqual("sum", consumer.Trailers.Get("X-Trailer"));

                    consumer.Headers.Add("X-Multi", "three");
                    consumer.Headers.Set("Cache-Control", "no-store");
                    consumer.Headers.Remove("Date");
                    consumer.Trailers.Set("X-Trailer", "changed");

                    Assert.AreSame(stored, await storage.GetAsync(StorageKey), "The hit replaced or copied the stored entry.");
                    AssertUnchanged(stored);
                    Assert.IsNotNull(stored.Headers.Get("Date"));
                    Assert.IsNull(stored.Headers.Get("Age"), "The Age of a hit reached the stored entry.");
                }
            });
        }

        // An ICacheStorage outside the package may change the entry it is given before keeping it.
        [Test]
        public void ExternalStorage_ReceivesAnEntryItMayChange()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new SharingStorage { OnSet = static entry => entry.Headers.Set("X-Stored-By", "external") };
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
                Store(cache, vary: null);

                var consumer = await HitAsync(cache);

                Assert.AreEqual("external", consumer.Headers.Get("X-Stored-By"));
            });
        }

        [Test]
        public void SignatureSnapshot_IsOrdinalAndNeverChangesOnceTaken()
        {
            // Failed removals keep the superseded signatures registered (#479), so one key has several.
            var storage = new SharingStorage { FailRemovals = true };
            using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
            Store(cache, vary: "X-B");
            var first = cache.GetSignatureSnapshot(BaseKey, out _);
            Store(cache, vary: "x-c");
            Store(cache, vary: null);
            Store(cache, vary: "X-A, Accept");
            Store(cache, vary: "X-B");
            var second = cache.GetSignatureSnapshot(BaseKey, out _);
            storage.FailRemovals = false;
            Store(cache, vary: "X-B");
            var third = cache.GetSignatureSnapshot(BaseKey, out _);

            CollectionAssert.AreEqual(new[] { "x-b" }, first);
            CollectionAssert.AreEqual(new[] { string.Empty, "accept\nx-a", "x-b", "x-c" }, second);
            CollectionAssert.AreEqual(new[] { "x-b" }, third);
        }

        // The body has ended but the source still waits for its trailers: the store waits for them, within a bound.
        [TestCase(true)]
        [TestCase(false)]
        public void Tee_TrailersPendingAtDispose_AreStoredOrCancelled(bool trailersArrive)
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
                var inner = new PendingTrailersBody();
                var now = DateTime.UtcNow;
                var tee = new TeeBodySource(
                    inner, cache, HttpMethod.GET, Resource, new HttpHeaders(), BaseKey, 200, Fields(null), now, now, 1024);
                Assert.AreEqual(0, await tee.ReadAsync(new byte[1], CancellationToken.None));

                var dispose = tee.DisposeAsync().AsTask();
                Assert.IsFalse(dispose.IsCompleted, "The store did not wait for the trailers.");
                if (trailersArrive)
                    inner.Complete(Trailers());

                Assert.AreSame(dispose, await Task.WhenAny(dispose, Task.Delay(WaitBound)), "Dispose was not bounded.");
                await dispose;
                Drain(cache);
                var stored = await storage.GetAsync(StorageKey);
                if (trailersArrive)
                    Assert.AreEqual("sum", stored.Trailers.Get("X-Trailer"));
                else
                    Assert.IsNull(stored, "A response without its trailers was stored.");
            });
        }

        private static async Task<RecordingConsumer> HitAsync(CacheInterceptor cache)
        {
            var request = new UHttpRequest(HttpMethod.GET, Resource);
            var consumer = new RecordingConsumer();
            var dispatch = cache.Wrap(static (_, _, _, _) => throw new AssertionException("The lookup missed."));
            await dispatch(request, consumer, new RequestContext(request), CancellationToken.None);
            return consumer;
        }

        private static void Store(CacheInterceptor cache, string vary)
        {
            var body = new SegmentedBuffer();
            body.Write(Encoding.UTF8.GetBytes("payload"));
            cache.QueueStoreResponse(
                HttpMethod.GET, Resource, new HttpHeaders(), BaseKey, 200, Fields(vary), body, Trailers());
            Drain(cache);
        }

        private static void Drain(CacheInterceptor cache)
        {
            Assert.IsTrue(
                SpinWait.SpinUntil(() => cache.PendingMutationCount == 0, WaitBound),
                "A queued store did not finish.");
        }

        private static HttpHeaders Fields(string vary)
        {
            var headers = new HttpHeaders();
            headers.Set("Cache-Control", "max-age=3600");
            headers.Add("X-Multi", "one");
            headers.Add("X-Multi", "two");
            if (vary != null)
                headers.Set("Vary", vary);
            return headers;
        }

        private static HttpHeaders Trailers()
        {
            var trailers = new HttpHeaders();
            trailers.Set("X-Trailer", "sum");
            return trailers;
        }

        private static CacheEntry Entry(string key)
        {
            var now = DateTime.UtcNow;
            return new CacheEntry(
                key, HttpStatusCode.OK, Fields(null), Encoding.UTF8.GetBytes("payload"), now, now.AddHours(1), null, null,
                Resource, new[] { "accept" }, null, null, mustRevalidate: false, trailers: Trailers());
        }

        private static void AssertUnchanged(CacheEntry stored)
        {
            Assert.AreEqual("max-age=3600", stored.Headers.Get("Cache-Control"));
            CollectionAssert.AreEqual(new[] { "one", "two" }, stored.Headers.GetValues("X-Multi"));
            Assert.AreEqual("sum", stored.Trailers.Get("X-Trailer"));
        }

        private sealed class RecordingConsumer : IHttpHandler
        {
            internal HttpHeaders Headers { get; private set; }

            internal HttpHeaders Trailers { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Headers = headers;
                Trailers = await body.GetTrailersAsync(CancellationToken.None);
                await body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Assert.Fail("Unexpected error: " + error);
            }
        }

        // Keeps and returns the entries it is given, headers changeable, as a storage outside the package may.
        private sealed class SharingStorage : ICacheStorage
        {
            private readonly Dictionary<string, CacheEntry> _entries = new Dictionary<string, CacheEntry>();

            internal Action<CacheEntry> OnSet { get; set; }

            internal bool FailRemovals { get; set; }

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
            {
                lock (_entries)
                    return Task.FromResult(_entries.TryGetValue(key, out var entry) ? entry : null);
            }

            public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
            {
                OnSet?.Invoke(entry);
                lock (_entries)
                    _entries[key] = entry;
                return Task.CompletedTask;
            }

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                if (FailRemovals)
                    return Task.FromException(new InvalidOperationException("Removal refused."));
                lock (_entries)
                    _entries.Remove(key);
                return Task.CompletedTask;
            }

            public Task ClearAsync(CancellationToken cancellationToken = default)
            {
                lock (_entries)
                    _entries.Clear();
                return Task.CompletedTask;
            }

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
            {
                lock (_entries)
                    return Task.FromResult(_entries.Count);
            }

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default) => Task.FromResult(0L);
        }

        private sealed class PendingTrailersBody : IResponseBodySource
        {
            private readonly TaskCompletionSource<HttpHeaders> _trailers =
                new TaskCompletionSource<HttpHeaders>(TaskCreationOptions.RunContinuationsAsynchronously);

            public long? Length => null;

            internal void Complete(HttpHeaders trailers) => _trailers.SetResult(trailers);

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) => new ValueTask<int>(0);

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort()
            {
            }

            public async ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                using (ct.Register(() => _trailers.TrySetCanceled()))
                    return await _trailers.Task;
            }

            public ValueTask DisposeAsync() => default;
        }
    }
}
