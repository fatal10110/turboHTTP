using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Mobile;
using TurboHTTP.Unity;
using TurboHTTP.Unity.Mobile;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// The Unity module's loops that go on after a caught exception (#1324): every item is served once and in order,
    /// whichever of them throw.
    /// </summary>
    [TestFixture]
    public sealed class CatchLoopUnityTests
    {
        [Test]
        public void DispatcherDrain([Values("....", ".X", "X...", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var dispatcher = MainThreadDispatcher.Instance;
            var saved = MainThreadDispatcher.GetSettings();
            try
            {
                MainThreadDispatcher.Configure(new MainThreadDispatcherSettings
                {
                    MaxWorkTimeMs = 60_000,
                    AllowInlineExecutionOnMainThread = false
                });

                // Posted work has no task to carry its exception, so the drain loop itself catches it.
                for (int i = 0; i < trace.Count; i++)
                {
                    int index = i;
                    MainThreadDispatcher.PostInOrder(
                        (owner, callback, state) => trace.Visit(index),
                        (owner, state, failure) => trace.Record("refused " + index),
                        owner: null,
                        callback: null,
                        state: null);
                }

                trace.AssertVisited(string.Empty); // queued, not run inline
                ExpectLoggedExceptions(trace);
                trace.Run(dispatcher.DrainQueueWithinFrameBudget);

                trace.AssertVisited(trace.FirstToLast);
            }
            finally
            {
                MainThreadDispatcher.Configure(saved);
            }
        }

        // The loop calls a catching helper, like UHttpClient.
        [Test]
        public void WorkQueueFailAll([Values("....", ".X", "X...", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var queue = CreateQueue(trace);

            trace.Run(() => queue.FailAll(new OperationCanceledException("test end")));

            trace.AssertVisited(trace.FirstToLast);
        }

        [Test]
        public void WorkQueueDropUserWork([Values("....", ".X", "X...", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var queue = CreateQueue(trace);

            trace.Run(() => queue.DropUserWork(new OperationCanceledException("low memory"), trace.Count));

            trace.AssertVisited(trace.FirstToLast);
        }

        [Test]
        public void LifecycleReset([Values("....", ".X", "X...", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            _ = MainThreadDispatcher.Instance;
            var owner = new GameObject("turbohttp-catch-loop-owner");
            var bindings = new List<LifecycleCancellationBinding>();
            try
            {
                for (int i = 0; i < trace.Count; i++)
                {
                    int index = i;
                    var binding = LifecycleCancellation.Bind(owner);
                    bindings.Add(binding);
                    binding.Token.Register(() => trace.Visit(index));
                }

                ExpectLoggedExceptions(trace);
                trace.Run(LifecycleCancellation.ResetStaticState);

                trace.AssertVisited(trace.FirstToLast);
            }
            finally
            {
                foreach (var binding in bindings)
                    binding.Dispose();
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        // Two catches per iteration: releasing the deferred work ("key") and disposing the request ("body").
        [TestCase("....", false, false)]
        [TestCase(".X", true, false)]
        [TestCase(".X..", true, false)]
        [TestCase(".X", false, true)]
        [TestCase(".X..", false, true)]
        [TestCase("XX.X", true, true)]
        [TestCase("XXXX", true, true)]
        public void BackgroundReplayDispose(string items, bool keyThrows, bool bodyThrows)
        {
            var trace = new CatchLoopTrace(items);
            var bridge = new TracedBridge(trace, keyThrows);
            var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
            {
                Enable = true,
                QueueOnAppPause = true,
                MaxQueuedRequests = trace.Count
            }, bridge);

            AssertAsync.Run(async () =>
            {
                for (int i = 0; i < trace.Count; i++)
                {
                    using var request = CreatePost(trace, i, bodyThrows);
                    await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                        await TransportDispatchHelper.CollectResponseAsync(
                            interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                            request,
                            new RequestContext(request),
                            CancellationToken.None));
                }
            });
            Assert.AreEqual(trace.Count, interceptor.Queued);

            trace.Run(interceptor.Dispose);

            var expected = new List<string>();
            for (int i = 0; i < trace.Count; i++)
                expected.Add("key " + i + " body " + i);
            trace.AssertVisited(string.Join(" ", expected));
        }

        private static void ExpectLoggedExceptions(CatchLoopTrace trace)
        {
            for (int i = 0; i < trace.Count; i++)
            {
                if (trace.Throws(i))
                {
                    // A cancelled source wraps its callback's exception in an AggregateException.
                    LogAssert.Expect(LogType.Exception, new Regex("item " + i + " throws on purpose|AggregateException"));
                }
            }
        }

        private static MainThreadWorkQueue CreateQueue(CatchLoopTrace trace)
        {
            var queue = new MainThreadWorkQueue(new MainThreadDispatcherSettings());
            for (int i = 0; i < trace.Count; i++)
            {
                Assert.IsTrue(
                    queue.EnqueueAsync(new TracedWorkItem(trace, i), MainThreadDispatcherWorkKind.User, default)
                        .IsCompletedSuccessfully);
            }

            return queue;
        }

        private static UHttpRequest CreatePost(CatchLoopTrace trace, int index, bool throws)
        {
            return UHttpRequest.CreateDerived(
                HttpMethod.POST,
                new Uri("https://example.test/" + index),
                headers: null,
                new TracedBody(trace, index, throws, isClone: false),
                ownsContent: true,
                TimeSpan.FromSeconds(30),
                metadata: null)
                .WithNonIdempotentBackgroundReplay();
        }

        private sealed class TracedWorkItem : IMainThreadDispatchWorkItem
        {
            private readonly CatchLoopTrace _trace;
            private readonly int _index;

            public TracedWorkItem(CatchLoopTrace trace, int index)
            {
                _trace = trace;
                _index = index;
            }

            public void Execute() => _trace.Record("executed");

            public void Fail(Exception exception) => _trace.Visit(_index);
        }

        // Scopes expire at once, so every request is queued.
        private sealed class TracedBridge : IBackgroundExecutionBridge, IDeferredBackgroundWorkBridge
        {
            private readonly BackgroundExpiryUnqueuedFaultTests.ExpiredScopeBridge _scopes =
                new BackgroundExpiryUnqueuedFaultTests.ExpiredScopeBridge();
            private readonly CatchLoopTrace _trace;
            private readonly bool _throws;

            public TracedBridge(CatchLoopTrace trace, bool throws)
            {
                _trace = trace;
                _throws = throws;
            }

            public ValueTask<IBackgroundExecutionScope> AcquireAsync(
                RequestContext context,
                CancellationToken cancellationToken)
            {
                return _scopes.AcquireAsync(context, cancellationToken);
            }

            public bool TryEnqueueDeferredWork(string dedupeKey) => true;

            public bool TryMarkReplayComplete(string dedupeKey)
            {
                int index = IndexOf(dedupeKey);
                _trace.Record("key " + index);
                if (_throws && _trace.Throws(index))
                    throw new InvalidOperationException("bridge fails on purpose");
                return true;
            }

            private int IndexOf(string dedupeKey)
            {
                for (int i = 0; i < _trace.Count; i++)
                {
                    if (dedupeKey == BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(
                            HttpMethod.POST, new Uri("https://example.test/" + i)))
                        return i;
                }

                return -1;
            }
        }

        // The queue owns a detached clone; only the clone's disposal is recorded.
        private sealed class TracedBody : UHttpRequestBody
        {
            private readonly CatchLoopTrace _trace;
            private readonly int _index;
            private readonly bool _throws;
            private readonly bool _isClone;

            public TracedBody(CatchLoopTrace trace, int index, bool throws, bool isClone)
            {
                _trace = trace;
                _index = index;
                _throws = throws;
                _isClone = isClone;
            }

            public override bool IsEmpty => false;

            public override long? Length => 1;

            public override RequestBodyReplayability Replayability => RequestBodyReplayability.Replayable;

            public override bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            internal override ValueTask<RequestBodyReadSession> OpenReadSessionCoreAsync(CancellationToken ct)
            {
                throw new NotSupportedException("The traced body is never sent.");
            }

            internal override UHttpRequestBody CloneDetachedCore() => new TracedBody(_trace, _index, _throws, isClone: true);

            protected override void DisposeCore()
            {
                if (!_isClone)
                    return;

                _trace.Record("body " + _index);
                if (_throws && _trace.Throws(_index))
                    throw new InvalidOperationException("body fails on purpose");
            }
        }
    }
}
