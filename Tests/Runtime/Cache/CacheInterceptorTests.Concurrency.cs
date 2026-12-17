using System;
using System.Collections.Concurrent;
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
    // Interleavings of background cache work with lookups, revalidations, invalidations and dispose
    // (#463, #476, #477, #490, #491, #493).
    public partial class CacheInterceptorTests
    {
        private const string ConcurrencyOrigin = "https://example.test";
        private static readonly DateTime ConcurrencyEpoch = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan ConcurrencyTimeout = TimeSpan.FromSeconds(10);

        [Test]
        public void Concurrency_GetInFlightAcrossUnsafeInvalidation_DoesNotStoreOlderResponse()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage();
                var clock = new ConcurrencyClock(ConcurrencyEpoch);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Now };
                var firstGetStarted = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseFirstGet = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gets = 0;
                var transport = new MockTransport(Handler(async (req, ctx, ct) =>
                {
                    if (req.Method == HttpMethod.POST)
                        return ConcurrencyResponse(req, HttpStatusCode.OK, "posted", "no-store");

                    if (Interlocked.Increment(ref gets) == 1)
                    {
                        firstGetStarted.TrySetResult(null);
                        await releaseFirstGet.Task.ConfigureAwait(false);
                        return ConcurrencyResponse(req, HttpStatusCode.OK, "old", "max-age=60");
                    }

                    return ConcurrencyResponse(req, HttpStatusCode.OK, "new", "max-age=60");
                }));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var inFlightGet = SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/r");
                await WithConcurrencyTimeout(firstGetStarted.Task, "The first GET never reached the transport.");

                clock.Advance(TimeSpan.FromSeconds(1));
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.POST, "/r");

                releaseFirstGet.TrySetResult(null);
                await WithConcurrencyTimeout(inFlightGet, "The first GET did not complete.");
                await DrainConcurrencyAsync(middleware);
                Assert.IsNull(
                    await storage.FindAsync("GET " + ConcurrencyOrigin + "/r"),
                    "A GET that started before the POST invalidation stored its older response (RFC 9111 section 4.4).");

                clock.Advance(TimeSpan.FromSeconds(1));
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/r");
                await DrainConcurrencyAsync(middleware);
                var stored = await storage.FindAsync("GET " + ConcurrencyOrigin + "/r");
                Assert.IsNotNull(stored, "A GET that started after the invalidation was not stored.");
                Assert.AreEqual("new", Encoding.UTF8.GetString(stored.Body.ToArray()));
                await middleware.DisposeAsync();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_GetStartedInSameClockTickAsInvalidation_DoesNotStoreResponse()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage();
                var clock = new ConcurrencyClock(ConcurrencyEpoch);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Now };
                var getStarted = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseGet = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                var transport = new MockTransport(Handler(async (req, ctx, ct) =>
                {
                    if (req.Method == HttpMethod.POST)
                        return ConcurrencyResponse(req, HttpStatusCode.OK, "posted", "no-store");

                    getStarted.TrySetResult(null);
                    await releaseGet.Task.ConfigureAwait(false);
                    return ConcurrencyResponse(req, HttpStatusCode.OK, "old", "max-age=60");
                }));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                // The clock does not advance: the GET and the invalidation share one tick, so their order is unknown.
                var inFlightGet = SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/same-tick");
                await WithConcurrencyTimeout(getStarted.Task, "The GET never reached the transport.");
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.POST, "/same-tick");

                releaseGet.TrySetResult(null);
                await WithConcurrencyTimeout(inFlightGet, "The GET did not complete.");
                await DrainConcurrencyAsync(middleware);
                Assert.IsNull(
                    await storage.FindAsync("GET " + ConcurrencyOrigin + "/same-tick"),
                    "A GET stamped in the same clock tick as the invalidation stored its response (RFC 9111 section 4.4).");
                await middleware.DisposeAsync();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_CallerCancelledAfterUnsafeResponseStatus_StillInvalidates()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage();
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                var transport = new MockTransport(Handler((req, ctx, ct) =>
                    Task.FromResult(ConcurrencyResponse(req, HttpStatusCode.OK, "cached", "max-age=60"))));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/i");
                await DrainConcurrencyAsync(middleware);
                Assert.IsNotNull(await storage.FindAsync("GET " + ConcurrencyOrigin + "/i"), "Setup: the GET was not stored.");

                using (var callerCancellation = new CancellationTokenSource())
                {
                    // The caller gives up as soon as the non-error status is known.
                    DispatchFunc next = async (req, handler, ctx, ct) =>
                    {
                        handler.OnRequestStart(req, ctx);
                        callerCancellation.Cancel();
                        await handler.OnResponseStartAsync(204, new HttpHeaders(), null, ctx).ConfigureAwait(false);
                    };
                    var post = new UHttpRequest(HttpMethod.POST, new Uri(ConcurrencyOrigin + "/i"));
                    try
                    {
                        await middleware.Wrap(next)(post, new ConcurrencyRecordingHandler(), new RequestContext(post), callerCancellation.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // The caller's wait for the invalidation may observe its own cancellation.
                    }
                }

                await DrainConcurrencyAsync(middleware);
                Assert.IsNull(
                    await storage.FindAsync("GET " + ConcurrencyOrigin + "/i"),
                    "Caller cancellation after a 2xx to an unsafe method skipped the invalidation (RFC 9111 section 4.4).");
                await middleware.DisposeAsync();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_StaleWhileRevalidate_CallerDisposingRequestOnResponse_StillRevalidates()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage();
                var clock = new ConcurrencyClock(ConcurrencyEpoch);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Now };
                var transport = new MockTransport(Handler((req, ctx, ct) => Task.FromResult(
                    ConcurrencyResponse(req, HttpStatusCode.OK, "swr", "max-age=1, stale-while-revalidate=60", "\"v1\""))));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/s");
                await DrainConcurrencyAsync(middleware);

                clock.Advance(TimeSpan.FromSeconds(5));
                var request = new UHttpRequest(HttpMethod.GET, new Uri(ConcurrencyOrigin + "/s"));
                var handler = new ConcurrencyRecordingHandler { DisposeOnResponseStart = request };
                await middleware.Wrap(transport.DispatchAsync)(request, handler, new RequestContext(request), CancellationToken.None);

                Assert.AreEqual(200, handler.StatusCode, "The stale entry was not served.");
                await WaitUntilAsync(
                    () => Task.FromResult(transport.RequestCount == 2 && middleware.BackgroundRevalidationCount == 0),
                    ConcurrencyTimeout,
                    "Disposing the request after the STALE response start prevented the background revalidation.");
                await DrainConcurrencyAsync(middleware);
                await middleware.DisposeAsync();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_StaleWhileRevalidate_ServingThrows_ReleasesSlotWithoutRevalidating()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage();
                var clock = new ConcurrencyClock(ConcurrencyEpoch);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Now };
                var transport = new MockTransport(Handler((req, ctx, ct) => Task.FromResult(
                    ConcurrencyResponse(req, HttpStatusCode.OK, "swr", "max-age=1, stale-while-revalidate=60", "\"v1\""))));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/t");
                await DrainConcurrencyAsync(middleware);

                clock.Advance(TimeSpan.FromSeconds(5));
                var request = new UHttpRequest(HttpMethod.GET, new Uri(ConcurrencyOrigin + "/t"));
                var threw = false;
                try
                {
                    await middleware.Wrap(transport.DispatchAsync)(
                        request,
                        new ConcurrencyRecordingHandler { ThrowOnResponseStart = true },
                        new RequestContext(request),
                        CancellationToken.None);
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }

                Assert.IsTrue(threw, "The handler's exception did not reach the caller.");
                Assert.AreEqual(0, middleware.BackgroundRevalidationCount, "The background-revalidation slot leaked.");
                await DrainConcurrencyAsync(middleware);
                Assert.AreEqual(1, transport.RequestCount, "A revalidation started although serving the stale entry failed.");
                request.Dispose();
                await middleware.DisposeAsync();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_Late304ForOlderEntry_DoesNotOverwriteNewerEntry()
        {
            RunLateValidationResponseScenario(lateNotModified: true);
        }

        [Test]
        public void Concurrency_Late200ForOlderEntry_DoesNotRemoveNewerEntry()
        {
            RunLateValidationResponseScenario(lateNotModified: false);
        }

        // Entry v1 is looked up and revalidated; while that validation is in flight, a no-cache request stores v2. The late
        // validation response (304 or a no-store 200) must act only on v1, which is no longer stored (#477).
        private static void RunLateValidationResponseScenario(bool lateNotModified)
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage();
                var clock = new ConcurrencyClock(ConcurrencyEpoch);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Now };
                var lateStarted = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseLate = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                var calls = 0;
                var transport = new MockTransport(Handler(async (req, ctx, ct) =>
                {
                    switch (Interlocked.Increment(ref calls))
                    {
                        case 1:
                            return ConcurrencyResponse(req, HttpStatusCode.OK, "one", "max-age=10", "\"v1\"");
                        case 2:
                            lateStarted.TrySetResult(null);
                            await releaseLate.Task.ConfigureAwait(false);
                            return lateNotModified
                                ? ConcurrencyResponse(req, HttpStatusCode.NotModified, string.Empty, "max-age=10", "\"v1\"")
                                : ConcurrencyResponse(req, HttpStatusCode.OK, "fresh", "no-store", "\"v3\"");
                        default:
                            return ConcurrencyResponse(req, HttpStatusCode.OK, "two", "max-age=10", "\"v2\"");
                    }
                }));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                const string baseKey = "GET " + ConcurrencyOrigin + "/v";

                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/v");
                await DrainConcurrencyAsync(middleware);

                clock.Advance(TimeSpan.FromSeconds(20));
                var lateValidation = SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/v");
                await WithConcurrencyTimeout(lateStarted.Task, "The validation request never reached the transport.");

                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/v", noCache: true);
                await DrainConcurrencyAsync(middleware);
                var newer = await storage.FindAsync(baseKey);
                Assert.IsNotNull(newer, "Setup: the newer response was not stored.");
                Assert.AreEqual("\"v2\"", newer.ETag);

                releaseLate.TrySetResult(null);
                await WithConcurrencyTimeout(lateValidation, "The late validation did not complete.");
                await DrainConcurrencyAsync(middleware);

                var stored = await storage.FindAsync(baseKey);
                Assert.IsNotNull(stored, "The late validation response removed the newer stored entry.");
                Assert.AreEqual("\"v2\"", stored.ETag, "The late 304 merged into the older entry over the newer one.");
                Assert.AreEqual("two", Encoding.UTF8.GetString(stored.Body.ToArray()));
                await middleware.DisposeAsync();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_StorageIsNeverCalledUnderAnInterceptorLock()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage();
                var clock = new ConcurrencyClock(ConcurrencyEpoch);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Now };
                storage.LockProbe = () => middleware.IsHoldingInterceptorLock;
                var transport = new MockTransport(Handler((req, ctx, ct) =>
                {
                    if (req.Method == HttpMethod.POST)
                        return Task.FromResult(ConcurrencyResponse(req, HttpStatusCode.OK, "posted", "no-store"));
                    if (req.Uri.AbsolutePath == "/u")
                        return Task.FromResult(ConcurrencyResponse(req, HttpStatusCode.OK, "unvalidated", "max-age=1"));
                    if (req.Headers.Get("If-None-Match") != null && req.Headers.Get("X-Want") != "modified")
                        return Task.FromResult(ConcurrencyResponse(req, HttpStatusCode.NotModified, string.Empty, "max-age=10", "\"v1\""));
                    return Task.FromResult(ConcurrencyResponse(req, HttpStatusCode.OK, "body", "max-age=10", "\"v1\""));
                }));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                // Store, 304 merge, 200 removal plus store, unsafe invalidation, removal of an unusable stale entry.
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/a");
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/u");
                await DrainConcurrencyAsync(middleware);
                clock.Advance(TimeSpan.FromSeconds(20));
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/a");
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/a", noCache: true, wantModified: true);
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/u");
                await DrainConcurrencyAsync(middleware);
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.POST, "/a");
                await DrainConcurrencyAsync(middleware);

                Assert.AreEqual(6, transport.RequestCount, "Setup: unexpected number of network requests.");
                Assert.Greater(storage.Calls, 0);
                Assert.AreEqual(0, storage.LockedCalls, "ICacheStorage was called while the interceptor held one of its locks.");
                await middleware.DisposeAsync();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_StorageBlockingInRemove_DoesNotStallOtherKeys()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage();
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                var transport = new MockTransport(Handler((req, ctx, ct) => Task.FromResult(req.Method == HttpMethod.POST
                    ? ConcurrencyResponse(req, HttpStatusCode.OK, "posted", "no-store")
                    : ConcurrencyResponse(req, HttpStatusCode.OK, "cached", "max-age=60"))));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/blocked");
                await DrainConcurrencyAsync(middleware);

                storage.BlockRemovePrefix = "GET " + ConcurrencyOrigin + "/blocked";
                Task post = null;
                Task other = null;
                bool otherCompletedWhileBlocked;
                try
                {
                    post = Task.Run(() => SendConcurrencyRequestAsync(pipeline, HttpMethod.POST, "/blocked"));
                    await WithConcurrencyTimeout(storage.RemoveBlocked, "The invalidation never reached RemoveAsync.");

                    other = Task.Run(async () =>
                    {
                        await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/other").ConfigureAwait(false);
                        _ = middleware.PendingMutationCount;
                    });
                    otherCompletedWhileBlocked = ReferenceEquals(
                        await Task.WhenAny(other, Task.Delay(ConcurrencyTimeout)),
                        other);
                }
                finally
                {
                    storage.ReleaseBlockedRemove();
                }

                await WithConcurrencyTimeout(post, "The POST did not complete.");
                await WithConcurrencyTimeout(other, "The other GET did not complete.");
                Assert.IsTrue(
                    otherCompletedWhileBlocked,
                    "A storage call blocking synchronously for one key stalled a request for another key (#493).");
                await DrainConcurrencyAsync(middleware);
                await middleware.DisposeAsync();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_Dispose_DisposesOwnedStorageOnlyAfterInFlightStore()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage { HoldSetPrefix = "GET " + ConcurrencyOrigin + "/held" };
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage }, ownsStorage: true);
                var transport = new MockTransport(Handler((req, ctx, ct) =>
                    Task.FromResult(ConcurrencyResponse(req, HttpStatusCode.OK, "held", "max-age=60"))));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/held");
                await WithConcurrencyTimeout(storage.HeldSetStarted, "The store never reached SetAsync.");

                middleware.Dispose();
                Assert.IsFalse(storage.IsDisposed, "Owned storage was disposed while a store was still writing to it.");

                storage.ReleaseHeldSet();
                await WaitUntilAsync(
                    () => Task.FromResult(storage.IsDisposed),
                    ConcurrencyTimeout,
                    "Owned storage was not disposed after the background store finished.");
                Assert.AreEqual(0, storage.CallsAfterDispose, "A background store reached the disposed storage.");
                Assert.AreEqual(0, middleware.BackgroundWorkCount);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_DisposeAsync_WaitsForInFlightStoreBeforeDisposingOwnedStorage()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage { HoldSetPrefix = "GET " + ConcurrencyOrigin + "/held" };
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage }, ownsStorage: true);
                var transport = new MockTransport(Handler((req, ctx, ct) =>
                    Task.FromResult(ConcurrencyResponse(req, HttpStatusCode.OK, "held", "max-age=60"))));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/held");
                await WithConcurrencyTimeout(storage.HeldSetStarted, "The store never reached SetAsync.");

                var disposing = middleware.DisposeAsync().AsTask();
                Assert.IsFalse(disposing.IsCompleted, "DisposeAsync completed while a store was still in flight.");
                Assert.IsFalse(storage.IsDisposed, "Owned storage was disposed while a store was still writing to it.");

                storage.ReleaseHeldSet();
                await WithConcurrencyTimeout(disposing, "DisposeAsync did not complete after the store finished.");
                Assert.IsTrue(storage.IsDisposed, "Owned storage was not disposed.");
                Assert.AreEqual(0, storage.CallsAfterDispose, "A background store reached the disposed storage.");
                Assert.IsTrue(middleware.DisposeAsync().AsTask().IsCompleted, "A repeated DisposeAsync did not return the completed dispose.");
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Concurrency_DisposeAsync_DisposesOwnedStorageWhenDrainBoundElapses()
        {
            Task.Run(async () =>
            {
                var storage = new ConcurrencyProbeStorage { HoldSetPrefix = "GET " + ConcurrencyOrigin + "/held" };
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage }, ownsStorage: true)
                {
                    DisposeDrainTimeout = TimeSpan.FromMilliseconds(50)
                };
                var transport = new MockTransport(Handler((req, ctx, ct) =>
                    Task.FromResult(ConcurrencyResponse(req, HttpStatusCode.OK, "held", "max-age=60"))));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                await SendConcurrencyRequestAsync(pipeline, HttpMethod.GET, "/held");
                await WithConcurrencyTimeout(storage.HeldSetStarted, "The store never reached SetAsync.");

                try
                {
                    await WithConcurrencyTimeout(
                        middleware.DisposeAsync().AsTask(),
                        "DisposeAsync waited past its bound for a store that never finishes.");
                    Assert.IsTrue(storage.IsDisposed, "Owned storage was not disposed once the bound elapsed.");
                }
                finally
                {
                    storage.ReleaseHeldSet();
                }
            }).GetAwaiter().GetResult();
        }

        private static Func<UHttpRequest, RequestContext, CancellationToken, Task<UHttpResponse>> Handler(
            Func<UHttpRequest, RequestContext, CancellationToken, Task<UHttpResponse>> handler)
        {
            return handler;
        }

        private static UHttpResponse ConcurrencyResponse(
            UHttpRequest request,
            HttpStatusCode status,
            string body,
            string cacheControl,
            string etag = null)
        {
            var headers = new HttpHeaders();
            headers.Set("Cache-Control", cacheControl);
            if (etag != null)
                headers.Set("ETag", etag);
            return new UHttpResponse(status, headers, Encoding.UTF8.GetBytes(body), TimeSpan.Zero, request);
        }

        private static async Task SendConcurrencyRequestAsync(
            TestInterceptorPipeline pipeline,
            HttpMethod method,
            string path,
            bool noCache = false,
            bool wantModified = false)
        {
            var request = new UHttpRequest(method, new Uri(ConcurrencyOrigin + path));
            if (noCache)
                request.Headers.Set("Cache-Control", "no-cache");
            if (wantModified)
                request.Headers.Set("X-Want", "modified");
            using (var response = await pipeline.ExecuteAsync(request, new RequestContext(request)).ConfigureAwait(false))
            {
                Assert.IsNotNull(response);
            }
        }

        private static Task DrainConcurrencyAsync(CacheInterceptor middleware)
        {
            return WaitUntilAsync(
                () => Task.FromResult(middleware.PendingMutationCount == 0 && middleware.BackgroundWorkCount == 0),
                ConcurrencyTimeout,
                "Background cache work did not drain.");
        }

        private static async Task WithConcurrencyTimeout(Task task, string failureMessage)
        {
            if (!ReferenceEquals(await Task.WhenAny(task, Task.Delay(ConcurrencyTimeout)).ConfigureAwait(false), task))
                Assert.Fail(failureMessage);

            await task.ConfigureAwait(false);
        }

        private sealed class ConcurrencyClock
        {
            private long _ticks;

            internal ConcurrencyClock(DateTime start)
            {
                _ticks = start.Ticks;
            }

            internal DateTime Now()
            {
                return new DateTime(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
            }

            internal void Advance(TimeSpan by)
            {
                Interlocked.Add(ref _ticks, by.Ticks);
            }
        }

        private sealed class ConcurrencyRecordingHandler : IHttpHandler
        {
            internal UHttpRequest DisposeOnResponseStart;
            internal bool ThrowOnResponseStart;
            internal int StatusCode;

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                StatusCode = statusCode;
                if (body != null)
                    await body.DisposeAsync().ConfigureAwait(false);
                DisposeOnResponseStart?.Dispose();
                if (ThrowOnResponseStart)
                    throw new InvalidOperationException("handler failed");
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Assert.Fail("Unexpected error: " + error);
            }
        }

        // MemoryCacheStorage plus probes: records calls made under an interceptor lock, holds the first SetAsync of a
        // prefix, blocks RemoveAsync of a prefix synchronously, and counts calls that reach it after Dispose.
        private sealed class ConcurrencyProbeStorage : ICacheStorage, IDisposable
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage(maxEntries: 1000);
            private readonly ConcurrentDictionary<string, byte> _keys = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            private readonly TaskCompletionSource<object> _heldSetStarted =
                new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<object> _releaseHeldSet =
                new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<object> _removeBlocked =
                new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly ManualResetEventSlim _releaseBlockedRemove = new ManualResetEventSlim(false);
            private int _heldSetClaimed;
            private int _calls;
            private int _lockedCalls;
            private int _callsAfterDispose;
            private int _disposed;

            internal Func<bool> LockProbe;
            internal string HoldSetPrefix;
            internal string BlockRemovePrefix;

            internal int Calls => Volatile.Read(ref _calls);
            internal int LockedCalls => Volatile.Read(ref _lockedCalls);
            internal int CallsAfterDispose => Volatile.Read(ref _callsAfterDispose);
            internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;
            internal Task HeldSetStarted => _heldSetStarted.Task;
            internal Task RemoveBlocked => _removeBlocked.Task;

            internal async Task<CacheEntry> FindAsync(string baseKey)
            {
                foreach (var key in _keys.Keys)
                {
                    if (key.StartsWith(baseKey + "|", StringComparison.Ordinal) && !CacheInterceptor.IsVariantRecordKey(key))
                        return await _inner.GetAsync(key).ConfigureAwait(false);
                }

                return null;
            }

            internal void ReleaseHeldSet()
            {
                _releaseHeldSet.TrySetResult(null);
            }

            internal void ReleaseBlockedRemove()
            {
                _releaseBlockedRemove.Set();
            }

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
            {
                Enter();
                return _inner.GetAsync(key, cancellationToken);
            }

            public async Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
            {
                Enter();
                var prefix = HoldSetPrefix;
                if (prefix != null
                    && key.StartsWith(prefix, StringComparison.Ordinal)
                    && !CacheInterceptor.IsVariantRecordKey(key)
                    && Interlocked.CompareExchange(ref _heldSetClaimed, 1, 0) == 0)
                {
                    _heldSetStarted.TrySetResult(null);
                    await _releaseHeldSet.Task.ConfigureAwait(false);
                    ThrowIfDisposed();
                }

                await _inner.SetAsync(key, entry, cancellationToken).ConfigureAwait(false);
                _keys[key] = 0;
            }

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                Enter();
                var prefix = BlockRemovePrefix;
                if (prefix != null && key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    // Blocks the calling thread, as a synchronous storage implementation would.
                    _removeBlocked.TrySetResult(null);
                    _releaseBlockedRemove.Wait(ConcurrencyTimeout + ConcurrencyTimeout);
                }

                _keys.TryRemove(key, out _);
                return _inner.RemoveAsync(key, cancellationToken);
            }

            public Task ClearAsync(CancellationToken cancellationToken = default)
            {
                Enter();
                _keys.Clear();
                return _inner.ClearAsync(cancellationToken);
            }

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
            {
                Enter();
                return _inner.GetCountAsync(cancellationToken);
            }

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
            {
                Enter();
                return _inner.GetSizeAsync(cancellationToken);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                _releaseHeldSet.TrySetResult(null);
                _releaseBlockedRemove.Set();
                _inner.Dispose();
            }

            private void Enter()
            {
                Interlocked.Increment(ref _calls);
                var probe = LockProbe;
                if (probe != null && probe())
                    Interlocked.Increment(ref _lockedCalls);
                ThrowIfDisposed();
            }

            private void ThrowIfDisposed()
            {
                if (Volatile.Read(ref _disposed) == 0)
                    return;

                Interlocked.Increment(ref _callsAfterDispose);
                throw new ObjectDisposedException(nameof(ConcurrencyProbeStorage));
            }
        }
    }
}
