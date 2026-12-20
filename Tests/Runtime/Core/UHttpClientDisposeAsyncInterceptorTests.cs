using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1483: <see cref="UHttpClient.DisposeAsync"/> awaits <see cref="IAsyncDisposable.DisposeAsync"/> of the
    /// owned interceptors (and an owned transport) instead of disposing them synchronously;
    /// <see cref="UHttpClient.Dispose"/> stays synchronous.
    /// </summary>
    [TestFixture]
    public class UHttpClientDisposeAsyncInterceptorTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Test]
        public void DisposeAsync_WaitsForAsyncDisposableInterceptor()
        {
            AssertAsync.Run(async () =>
            {
                var interceptor = new GatedAsyncDisposableInterceptor("only");
                var client = CreateClient(interceptor);

                var dispose = client.DisposeAsync().AsTask();
                await TestHelpers.AssertCompletesWithinAsync(
                    interceptor.DisposeAsyncEntered.Task, Bound, "the interceptor's DisposeAsync was not called");

                Assert.IsFalse(dispose.IsCompleted, "DisposeAsync completed before the interceptor's DisposeAsync did");

                interceptor.ReleaseDispose();
                await TestHelpers.AssertCompletesWithinAsync(dispose, Bound, "DisposeAsync did not complete");

                Assert.AreEqual(1, interceptor.AsyncDisposeCount);
                Assert.AreEqual(0, interceptor.SyncDisposeCount, "an IAsyncDisposable interceptor is not disposed twice");
            });
        }

        [Test]
        public void DisposeAsync_AwaitsEachInterceptor_LastToFirst()
        {
            AssertAsync.Run(async () =>
            {
                var first = new GatedAsyncDisposableInterceptor("first");
                var last = new GatedAsyncDisposableInterceptor("last");
                var client = CreateClient(first, last);

                var dispose = client.DisposeAsync().AsTask();
                await TestHelpers.AssertCompletesWithinAsync(last.DisposeAsyncEntered.Task, Bound, "last interceptor not disposed first");
                Assert.AreEqual(0, first.AsyncDisposeCount, "the next interceptor is disposed only after the previous one completed");

                last.ReleaseDispose();
                await TestHelpers.AssertCompletesWithinAsync(first.DisposeAsyncEntered.Task, Bound, "first interceptor not disposed");
                Assert.IsFalse(dispose.IsCompleted);

                first.ReleaseDispose();
                await TestHelpers.AssertCompletesWithinAsync(dispose, Bound, "DisposeAsync did not complete");
            });
        }

        [Test]
        public void DisposeAsync_FaultedAsyncDispose_IsLoggedAndDisposalContinues()
        {
            AssertAsync.Run(async () =>
            {
                var plain = new SyncOnlyInterceptor();
                var failing = new GatedAsyncDisposableInterceptor("failing") { FailDispose = true };
                var transport = new AsyncDisposableTransport();
                var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    DisposeTransport = true,
                    DisposeInterceptors = true,
                    Interceptors = new List<IHttpInterceptor> { plain, failing }
                });

                var dispose = client.DisposeAsync().AsTask();
                await TestHelpers.AssertCompletesWithinAsync(failing.DisposeAsyncEntered.Task, Bound, "failing interceptor not disposed");
                failing.ReleaseDispose();

                await TestHelpers.AssertCompletesWithinAsync(dispose, Bound, "a faulted DisposeAsync must not fail the client's disposal");
                Assert.AreEqual(1, plain.DisposeCount, "an IDisposable-only interceptor falls back to Dispose");
                Assert.AreEqual(1, transport.AsyncDisposeCount, "the owned transport is still disposed, through DisposeAsync");
                Assert.AreEqual(0, transport.SyncDisposeCount);
            });
        }

        [Test]
        public void DisposeAsync_WaitsForAsyncDisposableOwnedTransport_AfterInterceptors()
        {
            AssertAsync.Run(async () =>
            {
                var interceptor = new GatedAsyncDisposableInterceptor("only");
                var transport = new AsyncDisposableTransport { Gated = true };
                var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    DisposeTransport = true,
                    DisposeInterceptors = true,
                    Interceptors = new List<IHttpInterceptor> { interceptor }
                });

                var dispose = client.DisposeAsync().AsTask();
                await TestHelpers.AssertCompletesWithinAsync(interceptor.DisposeAsyncEntered.Task, Bound, "interceptor not disposed");
                Assert.AreEqual(0, transport.AsyncDisposeCount, "the transport is disposed after the interceptors");

                interceptor.ReleaseDispose();
                await TestHelpers.AssertCompletesWithinAsync(transport.DisposeAsyncEntered.Task, Bound, "transport DisposeAsync not called");
                Assert.IsFalse(dispose.IsCompleted, "DisposeAsync completed before the transport's DisposeAsync did");

                transport.ReleaseDispose();
                await TestHelpers.AssertCompletesWithinAsync(dispose, Bound, "DisposeAsync did not complete");
                Assert.AreEqual(0, transport.SyncDisposeCount);
            });
        }

        [Test]
        public void Dispose_StaysSynchronous_AndUsesDispose()
        {
            var interceptor = new GatedAsyncDisposableInterceptor("only");
            var transport = new AsyncDisposableTransport { Gated = true };
            var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true,
                DisposeInterceptors = true,
                Interceptors = new List<IHttpInterceptor> { interceptor }
            });

            // The gates are never opened: a Dispose that awaited DisposeAsync could not return.
            client.Dispose();

            Assert.AreEqual(1, interceptor.SyncDisposeCount);
            Assert.AreEqual(0, interceptor.AsyncDisposeCount);
            Assert.AreEqual(1, transport.SyncDisposeCount);
            Assert.AreEqual(0, transport.AsyncDisposeCount);
        }

        private static UHttpClient CreateClient(params IHttpInterceptor[] interceptors)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
                DisposeInterceptors = true,
                Interceptors = new List<IHttpInterceptor>(interceptors)
            });
        }

        private static TaskCompletionSource<bool> NewSource()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class GatedAsyncDisposableInterceptor : IHttpInterceptor, IAsyncDisposable, IDisposable
        {
            private readonly TaskCompletionSource<bool> _releaseDispose = NewSource();
            private int _asyncDisposeCount;
            private int _syncDisposeCount;

            public GatedAsyncDisposableInterceptor(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public bool FailDispose { get; set; }
            public TaskCompletionSource<bool> DisposeAsyncEntered { get; } = NewSource();
            public int AsyncDisposeCount => Volatile.Read(ref _asyncDisposeCount);
            public int SyncDisposeCount => Volatile.Read(ref _syncDisposeCount);

            public void ReleaseDispose() => _releaseDispose.TrySetResult(true);

            public DispatchFunc Wrap(DispatchFunc next) => next;

            public async ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _asyncDisposeCount);
                DisposeAsyncEntered.TrySetResult(true);
                await _releaseDispose.Task.ConfigureAwait(false);
                if (FailDispose)
                    throw new InvalidOperationException(Name + " async dispose failed");
            }

            public void Dispose()
            {
                Interlocked.Increment(ref _syncDisposeCount);
            }
        }

        private sealed class SyncOnlyInterceptor : IHttpInterceptor, IDisposable
        {
            private int _disposeCount;

            public int DisposeCount => Volatile.Read(ref _disposeCount);

            public DispatchFunc Wrap(DispatchFunc next) => next;

            public void Dispose()
            {
                Interlocked.Increment(ref _disposeCount);
            }
        }

        private sealed class AsyncDisposableTransport : IHttpTransport, IAsyncDisposable
        {
            private readonly MockTransport _inner = new MockTransport();
            private readonly TaskCompletionSource<bool> _releaseDispose = NewSource();
            private int _asyncDisposeCount;
            private int _syncDisposeCount;

            public bool Gated { get; set; }
            public TaskCompletionSource<bool> DisposeAsyncEntered { get; } = NewSource();
            public int AsyncDisposeCount => Volatile.Read(ref _asyncDisposeCount);
            public int SyncDisposeCount => Volatile.Read(ref _syncDisposeCount);

            public void ReleaseDispose() => _releaseDispose.TrySetResult(true);

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                return _inner.DispatchAsync(request, handler, context, cancellationToken);
            }

            public async ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _asyncDisposeCount);
                DisposeAsyncEntered.TrySetResult(true);
                if (Gated)
                    await _releaseDispose.Task.ConfigureAwait(false);
                _inner.Dispose();
            }

            public void Dispose()
            {
                Interlocked.Increment(ref _syncDisposeCount);
                _inner.Dispose();
            }
        }
    }
}
