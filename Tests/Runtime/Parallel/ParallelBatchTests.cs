using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Parallel;

namespace TurboHTTP.Tests.ParallelRequests
{
    /// <summary><c>BatchAsync</c> (#119): order, waiting, the local limit, cancel and ownership.</summary>
    [TestFixture]
    public class ParallelBatchTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        [Test]
        public void MixedOutcomes_AreReturnedInInputOrder_AfterEveryRequestEnded()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                var requests = server.Get("a", "b", "c");
                var batch = server.Client.BatchAsync(requests);
                await Task.WhenAll(server.Started("a"), server.Started("b"), server.Started("c"));

                // Out of order, and the failure does not end the call or stop the others.
                server.Respond("c", HttpStatusCode.InternalServerError);
                var failure = server.Fail("b");
                Assert.IsFalse(batch.IsCompleted, "a is still in flight");
                server.Respond("a");

                var results = await batch;
                Assert.AreEqual(3, results.Length);
                for (int i = 0; i < results.Length; i++)
                {
                    Assert.AreEqual(i, results[i].Index);
                    Assert.AreSame(requests[i], results[i].Request);
                }

                Assert.IsTrue(results[0].IsSuccess);
                Assert.IsNull(results[0].Error);
                Assert.AreEqual("a", results[0].Response.GetBodyAsString());

                Assert.IsFalse(results[1].IsSuccess);
                Assert.IsNull(results[1].Response);
                Assert.AreSame(failure, results[1].Error);

                Assert.IsTrue(results[2].IsSuccess, "a 5xx is a response");
                Assert.AreEqual(HttpStatusCode.InternalServerError, results[2].Response.StatusCode);

                results[0].Response.Dispose();
                results[2].Response.Dispose();
            }, Bound);
        }

        [Test]
        public void MaxConcurrency_StartsNoMoreThanTheLimit_InInputOrder()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                var names = new[] { "0", "1", "2", "3", "4" };
                var batch = server.Client.BatchAsync(server.Get(names), maxConcurrency: 2);

                for (int i = 0; i < names.Length; i++)
                {
                    await server.Started(names[i]);
                    Assert.AreEqual(Math.Min(names.Length, Math.Max(2, i + 1)), server.StartedCount);
                    if (i >= 1)
                        server.Respond(names[i - 1]);
                }

                server.Respond("4");
                foreach (var result in await batch)
                {
                    Assert.AreEqual(names[result.Index], result.Response.GetBodyAsString());
                    result.Response.Dispose();
                }

                Assert.AreEqual(2, server.PeakInFlight);
            }, Bound);
        }

        [Test]
        public void MaxConcurrency_FailedRequestGivesItsSlotBack()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                server.Fail("a");
                server.Respond("b");

                var results = await server.Client.BatchAsync(server.Get("a", "b"), maxConcurrency: 1);

                Assert.IsFalse(results[0].IsSuccess);
                Assert.IsTrue(results[1].IsSuccess);
                results[1].Response.Dispose();
            }, Bound);
        }

        [Test]
        public void CallerCancel_ThrowsCancellation_DisposesResponses_AndSendsNoWaitingRequest()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                using var cts = new CancellationTokenSource();
                server.Respond("a");
                var requests = server.Get("a", "b", "c", "d");
                var batch = server.Client.BatchAsync(requests, 2, cts.Token);
                await Task.WhenAll(server.Started("b"), server.Started("c"));

                cts.Cancel();

                var error = AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => batch);
                Assert.AreEqual(cts.Token, error.CancellationToken);
                Assert.AreEqual(3, server.StartedCount, "d was waiting for its turn");
                for (int i = 0; i < 3; i++)
                    await server.AssertReleasedAsync(requests[i]);
            }, Bound);
        }

        [Test]
        public void CallerCancel_ResponseThatArrivesAfterIt_IsDisposed()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer(ignoreCancellation: true);
                using var cts = new CancellationTokenSource();
                var requests = server.Get("a", "b");
                var batch = server.Client.BatchAsync(requests, 1, cts.Token);
                await server.Started("a");

                cts.Cancel();
                Assert.IsFalse(batch.IsCompleted, "a is still in flight");
                server.Respond("a");

                AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => batch);
                Assert.AreEqual(1, server.StartedCount);
                await server.AssertReleasedAsync(requests[0]);
            }, Bound);
        }

        [Test]
        public void CancelAfterEveryRequestHasItsResponse_KeepsTheResults()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer(ignoreCancellation: true);
                using var cts = new CancellationTokenSource();
                var batch = server.Client.BatchAsync(new[] { server.Get("a") }, cts.Token);
                await server.Started("a");
                cts.Cancel();
                server.Respond("a");

                var results = await batch;
                Assert.AreEqual("a", results[0].Response.GetBodyAsString());
                results[0].Response.Dispose();
            }, Bound);
        }

        [Test]
        public void ErrorsOfOtherTypes_AreWrapped()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                using var other = new ParallelTestServer();
                var foreignCancel = new OperationCanceledException("not the caller's");
                server.Fail("a", foreignCancel);

                var results = await server.Client.BatchAsync(new[] { server.Get("a"), other.Get("b") });

                Assert.AreEqual(UHttpErrorType.Cancelled, results[0].Error.HttpError.Type);
                Assert.IsInstanceOf<OperationCanceledException>(results[0].Error.InnerException);
                Assert.AreEqual(UHttpErrorType.Unknown, results[1].Error.HttpError.Type);
                Assert.IsInstanceOf<InvalidOperationException>(results[1].Error.InnerException);
            }, Bound);
        }

        [Test]
        public void StandaloneRequest_IsSentWithTheClientsPipeline_AndReportedAsTheCallersObject()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://parallel.test/a"));
                server.Respond("a");

                var results = await server.Client.BatchAsync(new[] { request });

                Assert.AreEqual(1, server.StartedCount);
                Assert.AreSame(request, results[0].Request);
                results[0].Response.Dispose();
            }, Bound);
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void MaxConcurrencyBelowOne_Throws(int maxConcurrency)
        {
            using var server = new ParallelTestServer();
            Assert.Throws<ArgumentOutOfRangeException>(
                () => { _ = server.Client.BatchAsync(server.Get("a", "b"), maxConcurrency); });
            Assert.AreEqual(0, server.StartedCount);
        }

        [Test]
        public void Requests_AreEnumeratedOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                int enumerations = 0;
                IEnumerable<UHttpRequest> Lazy()
                {
                    enumerations++;
                    yield return server.Get("a");
                    yield return server.Get("b");
                }

                server.Respond("a");
                server.Respond("b");
                foreach (var result in await server.Client.BatchAsync(Lazy(), maxConcurrency: 1))
                    result.Response.Dispose();

                Assert.AreEqual(1, enumerations);
            }, Bound);
        }
    }
}
