using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Parallel;

namespace TurboHTTP.Tests.ParallelRequests
{
    /// <summary><c>AllOrNoneAsync</c> (#119): full success, fail fast, disposal, caller cancel.</summary>
    [TestFixture]
    public class ParallelAllOrNoneTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        [Test]
        public void EveryRequestSucceeds_ReturnsResponsesInInputOrder()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                var all = server.Client.AllOrNoneAsync(server.Get("a", "b"));
                await Task.WhenAll(server.Started("a"), server.Started("b"));
                server.Respond("b", HttpStatusCode.NotFound);
                server.Respond("a");

                var responses = await all;
                Assert.AreEqual(2, responses.Length);
                Assert.AreEqual("a", responses[0].GetBodyAsString());
                Assert.AreEqual("b", responses[1].GetBodyAsString());
                Assert.AreEqual(HttpStatusCode.NotFound, responses[1].StatusCode, "a 4xx is a response");
                foreach (var response in responses)
                    response.Dispose();
            }, Bound);
        }

        [Test]
        public void FirstFailure_CancelsTheOthers_AndDisposesReceivedResponses()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                server.Respond("a");
                var all = server.Client.AllOrNoneAsync(server.Get("a", "b", "c"));
                await Task.WhenAll(server.Started("a"), server.Started("b"), server.Started("c"));

                var failure = server.Fail("c");

                var error = AssertAsync.ThrowsAsync<AggregateException>(() => all);
                CollectionAssert.AreEqual(
                    new Exception[] { failure }, error.InnerExceptions, "b only reports the cancel");
                Assert.IsTrue(server.CancelSeen("b").IsCompleted);
            }, Bound);
        }

        [Test]
        public void OutcomesAfterTheFirstFailure_AreAwaited_CollectedAndDisposed()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer(ignoreCancellation: true);
                var requests = server.Get("a", "b", "c");
                var all = server.Client.AllOrNoneAsync(requests);
                await Task.WhenAll(server.Started("a"), server.Started("b"), server.Started("c"));

                var first = server.Fail("c");
                await server.CancelSeen("a");
                Assert.IsFalse(all.IsCompleted, "a and b are still in flight");
                server.Respond("a");
                var later = server.Fail("b");

                var error = AssertAsync.ThrowsAsync<AggregateException>(() => all);
                CollectionAssert.AreEqual(new Exception[] { first, later }, error.InnerExceptions);
                foreach (var request in requests)
                    await server.AssertReleasedAsync(request);
            }, Bound);
        }

        [Test]
        public void SiblingCancellation_IsLeftOut_UnlessItsTypeSaysMore()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer(ignoreCancellation: true);
                var all = server.Client.AllOrNoneAsync(server.Get("a", "b", "c", "d"));
                await Task.WhenAll(
                    server.Started("a"), server.Started("b"), server.Started("c"), server.Started("d"));

                var first = server.Fail("a");
                await server.CancelSeen("b");
                var queued = new QueuedForReplayException();
                server.Fail("b", queued);
                server.Fail("c", new OperationCanceledException());
                server.Fail("d", new TaskCanceledException());

                var error = AssertAsync.ThrowsAsync<AggregateException>(() => all);
                CollectionAssert.AreEqual(new Exception[] { first, queued }, error.InnerExceptions);
            }, Bound);
        }

        [Test]
        public void CallerCancel_IsACancel_AndDisposesReceivedResponses()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                using var cts = new CancellationTokenSource();
                server.Respond("a");
                var requests = server.Get("a", "b");
                var all = server.Client.AllOrNoneAsync(requests, cts.Token);
                await server.Started("b");

                cts.Cancel();

                var error = AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => all);
                Assert.AreEqual(cts.Token, error.CancellationToken);
                await server.AssertReleasedAsync(requests[0]);
            }, Bound);
        }

        [Test]
        public void CancellationTheCallerDidNotCause_IsAFailure()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                server.Fail("a", new OperationCanceledException("not the caller's"));

                var error = AssertAsync.ThrowsAsync<AggregateException>(
                    () => server.Client.AllOrNoneAsync(new[] { server.Get("a") }));
                Assert.IsInstanceOf<OperationCanceledException>(error.InnerException);
                await Task.CompletedTask;
            }, Bound);
        }

        // Like BackgroundRequestQueuedException: a cancellation the caller has to know about.
        private sealed class QueuedForReplayException : OperationCanceledException
        {
        }
    }
}
