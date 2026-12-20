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
    /// <see cref="AdaptiveInterceptor"/> sends a copy with the adapted timeout. The copy is on
    /// <see cref="RequestContext.Request"/> only while it is dispatched: the caller's request is put
    /// back once next() has finished on every path, and the copy is disposed when next() faults or is
    /// cancelled, also asynchronously (architecture.md "Request mutation", #980).
    /// </summary>
    [TestFixture]
    public class AdaptiveInterceptorRequestRestoreTests
    {
        private static readonly TimeSpan BaseTimeout = TimeSpan.FromSeconds(10);

        [Test]
        public void AsynchronousFault_RestoresOriginal_AndDisposesCopy()
        {
            Task.Run(async () =>
            {
                var run = Start(out var request, out var context, out var gate);
                using (request)
                {
                    gate.SetException(new IOException("connection reset"));

                    await TestHelpers.AssertThrowsAsync<IOException>(async () => await run.Dispatch);

                    AssertRestoredAndCopyDisposed(request, context, run);
                }
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void AsynchronousCancellation_RestoresOriginal_AndDisposesCopy()
        {
            Task.Run(async () =>
            {
                var run = Start(out var request, out var context, out var gate);
                using (request)
                {
                    gate.SetCanceled();

                    await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () => await run.Dispatch);

                    AssertRestoredAndCopyDisposed(request, context, run);
                }
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Success_RestoresOriginal()
        {
            Task.Run(async () =>
            {
                var run = Start(out var request, out var context, out var gate);
                using (request)
                {
                    gate.SetResult(true);

                    await run.Dispatch;

                    Assert.AreSame(request, context.Request, "the caller's request is back on the context");
                    Assert.DoesNotThrow(() => request.ThrowIfDisposed());
                    // A response may reference the copy it was sent with, so success leaves it to that
                    // response; it shares the caller's body and owns none.
                    Assert.DoesNotThrow(() => run.Sent.ThrowIfDisposed());
                }
            }).GetAwaiter().GetResult();
        }

        // Dispatches a request on a poor network (the timeout is lengthened, so a copy is sent) to a
        // next() that stays pending until the test completes the gate.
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
                return pending.Task;
            })(request, new NullHandler(), context, CancellationToken.None);

            Assert.IsFalse(dispatch.IsCompleted, "next() must still be pending: the failure under test is asynchronous");
            Assert.AreNotSame(request, run.Sent, "a lengthened timeout is sent on a copy");
            Assert.Greater(run.Sent.Timeout, BaseTimeout);
            Assert.AreSame(run.Sent, run.OnContextDuringDispatch, "the copy is on the context while it is dispatched");
            run.Dispatch = dispatch;
            return run;
        }

        private static void AssertRestoredAndCopyDisposed(UHttpRequest request, RequestContext context, Run run)
        {
            Assert.AreSame(request, context.Request, "the caller's request is back on the context");
            Assert.Throws<ObjectDisposedException>(() => run.Sent.ThrowIfDisposed(), "the copy is disposed");
            Assert.DoesNotThrow(() => request.ThrowIfDisposed(), "the caller's request stays the caller's");
        }

        private sealed class Run
        {
            public UHttpRequest Sent;
            public UHttpRequest OnContextDuringDispatch;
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
