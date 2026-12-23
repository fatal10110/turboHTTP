using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// <see cref="AdaptiveInterceptor"/> sends the caller's request itself (#979). The adapted timeout is on the
    /// context only while the request is dispatched: it is gone once next() has finished on every path, also
    /// asynchronously, and the caller's request is neither changed nor disposed (#980).
    /// </summary>
    [TestFixture]
    public class AdaptiveInterceptorRequestRestoreTests
    {
        private static readonly TimeSpan BaseTimeout = TimeSpan.FromSeconds(10);

        [Test]
        public void AsynchronousFault_RestoresTimeout_AndKeepsRequest()
        {
            AssertAsync.Run(async () =>
            {
                var run = Start(out var request, out var context, out var gate);
                using (request)
                {
                    gate.SetException(new IOException("connection reset"));

                    await TestHelpers.AssertThrowsAsync<IOException>(async () => await run.Dispatch);

                    AssertRestored(request, context);
                }
            });
        }

        [Test]
        public void AsynchronousCancellation_RestoresTimeout_AndKeepsRequest()
        {
            AssertAsync.Run(async () =>
            {
                var run = Start(out var request, out var context, out var gate);
                using (request)
                {
                    gate.SetCanceled();

                    await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () => await run.Dispatch);

                    AssertRestored(request, context);
                }
            });
        }

        [Test]
        public void Success_RestoresTimeout_AndKeepsRequest()
        {
            AssertAsync.Run(async () =>
            {
                var run = Start(out var request, out var context, out var gate);
                using (request)
                {
                    gate.SetResult(true);

                    await run.Dispatch;

                    AssertRestored(request, context);
                }
            });
        }

        // Dispatches a request on a poor network (the timeout is lengthened) to a next() that stays pending until
        // the test completes the gate.
        private static Run Start(out UHttpRequest request, out RequestContext context, out TaskCompletionSource<bool> gate)
        {
            var detector = new NetworkQualityDetector();
            for (int i = 0; i < 16; i++)
            {
                detector.AddSample(new NetworkQualitySample(
                    latencyMs: 2000,
                    totalDurationMs: 2000,
                    wasTimeout: true,
                    wasTransportFailure: true,
                    bytesTransferred: 0,
                    wasSuccess: false));
            }

            var interceptor = new AdaptiveInterceptor(
                new AdaptivePolicy { Enable = true, MinTimeout = TimeSpan.FromSeconds(1), MaxTimeout = TimeSpan.FromSeconds(20) },
                detector);

            request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/adaptive"), timeout: BaseTimeout);
            context = new RequestContext(request);
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            gate = pending;

            var run = new Run();
            var dispatch = interceptor.Wrap((req, handler, ctx, ct) =>
            {
                run.Sent = req;
                run.OnContextDuringDispatch = ctx.Request;
                run.SentTimeout = ctx.GetEffectiveTimeout(req);
                return pending.Task;
            })(request, new NullHandler(), context, CancellationToken.None);

            Assert.IsFalse(dispatch.IsCompleted, "next() must still be pending: the failure under test is asynchronous");
            Assert.AreSame(request, run.Sent, "a lengthened timeout needs no copy");
            Assert.AreSame(request, run.OnContextDuringDispatch);
            Assert.AreEqual(TimeSpan.FromSeconds(20), run.SentTimeout);
            run.Dispatch = dispatch;
            return run;
        }

        private static void AssertRestored(UHttpRequest request, RequestContext context)
        {
            Assert.AreSame(request, context.Request, "the caller's request is on the context");
            Assert.AreEqual(BaseTimeout, request.Timeout, "the caller's request is not changed");
            Assert.AreEqual(BaseTimeout, context.GetEffectiveTimeout(request), "the adapted timeout is gone");
            Assert.DoesNotThrow(() => request.ThrowIfDisposed(), "the caller's request stays the caller's");
        }

        private sealed class Run
        {
            public UHttpRequest Sent;
            public UHttpRequest OnContextDuringDispatch;
            public TimeSpan SentTimeout;
            public Task Dispatch;
        }

        private sealed class NullHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
