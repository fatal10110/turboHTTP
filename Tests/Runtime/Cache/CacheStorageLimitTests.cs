using System;
using System.Collections.Generic;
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
    /// #1725: a storable response above the storage's own body limit (<see cref="ICacheStorageLimits"/>) is not
    /// collected, and what it supersedes still leaves the storage.
    /// </summary>
    [TestFixture]
    public sealed class CacheStorageLimitTests
    {
        private const string Large = "0123456789";
        private static readonly Uri Target = new Uri("https://example.test/storage-limit");
        private static readonly string BaseKey = "GET " + CacheInterceptor.NormalizeUri(Target);

        [TestCase(false)]
        [TestCase(true)]
        public void KnownLengthAboveStorageLimit_PassesThroughAndRemovesTheSupersededEntry(bool buffered)
        {
            AssertAsync.Run(async () =>
            {
                var storage = new LimitedCacheStorage(Large.Length - 1);
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
                await SendAsync(cache, Body("small"));
                Assert.AreEqual(1, await storage.GetCountAsync());
                storage.ResetCalls();

                var body = Body(Large, buffered: buffered);
                var consumer = await SendAsync(cache, body);

                Assert.AreSame(body, consumer.Body, "The body was wrapped.");
                Assert.AreEqual(Large, consumer.Text);
                Assert.AreEqual(0, storage.SetCalls, "An entry the storage would drop was built.");
                Assert.AreEqual(0, await storage.GetCountAsync(), "The superseded entry is still stored.");
            });
        }

        // An empty bucket would take a slot of the bounded index and push out one that has entries.
        [Test]
        public void AboveStorageLimit_WithoutAStoredEntry_LeavesNoIndexBucket()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new LimitedCacheStorage(Large.Length - 1);
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });

                await SendAsync(cache, Body(Large));
                Assert.AreEqual(0, cache.VariantIndexCount);
                await SendAsync(cache, Body(Large), vary: "Accept-Encoding", acceptEncoding: "gzip");
                Assert.AreEqual(0, cache.VariantIndexCount);

                await SendAsync(cache, Body("small"));
                Assert.AreEqual(1, cache.VariantIndexCount);
            });
        }

        [Test]
        public void KnownLengthAtStorageLimit_IsStored()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new LimitedCacheStorage(Large.Length);
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });

                await SendAsync(cache, Body(Large));

                var entry = await storage.GetAsync(BaseKey + "|~");
                Assert.AreEqual(Large, Encoding.ASCII.GetString(entry.Body.ToArray()));
            });
        }

        // With the second policy limit the first read (4 bytes) crosses both limits.
        [TestCase(8L * 1024 * 1024)]
        [TestCase(3L)]
        public void UnknownLengthGrowingPastStorageLimit_StopsCollectingAndRemovesTheSupersededEntry(long policyLimit)
        {
            AssertAsync.Run(async () =>
            {
                var storage = new LimitedCacheStorage(2);
                using var cache = new CacheInterceptor(new CachePolicy
                {
                    Storage = storage,
                    MaxCacheableResponseBodyBytes = policyLimit
                });
                await SendAsync(cache, Body("ok"));
                Assert.AreEqual(1, await storage.GetCountAsync());
                storage.ResetCalls();

                var consumer = await SendAsync(cache, new UnknownLengthBody(Body(Large)));

                Assert.AreEqual(Large, consumer.Text);
                Assert.AreEqual(0, storage.SetCalls);
                Assert.AreEqual(0, await storage.GetCountAsync());
            });
        }

        // RFC 9111 section 4.1 (#479): a stored response supersedes the variants of every other Vary signature.
        [Test]
        public void AboveStorageLimit_RemovesVariantsOfAnotherSignature()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new LimitedCacheStorage(Large.Length - 1);
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
                await SendAsync(cache, Body("gzip"), vary: "Accept-Encoding", acceptEncoding: "gzip");
                await SendAsync(cache, Body("br"), vary: "Accept-Encoding", acceptEncoding: "br");
                Assert.AreEqual(3, await storage.GetCountAsync(), "Two variants and their record.");

                await SendAsync(cache, Body(Large), vary: "Accept-Language", acceptEncoding: "gzip");

                Assert.AreEqual(0, await storage.GetCountAsync());
            });
        }

        [Test]
        public void AboveStorageLimit_KeepsOtherVariantsOfItsSignature()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new LimitedCacheStorage(Large.Length - 1);
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
                await SendAsync(cache, Body("gzip"), vary: "Accept-Encoding", acceptEncoding: "gzip");
                await SendAsync(cache, Body("br"), vary: "Accept-Encoding", acceptEncoding: "br");

                await SendAsync(cache, Body(Large), vary: "Accept-Encoding", acceptEncoding: "gzip");

                Assert.AreEqual(2, await storage.GetCountAsync(), "The br variant and the record.");
                Assert.IsNotNull(await storage.GetAsync(CacheInterceptor.BuildVariantRecordKey(BaseKey)));
            });
        }

        [Test]
        public void NotStorableAboveStorageLimit_KeepsTheStoredEntry()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new LimitedCacheStorage(Large.Length - 1);
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
                await SendAsync(cache, Body("small"));

                await SendAsync(cache, Body(Large), cacheControl: "no-store");

                Assert.AreEqual(1, await storage.GetCountAsync(), "As for a no-store response within the limit.");
            });
        }

        [Test]
        public void HeadResponse_AnnouncedLengthIsNotItsBodySize()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new LimitedCacheStorage(Large.Length - 1);
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage, CacheHeadRequests = true });

                await SendAsync(cache, Body(string.Empty, length: Large.Length), method: HttpMethod.HEAD);

                Assert.AreEqual(1, await storage.GetCountAsync());
            });
        }

        [Test]
        public void StorageWithoutLimits_GetsEveryResponseWithinThePolicyLimit()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new CacheVarySecretKeyTests.RecordingStorage();
                using var cache = new CacheInterceptor(new CachePolicy
                {
                    Storage = storage,
                    MaxCacheableResponseBodyBytes = Large.Length
                });

                var body = Body(Large);
                var consumer = await SendAsync(cache, body);

                Assert.AreNotSame(body, consumer.Body);
                Assert.AreEqual(1, storage.SetCount);
            });
        }

        [Test]
        public void MemoryCacheStorage_ReportsTheLargestBodyItKeeps()
        {
            AssertAsync.Run(async () =>
            {
                using var storage = new MemoryCacheStorage(
                    maxSizeBytes: MemoryCacheStorage.FixedMetadataBytesPerEntry + Large.Length);
                var limit = ((ICacheStorageLimits)storage).MaxEntryBodyBytes;
                Assert.AreEqual(Large.Length, limit);

                await storage.SetAsync("fits", EntryOf(limit));
                await storage.SetAsync("too large", EntryOf(limit + 1));

                Assert.IsNotNull(await storage.GetAsync("fits"));
                Assert.IsNull(await storage.GetAsync("too large"));
                using var tiny = new MemoryCacheStorage(maxSizeBytes: 1);
                Assert.AreEqual(0, ((ICacheStorageLimits)tiny).MaxEntryBodyBytes);
            });
        }

        [Test]
        public void NegativeStorageLimit_IsRejected()
        {
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new CacheInterceptor(new CachePolicy { Storage = new LimitedCacheStorage(-1) }));
        }

        private static CacheEntry EntryOf(long bodyBytes)
        {
            return new CacheEntry(
                "key",
                System.Net.HttpStatusCode.OK,
                new HttpHeaders(),
                new byte[bodyBytes],
                DateTime.UtcNow,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                false);
        }

        private static async Task<CacheStorePathConsumer> SendAsync(
            CacheInterceptor cache,
            IResponseBodySource body,
            string cacheControl = "max-age=60",
            string vary = null,
            string acceptEncoding = null,
            HttpMethod method = HttpMethod.GET)
        {
            var headers = new HttpHeaders();
            headers.Set("Cache-Control", cacheControl);
            if (vary != null)
                headers.Set("Vary", vary);
            using var request = new UHttpRequest(method, Target);
            if (acceptEncoding != null)
                request.Headers.Set("Accept-Encoding", acceptEncoding);
            var context = new RequestContext(request);
            var consumer = new CacheStorePathConsumer();
            var baseKey = method == HttpMethod.GET ? BaseKey : "HEAD " + CacheInterceptor.NormalizeUri(Target);
            var handler = new CacheStoringHandler(consumer, cache, request, baseKey);

            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync(200, headers, body, context);
            CacheStorePathConsumer.WaitForStores(cache);
            return consumer;
        }

        private static MockResponseBodySource Body(string text, bool buffered = false, long? length = null)
        {
            var half = text.Length / 2;
            return new MockResponseBodySource(
                new List<ReadOnlyMemory<byte>>
                {
                    Encoding.ASCII.GetBytes(text.Substring(0, half)),
                    Encoding.ASCII.GetBytes(text.Substring(half))
                },
                length ?? text.Length,
                HttpHeaders.Empty,
                buffered);
        }

        /// <summary>A chunked body: its length is not announced.</summary>
        private sealed class UnknownLengthBody : IResponseBodySource
        {
            private readonly IResponseBodySource _inner;

            internal UnknownLengthBody(IResponseBodySource inner)
            {
                _inner = inner;
            }

            public long? Length => null;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data) => _inner.TryGetBufferedData(out data);

            public bool TryDetachBufferedBody(out DetachedBufferedBody body) => _inner.TryDetachBufferedBody(out body);

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) => _inner.ReadAsync(destination, ct);

            public ValueTask DrainAsync(CancellationToken ct) => _inner.DrainAsync(ct);

            public void Abort() => _inner.Abort();

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => _inner.GetTrailersAsync(ct);

            public ValueTask DisposeAsync() => _inner.DisposeAsync();
        }
    }

    /// <summary>A custom storage that reports a body limit and counts the entries it is given.</summary>
    internal sealed class LimitedCacheStorage : ICacheStorage, ICacheStorageLimits
    {
        private readonly MemoryCacheStorage _inner = new MemoryCacheStorage();
        private int _setCalls;

        internal LimitedCacheStorage(long maxEntryBodyBytes)
        {
            MaxEntryBodyBytes = maxEntryBodyBytes;
        }

        public long MaxEntryBodyBytes { get; }

        internal int SetCalls => Volatile.Read(ref _setCalls);

        internal void ResetCalls() => Volatile.Write(ref _setCalls, 0);

        public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
            => _inner.GetAsync(key, cancellationToken);

        public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _setCalls);
            return _inner.SetAsync(key, entry, cancellationToken);
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            => _inner.RemoveAsync(key, cancellationToken);

        public Task ClearAsync(CancellationToken cancellationToken = default) => _inner.ClearAsync(cancellationToken);

        public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
            => _inner.GetCountAsync(cancellationToken);

        public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
            => _inner.GetSizeAsync(cancellationToken);
    }
}
