using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #735: the array segments of the HTTP/2 body queue, the last one included, go back to their pool exactly
    /// once however the body ends, so the next response reuses them instead of allocating.
    /// </summary>
    [TestFixture]
    public sealed class Http2ResponseBodySegmentReturnTests
    {
        // 32 chunks per segment: one segment, exactly full, and three segments.
        [TestCase(1, 1)]
        [TestCase(32, 1)]
        [TestCase(70, 3)]
        public void Complete_ThenReadToEnd_ReturnsEverySegment(int chunks, int segments)
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture();
                body.EnqueueChunks(chunks);
                body.Source.Complete();
                Assert.AreEqual(segments, body.Segments.Outstanding, "queued data keeps its segments");

                Assert.AreEqual(chunks * Http2ResponseBodySource.SmallDataFrameBytes, await ReadToEndAsync(body));

                AssertAllReturned(body, segments);
                await body.Source.DisposeAsync();
                AssertAllReturned(body, segments);
            });
        }

        [Test]
        public void ReadBeforeComplete_KeepsTheSegmentWhileOpen_AndCompleteReturnsIt()
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture();
                var buffer = new byte[Http2ResponseBodySource.SmallDataFrameBytes];
                for (var i = 0; i < 3; i++)
                {
                    body.EnqueueChunks(1);
                    Assert.AreEqual(buffer.Length, await body.Source.ReadAsync(buffer, CancellationToken.None));
                }

                Assert.AreEqual(1, body.Segments.Rents, "an open body reuses its segment");
                Assert.AreEqual(1, body.Segments.Outstanding);

                body.Source.Complete();

                AssertAllReturned(body, 1);
                Assert.AreEqual(0, await body.Source.ReadAsync(buffer, CancellationToken.None));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Dispose_WithUnreadData_ReturnsEverySegment(bool completed)
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture();
                body.EnqueueChunks(40);
                if (completed)
                    body.Source.Complete();

                await body.Source.DisposeAsync();
                await body.Source.DisposeAsync();

                AssertAllReturned(body, 2);
                Assert.AreEqual(0, body.Source.BufferedBytes);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Fault_ReturnsTheSegment_WhenDrainedByTheReaderOrByDispose(bool readFirst)
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture();
                body.EnqueueChunks(1);
                body.Source.Fault(new UHttpException(new UHttpError(UHttpErrorType.Cancelled, "cancelled")));

                if (readFirst)
                {
                    AssertAsync.ThrowsAsync<UHttpException>(async () => await ReadToEndAsync(body));
                    AssertAllReturned(body, 1);
                }

                await body.Source.DisposeAsync();
                AssertAllReturned(body, 1);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CancelledRead_KeepsTheBodyUsable_AndItsEndReturnsTheSegment(bool dispose)
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture();
                using (var cts = new CancellationTokenSource())
                {
                    var pending = body.Source.ReadAsync(new byte[8], cts.Token).AsTask();
                    cts.Cancel();
                    AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(async () => await pending);
                }

                body.EnqueueChunks(1);
                Assert.AreEqual(1, body.Segments.Outstanding);

                if (dispose)
                {
                    await body.Source.DisposeAsync();
                }
                else
                {
                    body.Source.Complete();
                    Assert.AreEqual(Http2ResponseBodySource.SmallDataFrameBytes, await ReadToEndAsync(body));
                }

                AssertAllReturned(body, 1);
            });
        }

        [Test]
        public void DetachBufferedBody_ReturnsEverySegment()
        {
            using var body = new Http2ResponseBodyFixture();
            body.EnqueueChunks(40);
            body.Source.Complete();

            Assert.IsTrue(body.Source.TryDetachBufferedBody(out var detached));

            AssertAllReturned(body, 2);
            detached.Dispose();
        }

        [Test]
        public void ConsecutiveResponses_ShareOneSegmentArray()
        {
            AssertAsync.Run(async () =>
            {
                const int Responses = 50;
                var segments = new TrackingArrayPool<Http2ResponseBodyChunk>();
                for (var i = 0; i < Responses; i++)
                {
                    using var body = new Http2ResponseBodyFixture(segments: segments);
                    body.EnqueueChunks(1);
                    body.Source.Complete();
                    await ReadToEndAsync(body);
                }

                Assert.AreEqual(Responses, segments.Rents);
                Assert.AreEqual(1, segments.Created, "segment arrays allocated for " + Responses + " responses");
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReadLoopReaderAndDispose_Racing_ReturnEverySegmentOnce(bool fault)
        {
            AssertAsync.Run(async () =>
            {
                for (var i = 0; i < 300; i++)
                {
                    using var body = new Http2ResponseBodyFixture();
                    var payload = new byte[Http2ResponseBodySource.SmallDataFrameBytes];
                    var readLoop = Task.Run(() =>
                    {
                        // Refused once the dispose won: the payload then stays with the caller.
                        for (var chunk = 0; chunk < 40; chunk++)
                            body.Source.TryEnqueueData(payload, 0, payload.Length, flowControlledLength: 0);
                        if (fault)
                            body.Source.Fault(new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "reset")));
                        else
                            body.Source.Complete();
                    });
                    var reader = Task.Run(async () =>
                    {
                        try
                        {
                            await ReadToEndAsync(body);
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                        catch (UHttpException) when (fault)
                        {
                        }
                    });
                    var disposer = Task.Run(async () => await body.Source.DisposeAsync());

                    await Task.WhenAll(readLoop, reader, disposer);

                    Assert.AreEqual(0, body.Segments.Outstanding, "iteration " + i);
                    Assert.AreEqual(0, body.Segments.InvalidReturns, "iteration " + i);
                    Assert.AreEqual(0, body.Source.BufferedBytes, "iteration " + i);
                }
            });
        }

        private static void AssertAllReturned(Http2ResponseBodyFixture body, int expectedRents)
        {
            Assert.AreEqual(expectedRents, body.Segments.Rents, "segments rented");
            Assert.AreEqual(0, body.Segments.Outstanding, "segments not returned");
            Assert.AreEqual(0, body.Segments.InvalidReturns, "segments returned twice");
        }

        private static async Task<int> ReadToEndAsync(Http2ResponseBodyFixture body)
        {
            var buffer = new byte[4096];
            var total = 0;
            int read;
            while ((read = await body.Source.ReadAsync(buffer, CancellationToken.None)) > 0)
                total += read;
            return total;
        }
    }
}
