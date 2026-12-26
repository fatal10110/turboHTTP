#if NETCOREAPP
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// What the response side of one HTTP/2 exchange allocates in the transport (#732), from the pool rent over the
    /// response start to the disposed body. Http2RequestAllocationTests stops when the dispatch waits, before any of
    /// it. The test plays the read loop and the reader on one thread, so every byte is counted. The harness runs a
    /// DEBUG build on .NET 8, where each async call allocates its state machine.
    /// </summary>
    [TestFixture]
    public sealed class Http2ResponseAllocationTests
    {
        // The measured values. Before the body state and its queue were pooled with the stream (#732): 680 B and
        // 1,312 B. The larger one is mostly the state machines of the two reads and of GetTrailersAsync.
        private const long EmptyResponseBudgetBytes = 104;
        private const long ReadResponseBudgetBytes = 752;
        private const long PooledExchangeBudgetBytes = 856;

        [Test]
        public void EmptyResponse_DetachedBody_StaysWithinBudget()
        {
            AssertAsync.Run(async () =>
            {
                long bytes = await TypicalResponseBytesAsync(readBody: false);

                TestContext.WriteLine("[#732][Allocation] h2 empty response=" + bytes);
                Assert.LessOrEqual(bytes, EmptyResponseBudgetBytes);
            });
        }

        [Test]
        public void ResponseWithData_ReadToEndWithTrailers_StaysWithinBudget()
        {
            AssertAsync.Run(async () =>
            {
                long bytes = await TypicalResponseBytesAsync(readBody: true);

                TestContext.WriteLine("[#732][Allocation] h2 read response=" + bytes);
                Assert.LessOrEqual(bytes, ReadResponseBudgetBytes);
            });
        }

        // Http2StreamPool keeps up to 128 of them.
        [Test]
        public void PooledExchange_StaysWithinBudget()
        {
            _ = new Http2Stream();
            long start = GC.GetAllocatedBytesForCurrentThread();
            var exchange = new Http2Stream();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            GC.KeepAlive(exchange);

            TestContext.WriteLine("[#732][Allocation] h2 pooled exchange=" + bytes);
            Assert.LessOrEqual(bytes, PooledExchangeBudgetBytes);
        }

        // The median: the stream of a sample goes back to the pool a moment after its completion, so a sample that
        // rents before that gets a new one.
        private static async Task<long> TypicalResponseBytesAsync(bool readBody)
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://allocation.local/h2"));
            using var connection = new Http2Connection(Stream.Null, new Http2Options(), new StreamingOptions());
            var handler = new BodyKeepingHandler();
            var headers = new HttpHeaders();
            var payload = new byte[2048];
            var buffer = new byte[payload.Length];

            const int warmupRuns = 20;
            var samples = new long[101];
            for (int i = -warmupRuns; i < samples.Length; i++)
            {
                var context = new RequestContext(request);
                long start = GC.GetAllocatedBytesForCurrentThread();
                var stream = Http2StreamPool.Rent(1, request, handler, context, 65535, 65535, connection);
                bool started = stream.TryStartResponse(200, headers, readBody ? payload.Length : 0, endStream: !readBody);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                Assert.IsTrue(started);
                await stream.CompletionTask; // the handler has the body

                start = GC.GetAllocatedBytesForCurrentThread();
                bool complete = readBody
                    ? ReceiveAndRead(stream, handler.Body, payload, buffer)
                    : handler.Body.TryDetachBufferedBody(out _);
                allocated += GC.GetAllocatedBytesForCurrentThread() - start;
                Assert.IsTrue(complete, "the whole response was received on this thread");
                stream.ReleaseDispatchLifetime();
                if (i >= 0)
                    samples[i] = allocated;
            }

            Array.Sort(samples);
            return samples[samples.Length / 2];
        }

        private static bool ReceiveAndRead(Http2Stream stream, IResponseBodySource body, byte[] payload, byte[] buffer)
        {
            bool accepted = stream.TryAppendResponseData(payload, 0, payload.Length, payload.Length, null) ==
                Http2ResponseBodyEnqueueResult.Accepted;
            stream.AppendTrailers(HttpHeaders.Empty);
            stream.CompleteResponseBody();
            var data = body.ReadAsync(buffer, CancellationToken.None);
            var end = body.ReadAsync(buffer, CancellationToken.None);
            var trailers = body.GetTrailersAsync(CancellationToken.None);
            var disposed = body.DisposeAsync();
            return accepted && data.IsCompletedSuccessfully && data.Result == payload.Length &&
                end.IsCompletedSuccessfully && end.Result == 0 && trailers.IsCompletedSuccessfully &&
                disposed.IsCompletedSuccessfully;
        }

        private sealed class BodyKeepingHandler : IHttpHandler
        {
            internal IResponseBodySource Body { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                Body = body;
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
#endif
