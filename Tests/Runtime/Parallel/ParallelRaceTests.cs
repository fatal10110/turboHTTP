using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Parallel;
using TurboHTTP.Tests.Transport;

namespace TurboHTTP.Tests.ParallelRequests
{
    /// <summary><c>RaceAsync</c> (#119): the winner, the losers' cancel and disposal, total failure, caller cancel.</summary>
    [TestFixture]
    public class ParallelRaceTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        [Test]
        public void FirstResponseWins_AndTheOthersAreCancelled()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                var race = server.Client.RaceAsync(server.Get("a", "b", "c"));
                await Task.WhenAll(server.Started("a"), server.Started("b"), server.Started("c"));

                // An earlier failure does not end the race, and a 5xx response wins it.
                server.Fail("a");
                server.Respond("b", HttpStatusCode.ServiceUnavailable);

                using var response = await race;
                Assert.AreEqual("b", response.GetBodyAsString());
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.IsTrue(server.CancelSeen("c").IsCompleted, "c was told to stop before the call returned");
            }, Bound);
        }

        [Test]
        public void ResponseThatArrivesAfterTheWinner_IsAwaitedAndDisposed()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer(ignoreCancellation: true);
                var requests = server.Get("a", "b");
                var race = server.Client.RaceAsync(requests);
                await Task.WhenAll(server.Started("a"), server.Started("b"));

                server.Respond("b");
                await server.CancelSeen("a");
                Assert.IsFalse(race.IsCompleted, "a is still in flight");
                server.Respond("a");

                using var response = await race;
                Assert.AreEqual("b", response.GetBodyAsString());
                await server.AssertReleasedAsync(requests[0]);
            }, Bound);
        }

        [Test]
        public void LoserThatFailsAfterTheWinner_LeavesNoUnobservedException()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer(ignoreCancellation: true);
                using var probe = new UnobservedTaskProbe();
                var race = server.Client.RaceAsync(server.Get("a", "b"));
                await Task.WhenAll(server.Started("a"), server.Started("b"));

                server.Respond("a");
                await server.CancelSeen("b");
                var late = server.Fail("b");
                (await race).Dispose();

                probe.CollectWithControl();
                if (!probe.ControlReported)
                {
                    TestRequirements.IgnoreEnvironment("This runtime did not report a known unobserved faulted task.");
                    return;
                }

                Assert.IsFalse(probe.WasReported(late));
            }, Bound);
        }

        [Test]
        public void EveryRequestFails_ThrowsAllErrorsInInputOrder()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                var race = server.Client.RaceAsync(server.Get("a", "b"));
                await Task.WhenAll(server.Started("a"), server.Started("b"));
                var second = server.Fail("b");
                var first = server.Fail("a");

                var error = AssertAsync.ThrowsAsync<AggregateException>(() => race);
                CollectionAssert.AreEqual(new Exception[] { first, second }, error.InnerExceptions);
            }, Bound);
        }

        [Test]
        public void CallerCancel_IsACancel_AlsoAfterAFailure()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                using var cts = new CancellationTokenSource();
                server.Fail("a");
                var race = server.Client.RaceAsync(server.Get("a", "b"), cts.Token);
                await server.Started("b");

                cts.Cancel();

                var error = AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => race);
                Assert.AreEqual(cts.Token, error.CancellationToken);
            }, Bound);
        }

        [Test]
        public void CallerCancelAfterTheWinner_KeepsTheWinner()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer(ignoreCancellation: true);
                using var cts = new CancellationTokenSource();
                var race = server.Client.RaceAsync(server.Get("a", "b"), cts.Token);
                await Task.WhenAll(server.Started("a"), server.Started("b"));
                server.Respond("a");
                await server.CancelSeen("b");

                cts.Cancel();
                server.Respond("b");

                using var response = await race;
                Assert.AreEqual("a", response.GetBodyAsString());
            }, Bound);
        }

        [Test]
        public void CancelCallbackThatThrows_DoesNotLoseTheWinner()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                server.OnSend = (name, token) => token.Register(() => throw new InvalidOperationException("callback"));
                var race = server.Client.RaceAsync(server.Get("a", "b"));
                await Task.WhenAll(server.Started("a"), server.Started("b"));

                server.Respond("a");

                using var response = await race;
                Assert.AreEqual("a", response.GetBodyAsString());
            }, Bound);
        }
    }
}
