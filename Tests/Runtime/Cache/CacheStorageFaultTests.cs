using System;
using System.IO;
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
    /// Storage is best-effort on every foreground cache path (#462): a storage fault never fails a request the
    /// network or a stored entry can answer.
    /// </summary>
    [TestFixture]
    public class CacheStorageFaultTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        // Polls the interceptor's own work counters (no fixed sleep): both reach zero only after every queued storage
        // mutation and background task has finished.
        private static async Task WaitUntilDrainedAsync(CacheInterceptor middleware)
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (middleware.PendingMutationCount != 0 || middleware.BackgroundWorkCount != 0)
            {
                if (DateTime.UtcNow >= deadline)
                    Assert.Fail("The interceptor's background work did not drain.");

                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        [Test]
        public void FailedLookup_IsMiss_AndRequestGoesToNetwork()
        {
            Task.Run(async () =>
            {
                using var storage = new FaultInjectingCacheStorage { FailGet = true };
                using var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });

                var headers = new HttpHeaders();
                headers.Set("Cache-Control", "max-age=60");
                var transport = new MockTransport(HttpStatusCode.OK, headers, Encoding.UTF8.GetBytes("network"));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/lookup-fault"));
                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.GreaterOrEqual(storage.GetCalls, 1, "The lookup must have reached the faulting storage.");
                Assert.AreEqual(1, transport.RequestCount);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("network", response.GetBodyAsString());
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Post201_WithFailingInvalidation_StillReturns201()
        {
            Task.Run(async () =>
            {
                using var storage = new FaultInjectingCacheStorage { FailRemove = true };
                using var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });

                var transport = new MockTransport(
                    HttpStatusCode.Created,
                    new HttpHeaders(),
                    Encoding.UTF8.GetBytes("created"));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/orders"));
                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
                Assert.AreEqual("created", response.GetBodyAsString());
                Assert.AreEqual(1, transport.RequestCount);
                // The GET and HEAD keys are both attempted: one failed removal does not stop the rest.
                Assert.AreEqual(2, storage.FailedRemoveCalls);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void NotModified_WithFailingMergeStore_StillServesStoredEntry()
        {
            Task.Run(async () =>
            {
                using var storage = new FaultInjectingCacheStorage();
                using var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });

                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    var call = Interlocked.Increment(ref callCount);
                    var headers = new HttpHeaders();
                    headers.Set("Cache-Control", "no-cache");
                    headers.Set("ETag", "\"v1\"");
                    return Task.FromResult(call == 1
                        ? new UHttpResponse(HttpStatusCode.OK, headers, Encoding.UTF8.GetBytes("stored"), ctx.Elapsed, req)
                        : new UHttpResponse(HttpStatusCode.NotModified, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                });
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                var uri = new Uri("https://example.test/merge-fault");

                await WarmAsync(pipeline, storage, uri);
                storage.FailSet = true;

                var request = new UHttpRequest(HttpMethod.GET, uri);
                using var revalidated = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(2, callCount);
                Assert.GreaterOrEqual(storage.FailedSetCalls, 1, "The 304 merge must have reached the faulting storage.");
                Assert.AreEqual(HttpStatusCode.OK, revalidated.StatusCode);
                Assert.AreEqual("REVALIDATED", revalidated.Headers.Get("X-Cache"));
                Assert.AreEqual("stored", revalidated.GetBodyAsString());
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ModifiedRevalidation_WithFailingRemoval_DeliversFreshResponse()
        {
            Task.Run(async () =>
            {
                using var storage = new FaultInjectingCacheStorage();
                using var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });

                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    var call = Interlocked.Increment(ref callCount);
                    var headers = new HttpHeaders();
                    headers.Set("Cache-Control", "no-cache");
                    headers.Set("ETag", call == 1 ? "\"v1\"" : "\"v2\"");
                    var body = Encoding.UTF8.GetBytes(call == 1 ? "old" : "fresh");
                    return Task.FromResult(new UHttpResponse(HttpStatusCode.OK, headers, body, ctx.Elapsed, req));
                });
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                var uri = new Uri("https://example.test/modified-fault");

                await WarmAsync(pipeline, storage, uri);
                storage.FailRemove = true;

                var request = new UHttpRequest(HttpMethod.GET, uri);
                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(2, callCount);
                Assert.GreaterOrEqual(storage.FailedRemoveCalls, 1, "The revalidation removal must have been attempted.");
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("fresh", response.GetBodyAsString());
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void StaleUnrevalidatableEntry_WithFailingRemoval_GoesToNetwork()
        {
            Task.Run(async () =>
            {
                using var storage = new FaultInjectingCacheStorage();
                using var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });

                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    var call = Interlocked.Increment(ref callCount);
                    // Stored but immediately stale, and without validators it cannot be revalidated.
                    var headers = new HttpHeaders();
                    headers.Set("Cache-Control", "max-age=0");
                    var body = Encoding.UTF8.GetBytes(call == 1 ? "old" : "network");
                    return Task.FromResult(new UHttpResponse(HttpStatusCode.OK, headers, body, ctx.Elapsed, req));
                });
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                var uri = new Uri("https://example.test/stale-fault");

                await WarmAsync(pipeline, storage, uri);
                storage.FailRemove = true;

                var request = new UHttpRequest(HttpMethod.GET, uri);
                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(2, callCount);
                Assert.GreaterOrEqual(storage.FailedRemoveCalls, 1, "The stale-entry removal must have been attempted.");
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("network", response.GetBodyAsString());
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Post201_CallerCancelledDuringInvalidation_PropagatesCancellationAndAbortsBody()
        {
            Task.Run(async () =>
            {
                using var requestCts = new CancellationTokenSource();
                using var storage = new FaultInjectingCacheStorage
                {
                    // The caller cancels while the invalidation removal is in flight; the storage honours it.
                    OnRemove = (key, ct) =>
                    {
                        requestCts.Cancel();
                        return Task.FromCanceled(requestCts.Token);
                    }
                };
                using var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });

                var body = new AbortProbeBodySource(Encoding.UTF8.GetBytes("created"));
                int responseStarts = 0;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    Interlocked.Increment(ref responseStarts);
                    return handler.OnResponseStartAsync((int)HttpStatusCode.Created, new HttpHeaders(), body, ctx)
                        .AsTask();
                });
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/orders-cancelled"));
                OperationCanceledException cancellation = null;
                try
                {
                    using var response = await TestHelpers.AssertCompletesWithinAsync(
                        pipeline.ExecuteAsync(request, new RequestContext(request), requestCts.Token),
                        Timeout,
                        "The cancelled request did not complete.");
                    Assert.Fail($"Caller cancellation was swallowed; the response {response.StatusCode} was delivered.");
                }
                catch (OperationCanceledException ex)
                {
                    cancellation = ex;
                }

                Assert.IsNotNull(cancellation, "Caller cancellation must propagate, not be logged as a storage fault.");
                Assert.AreEqual(1, Volatile.Read(ref responseStarts));
                Assert.AreEqual(1, body.AbortCount, "The undelivered response body must be aborted.");
                // RFC 9111 section 4.4 (#463): the invalidation runs on the interceptor's background token, so the
                // caller's cancellation does not stop the remaining keys. The caller resumes while the background removal
                // may still be running, so wait for the interceptor's queued and background work to drain first.
                await WaitUntilDrainedAsync(middleware);
                Assert.AreEqual(2, storage.RemoveHookCalls, "Caller cancellation stopped the remaining invalidation keys (GET and HEAD).");
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Post201_StorageInternalCancellation_IsFault_AndStillReturns201()
        {
            Task.Run(async () =>
            {
                using var storage = new FaultInjectingCacheStorage
                {
                    // An operation-cancelled exception the caller did not request (e.g. a storage-internal timeout).
                    OnRemove = (key, ct) => Task.FromCanceled(new CancellationToken(canceled: true))
                };
                using var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });

                var transport = new MockTransport(
                    HttpStatusCode.Created,
                    new HttpHeaders(),
                    Encoding.UTF8.GetBytes("created"));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/orders-internal"));
                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
                Assert.AreEqual("created", response.GetBodyAsString());
                Assert.AreEqual(2, storage.RemoveHookCalls, "The GET and HEAD keys are both attempted.");
            }).GetAwaiter().GetResult();
        }

        // Runs the first request and waits until its (background) store has reached storage, so a fault switched
        // on afterwards only affects the request under test.
        private static async Task WarmAsync(TestInterceptorPipeline pipeline, FaultInjectingCacheStorage storage, Uri uri)
        {
            var request = new UHttpRequest(HttpMethod.GET, uri);
            using (var response = await pipeline.ExecuteAsync(request, new RequestContext(request)))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsNotNull(response.GetBodyAsString());
            }

            await TestHelpers.AssertCompletesWithinAsync(
                storage.FirstSetCompleted,
                Timeout,
                "The warm-up response should have been stored.");
        }

        /// <summary>Delegates to <see cref="MemoryCacheStorage"/>; each operation can be switched to throw.</summary>
        private sealed class FaultInjectingCacheStorage : ICacheStorage, IDisposable
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage();
            private readonly TaskCompletionSource<bool> _firstSetCompleted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _failGet;
            private int _failSet;
            private int _failRemove;
            private int _getCalls;
            private int _failedSetCalls;
            private int _failedRemoveCalls;
            private int _removeHookCalls;

            public bool FailGet
            {
                get => Volatile.Read(ref _failGet) != 0;
                set => Volatile.Write(ref _failGet, value ? 1 : 0);
            }

            public bool FailSet
            {
                get => Volatile.Read(ref _failSet) != 0;
                set => Volatile.Write(ref _failSet, value ? 1 : 0);
            }

            public bool FailRemove
            {
                get => Volatile.Read(ref _failRemove) != 0;
                set => Volatile.Write(ref _failRemove, value ? 1 : 0);
            }

            public int GetCalls => Volatile.Read(ref _getCalls);
            public int FailedSetCalls => Volatile.Read(ref _failedSetCalls);
            public int FailedRemoveCalls => Volatile.Read(ref _failedRemoveCalls);
            public Task FirstSetCompleted => _firstSetCompleted.Task;

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _getCalls);
                if (FailGet)
                    return Task.FromException<CacheEntry>(new IOException("Injected GetAsync fault."));
                return _inner.GetAsync(key, cancellationToken);
            }

            public async Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
            {
                if (FailSet)
                {
                    Interlocked.Increment(ref _failedSetCalls);
                    throw new IOException("Injected SetAsync fault.");
                }

                await _inner.SetAsync(key, entry, cancellationToken).ConfigureAwait(false);
                _firstSetCompleted.TrySetResult(true);
            }

            /// <summary>When set, replaces every <see cref="RemoveAsync"/> call.</summary>
            public Func<string, CancellationToken, Task> OnRemove { get; set; }

            public int RemoveHookCalls => Volatile.Read(ref _removeHookCalls);

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                var onRemove = OnRemove;
                if (onRemove != null)
                {
                    Interlocked.Increment(ref _removeHookCalls);
                    return onRemove(key, cancellationToken);
                }

                if (FailRemove)
                {
                    Interlocked.Increment(ref _failedRemoveCalls);
                    return Task.FromException(new IOException("Injected RemoveAsync fault."));
                }

                return _inner.RemoveAsync(key, cancellationToken);
            }

            public Task ClearAsync(CancellationToken cancellationToken = default)
            {
                return _inner.ClearAsync(cancellationToken);
            }

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
            {
                return _inner.GetCountAsync(cancellationToken);
            }

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
            {
                return _inner.GetSizeAsync(cancellationToken);
            }

            public void Dispose()
            {
                _inner.Dispose();
            }
        }

        private sealed class CallbackTransport : IHttpTransport
        {
            private readonly Func<UHttpRequest, IHttpHandler, RequestContext, CancellationToken, Task> _dispatch;

            internal CallbackTransport(Func<UHttpRequest, IHttpHandler, RequestContext, CancellationToken, Task> dispatch)
            {
                _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                return _dispatch(request, handler, context, cancellationToken);
            }

            public ValueTask<UHttpResponse> SendAsync(
                UHttpRequest request,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public void Dispose()
            {
            }
        }

        /// <summary>A buffered body that counts <see cref="Abort"/> calls.</summary>
        private sealed class AbortProbeBodySource : IResponseBodySource
        {
            private readonly BufferedResponseBodySource _inner;
            private int _abortCount;

            internal AbortProbeBodySource(byte[] data)
            {
                _inner = new BufferedResponseBodySource(data, HttpHeaders.Empty);
            }

            public int AbortCount => Volatile.Read(ref _abortCount);

            public long? Length => _inner.Length;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                return _inner.TryGetBufferedData(out data);
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                return _inner.TryDetachBufferedBody(out body);
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                return _inner.ReadAsync(destination, ct);
            }

            public ValueTask DrainAsync(CancellationToken ct)
            {
                return _inner.DrainAsync(ct);
            }

            public void Abort()
            {
                Interlocked.Increment(ref _abortCount);
                _inner.Abort();
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                return _inner.GetTrailersAsync(ct);
            }

            public ValueTask DisposeAsync()
            {
                return _inner.DisposeAsync();
            }
        }
    }
}
