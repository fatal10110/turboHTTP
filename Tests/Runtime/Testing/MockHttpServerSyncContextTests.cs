using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1071: MockHttpServer.DispatchAsync resumes off the caller's SynchronizationContext, so a caller
    /// that blocks a single-threaded context (the Unity main thread) on the request task still gets its
    /// delayed or truly asynchronous mock response. The context here never runs a posted callback: before
    /// the fix the continuation after the delay or handler was posted to it and the task never completed.
    /// Each request starts on the test thread with the context installed (no Task.Run, which would hide
    /// the capture); the bounded wait only fails the test instead of hanging it.
    /// </summary>
    [TestFixture]
    public class MockHttpServerSyncContextTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Test]
        [Timeout(30000)]
        public void DispatchAsync_DelayedResponse_CompletesWhileTheStartingThreadBlocks()
        {
            var server = new MockHttpServer();
            server.When(HttpMethod.GET, "/delayed")
                .Respond(r => r.Status(HttpStatusCode.OK).Delay(TimeSpan.FromMilliseconds(10)));

            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/delayed"));
            var task = StartUnderBlockedContext(
                () => server.DispatchAsync(request, new RequestContext(request)).AsTask());

            AssertCompletesWithOk(task, request);
        }

        [Test]
        [Timeout(30000)]
        public void DispatchAsync_AsyncHandler_CompletesWhileTheStartingThreadBlocks()
        {
            var server = new MockHttpServer();
            server.When(HttpMethod.GET, "/async")
                .Respond(async ctx =>
                {
                    // Completes on the thread pool, as a real asynchronous handler does.
                    await Task.Delay(10).ConfigureAwait(false);
                    return new MockResponse { StatusCode = 200 };
                });

            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/async"));
            var task = StartUnderBlockedContext(
                () => server.DispatchAsync(request, new RequestContext(request)).AsTask());

            AssertCompletesWithOk(task, request);
        }

        [Test]
        [Timeout(30000)]
        public void ClientRequest_DelayedMockResponse_CompletesWhileTheStartingThreadBlocks()
        {
            var server = new MockHttpServer();
            server.When(HttpMethod.GET, "/client-delayed")
                .Respond(r => r.Status(HttpStatusCode.OK).Delay(TimeSpan.FromMilliseconds(10)));

            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = server.CreateTransport(),
                DisposeTransport = true
            });

            var task = StartUnderBlockedContext(
                () => client.Get("https://example.test/client-delayed").SendBufferedAsync().AsTask());

            AssertCompletesWithOk(task, request: null);
        }

        // Starts the request on this thread with the non-pumping context installed, then blocks this
        // thread on the task, as a main-thread caller blocking on a request would.
        private static Task<UHttpResponse> StartUnderBlockedContext(Func<Task<UHttpResponse>> start)
        {
            var prior = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new NonPumpingSynchronizationContext());
                var task = start();
                Assert.IsTrue(((IAsyncResult)task).AsyncWaitHandle.WaitOne(Bound),
                    "The mock response did not complete while the starting thread blocked: a continuation " +
                    "was posted to the caller's SynchronizationContext (#1071).");
                return task;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prior);
            }
        }

        private static void AssertCompletesWithOk(Task<UHttpResponse> completed, UHttpRequest request)
        {
            AssertAsync.Run(async () =>
            {
                using var response = await completed.ConfigureAwait(false);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            });
            request?.Dispose();
        }

        private sealed class NonPumpingSynchronizationContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state)
            {
                _ = d;
                _ = state;
            }

            public override void Send(SendOrPostCallback d, object state)
            {
                _ = d;
                _ = state;
            }
        }
    }
}
