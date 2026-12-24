using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// The removals for an unsafe method that got a non-error response (RFC 9111 section 4.4) outlive the interceptor in a
    /// storage it does not own, and never reach a storage it owned and disposed (#1870). The hooks of the probes place the
    /// dispose at a chosen point.
    /// </summary>
    [TestFixture]
    public class CacheDisposeInvalidationTests
    {
        // Two variants and the record that lists them.
        private const int StoredEntries = 3;

        private readonly List<string> _messages = new List<string>();

        [SetUp]
        public void SetUp()
        {
            _messages.Clear();
            TurboDiagnostics.SetSink(message =>
            {
                lock (_messages)
                    _messages.Add(message);
            });
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.ResetSink();
        }

        [Test]
        public void RequestAtOrigin_StillInvalidatesTheOtherInterceptor(
            [Values] bool metadata,
            [Values] bool disposeAsync) => AssertAsync.Run(async () =>
        {
            var storage = TrackedStorage.Create(metadata);
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await StoreVariantsAsync(origin, second, storage);

            origin.BeforeAnswer = () => DisposeAsync(first, disposeAsync);
            await origin.SendAsync(first, HttpMethod.POST);

            Assert.AreEqual(0, await storage.GetCountAsync());
            Assert.IsFalse(storage.IsDisposed);
            var response = await origin.SendAsync(second, HttpMethod.GET, "br");
            Assert.AreNotEqual("HIT", response.Headers.Get("X-Cache"));
        });

        [Test]
        public void RemovalsHalfDone_AreFinished([Values] bool metadata) => AssertAsync.Run(async () =>
        {
            var storage = TrackedStorage.Create(metadata);
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await StoreVariantsAsync(origin, second, storage);

            var disposedHalfway = false;
            storage.Probe.BeforeRemove = async _ =>
            {
                if (disposedHalfway || await storage.GetCountAsync() != StoredEntries - 1)
                    return;

                disposedHalfway = true;
                first.Dispose();
            };
            await origin.SendAsync(first, HttpMethod.POST);

            Assert.IsTrue(disposedHalfway);
            Assert.AreEqual(0, await storage.GetCountAsync());
        });

        [Test]
        public void DisposeAsync_WaitsForARunningRemoval_AtMostItsBound([Values] bool boundElapses) => AssertAsync.Run(async () =>
        {
            var storage = TrackedStorage.Create(metadata: true);
            var origin = new ProbeOrigin();
            var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await StoreVariantsAsync(origin, second, storage);
            Assert.AreEqual(TimeSpan.FromSeconds(5), CacheInterceptor.DefaultDisposeDrainTimeout);
            if (boundElapses)
                first.DisposeDrainTimeout = TimeSpan.FromMilliseconds(50);

            var hold = new Hold();
            HoldRemoval(storage, StoredEntries, hold);
            var post = origin.SendAsync(first, HttpMethod.POST);
            await hold.Started;

            var disposing = first.DisposeAsync().AsTask();
            if (boundElapses)
                await disposing;
            else
                Assert.IsFalse(disposing.IsCompleted, "DisposeAsync did not wait for a removal that is not cancelled.");

            hold.Release();
            await disposing;
            await post;
            Assert.AreEqual(0, await storage.GetCountAsync());
            Assert.IsFalse(storage.IsDisposed);
        });

        [Test]
        public void OwnedStorage_RequestAtOrigin_IsNotReachedAfterItsDispose([Values] bool metadata) => AssertAsync.Run(async () =>
        {
            var storage = TrackedStorage.Create(metadata);
            var origin = new ProbeOrigin();
            var cache = new CacheInterceptor(new CachePolicy { Storage = storage }, ownsStorage: true);
            await StoreVariantsAsync(origin, cache, storage);

            origin.BeforeAnswer = () => cache.DisposeAsync().AsTask();
            await origin.SendAsync(cache, HttpMethod.POST);

            Assert.IsTrue(storage.IsDisposed);
            Assert.AreEqual(0, storage.CallsAfterDispose);
        });

        // The storage ignores its tokens and the held removal outlasts the bound; heldAt 2 is the last variant, before the
        // record.
        [Test]
        public void OwnedStorage_RemovalPastTheBound_IsTheLastCall(
            [Values] bool metadata,
            [Values(StoredEntries, StoredEntries - 1)] int heldAt) => AssertAsync.Run(async () =>
        {
            var storage = TrackedStorage.Create(metadata);
            storage.IgnoresRemovalTokens = true;
            var origin = new ProbeOrigin();
            var cache = new CacheInterceptor(new CachePolicy { Storage = storage }, ownsStorage: true)
            {
                DisposeDrainTimeout = TimeSpan.FromMilliseconds(50)
            };
            await StoreVariantsAsync(origin, cache, storage);

            var hold = new Hold();
            HoldRemoval(storage, heldAt, hold);
            var post = origin.SendAsync(cache, HttpMethod.POST);
            await hold.Started;
            await cache.DisposeAsync();
            Assert.IsTrue(storage.IsDisposed);

            hold.Release();
            await post;
            Assert.AreEqual(0, storage.CallsAfterDispose);
        });

        [Test]
        public void RemovalFaultAfterCancelAndDispose_IsLoggedAndTheOthersAreRemoved() => AssertAsync.Run(async () =>
        {
            var storage = TrackedStorage.Create(metadata: true);
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await origin.GetAsync(second, "br");
            var failingKey = storage.Probe.LastStoredKey;
            await origin.GetAsync(second, "gzip");
            var otherKey = storage.Probe.LastStoredKey;

            var hold = new Hold();
            storage.Probe.BeforeRemove = async key =>
            {
                if (key != failingKey)
                    return;

                await hold.RunAsync();
                throw new InvalidOperationException("Injected removal fault.");
            };
            using var cancellation = new CancellationTokenSource();
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/resource"));
            var post = new TestInterceptorPipeline(new[] { first }, origin.Transport)
                .ExecuteAsync(request, new RequestContext(request), cancellation.Token);
            await hold.Started;
            cancellation.Cancel();
            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => (Task)post);

            first.Dispose();
            hold.Release();
            await first.DisposeAsync();

            Assert.AreEqual(0, first.BackgroundWorkCount);
            Assert.IsNotNull(await storage.GetAsync(failingKey));
            Assert.IsNull(await storage.GetAsync(otherKey));
            lock (_messages)
                Assert.IsTrue(_messages.Exists(message => message.Contains("Invalidation removal failed")));
        });

        private static async Task StoreVariantsAsync(ProbeOrigin origin, CacheInterceptor cache, TrackedStorage storage)
        {
            await origin.GetAsync(cache, "br");
            await origin.GetAsync(cache, "gzip");
            Assert.AreEqual(StoredEntries, await storage.GetCountAsync());
        }

        private static Task DisposeAsync(CacheInterceptor cache, bool disposeAsync)
        {
            if (disposeAsync)
                return cache.DisposeAsync().AsTask();

            cache.Dispose();
            return Task.CompletedTask;
        }

        // Holds the first removal that finds storedEntries entries.
        private static void HoldRemoval(TrackedStorage storage, int storedEntries, Hold hold)
        {
            storage.Probe.BeforeRemove = async _ =>
            {
                if (await storage.Probe.GetCountAsync() != storedEntries)
                    return;

                storage.Probe.BeforeRemove = null;
                await hold.RunAsync();
            };
        }

        private sealed class Hold
        {
            private readonly TaskCompletionSource<object> _started =
                new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<object> _released =
                new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Started => _started.Task;

            internal void Release() => _released.TrySetResult(null);

            internal Task RunAsync()
            {
                _started.TrySetResult(null);
                return _released.Task;
            }
        }

        // Counts the calls that arrive after its dispose. Its probe stays usable, so such a call is seen and not refused.
        private class TrackedStorage : ICacheStorage, IDisposable
        {
            private int _callsAfterDispose;
            private int _disposed;

            internal static TrackedStorage Create(bool metadata) => metadata ? new TrackedMetadataStorage() : new TrackedStorage();

            internal ProbeCacheStorage Probe { get; } = new ProbeCacheStorage();

            internal bool IgnoresRemovalTokens { get; set; }

            internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

            internal int CallsAfterDispose => Volatile.Read(ref _callsAfterDispose);

            public void Dispose() => Volatile.Write(ref _disposed, 1);

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
                => Track().GetAsync(key, cancellationToken);

            public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
                => Track().SetAsync(key, entry, cancellationToken);

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
                => Track().RemoveAsync(key, IgnoresRemovalTokens ? CancellationToken.None : cancellationToken);

            public Task ClearAsync(CancellationToken cancellationToken = default)
                => Track().ClearAsync(cancellationToken);

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
                => Track().GetCountAsync(cancellationToken);

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
                => Track().GetSizeAsync(cancellationToken);

            protected ProbeCacheStorage Track()
            {
                if (IsDisposed)
                    Interlocked.Increment(ref _callsAfterDispose);

                return Probe;
            }
        }

        private sealed class TrackedMetadataStorage : TrackedStorage, ICacheMetadataStorage
        {
            public Task<CacheEntry> GetMetadataAsync(string key, CancellationToken cancellationToken = default)
                => Track().GetMetadataAsync(key, cancellationToken);

            public Task<bool> TryReplaceAsync(
                string key,
                CacheEntry expected,
                CacheEntry replacement,
                CancellationToken cancellationToken = default)
                => Track().TryReplaceAsync(key, expected, replacement, cancellationToken);
        }
    }
}
