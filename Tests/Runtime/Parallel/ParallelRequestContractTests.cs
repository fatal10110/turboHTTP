using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Parallel;

namespace TurboHTTP.Tests.ParallelRequests
{
    /// <summary>What every parallel helper does the same way (#119): argument checks, start, token lifetime.</summary>
    [TestFixture]
    public class ParallelRequestContractTests
    {
        private const string Batch = "Batch";
        private const string GatedBatch = "GatedBatch";
        private const string Race = "Race";
        private const string AllOrNone = "AllOrNone";

        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        private static async Task<UHttpResponse[]> SendAsync(
            string helper, UHttpClient client, IEnumerable<UHttpRequest> requests, CancellationToken token = default)
        {
            switch (helper)
            {
                case Batch:
                    return Array.ConvertAll(await client.BatchAsync(requests, token), r => r.Response);
                case GatedBatch:
                    return Array.ConvertAll(await client.BatchAsync(requests, 1, token), r => r.Response);
                case Race:
                    return new[] { await client.RaceAsync(requests, token) };
                default:
                    return await client.AllOrNoneAsync(requests, token);
            }
        }

        [TestCase(Batch)]
        [TestCase(GatedBatch)]
        [TestCase(Race)]
        [TestCase(AllOrNone)]
        public void InvalidArguments_ThrowAndSendNothing(string helper)
        {
            using var server = new ParallelTestServer();
            using var standalone = new UHttpRequest(HttpMethod.GET, new Uri("https://parallel.test/a"));
            var client = server.Client;

            AssertAsync.ThrowsAsync<ArgumentNullException>(() => SendAsync(helper, null, server.Get("a", "b")), Bound);
            AssertAsync.ThrowsAsync<ArgumentNullException>(() => SendAsync(helper, client, null), Bound);
            AssertAsync.ThrowsAsync<ArgumentException>(() => SendAsync(helper, client, new UHttpRequest[0]), Bound);
            AssertAsync.ThrowsAsync<ArgumentException>(
                () => SendAsync(helper, client, new[] { server.Get("a"), null }), Bound);
            // The client itself does not refuse a standalone request that is sent twice at once.
            AssertAsync.ThrowsAsync<ArgumentException>(
                () => SendAsync(helper, client, new[] { standalone, server.Get("b"), standalone }), Bound);

            Assert.AreEqual(0, server.StartedCount);
        }

        [TestCase(Batch)]
        [TestCase(GatedBatch)]
        [TestCase(Race)]
        [TestCase(AllOrNone)]
        public void SingleRequest_ReturnsItsResponse(string helper)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                server.Respond("a");

                var responses = await SendAsync(helper, server.Client, new[] { server.Get("a") });

                Assert.AreEqual(1, responses.Length);
                Assert.AreEqual("a", responses[0].GetBodyAsString());
                responses[0].Dispose();
            }, Bound);
        }

        [TestCase(Batch)]
        [TestCase(GatedBatch)]
        [TestCase(Race)]
        [TestCase(AllOrNone)]
        public void TokenCancelledBeforeTheCall_SendsNothing(string helper)
        {
            using var server = new ParallelTestServer();
            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(
                () => SendAsync(helper, server.Client, server.Get("a", "b"), new CancellationToken(true)), Bound);
            Assert.AreEqual(0, server.StartedCount);
        }

        [TestCase(Batch)]
        [TestCase(GatedBatch)]
        [TestCase(Race)]
        [TestCase(AllOrNone)]
        public void CancelWhileTheRequestsStart_StartsNoMore(string helper)
        {
            using var server = new ParallelTestServer();
            using var cts = new CancellationTokenSource();
            server.OnSend = (name, token) => cts.Cancel();

            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(
                () => SendAsync(helper, server.Client, server.Get("a", "b", "c"), cts.Token), Bound);

            Assert.AreEqual(1, server.StartedCount);
        }

        [TestCase(Race)]
        [TestCase(AllOrNone)]
        public void LinkedTokenSource_IsDisposedWhenTheCallEnds(string helper)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                using var cts = new CancellationTokenSource();
                var seen = default(CancellationToken);
                server.OnSend = (name, token) => seen = token;

                server.Respond("ok");
                foreach (var response in await SendAsync(helper, server.Client, new[] { server.Get("ok") }, cts.Token))
                    response.Dispose();
                Assert.Throws<ObjectDisposedException>(() => { _ = seen.WaitHandle; });

                server.Fail("bad");
                AssertAsync.ThrowsAsync<AggregateException>(
                    () => SendAsync(helper, server.Client, new[] { server.Get("bad") }, cts.Token));
                Assert.Throws<ObjectDisposedException>(() => { _ = seen.WaitHandle; });
            }, Bound);
        }

        [TestCase(Batch)]
        [TestCase(Race)]
        [TestCase(AllOrNone)]
        public void Requests_StayTheCallers(string helper)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ParallelTestServer();
                var request = server.Get("a");
                server.Respond("a");
                foreach (var response in await SendAsync(helper, server.Client, new[] { request }))
                    response.Dispose();

                // Not disposed by the helper, and its send has ended: the client accepts it again.
                (await request.SendBufferedAsync()).Dispose();
                Assert.AreEqual(2, server.StartedCount);
            }, Bound);
        }
    }
}
