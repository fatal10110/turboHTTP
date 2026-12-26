using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1719: who holds a pooled array when a test ends in the middle of another path. Each test stops the connection
    /// at one interleaving, counts the recorded arrays there, and lets it go; then every array must come back.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private int OutstandingRents() =>
            ByteArrayPool.GetOutstandingRentsAfter(_poolCountersAtSetUp.ByteArrayRents).Count;

        private Task AllRentsReturnedAsync(string when) =>
            TestWait.UntilAsync(() => OutstandingRents() == 0, "a pooled array is still outstanding " + when);

        [Test]
        public void PoolOwnership_ResponseEndsBeforeTheRequestWriteReturned_WriterReturnsItsFrameBuffer()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var headersWritten = gate.HoldAfterWrite(count => count > LargestControlFrameBytes);
                var responseTask = SendGetAsync(conn, "/response-first", cts.Token);
                await WithWatchdog(headersWritten, cts.Token);
                var headers = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);

                // The read loop closed the response side; the request side is still inside its frame write.
                var stream = GetActiveStreams(conn)[headers.StreamId];
                await WaitForConditionAsync(() => stream.IsRemoteClosed, cts.Token);
                await TestWait.UntilAsync(() => OutstandingRents() == 2,
                    "only the HPACK encoder's buffer and the writer's frame buffer are held here");

                gate.Release();
                using (var response = await WithWatchdogResult(responseTask, cts.Token))
                    Assert.AreEqual(200, (int)response.StatusCode);
                await TestWait.UntilAsync(() => OutstandingRents() == 1, "the writer did not return its frame buffer");

                conn.Dispose();
                await AllRentsReturnedAsync("after the dispose");
            });
        }

        [Test]
        public void PoolOwnership_DisposeWhileTheReadLoopHoldsAPartialPayload_ReadLoopReturnsIt()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);

                // The header of a 16384-byte DATA frame on stream 1 and the first 3 bytes of its payload.
                var partial = new byte[] { 0x00, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 1, 2, 3 };
                await serverStream.WriteAsync(partial, 0, partial.Length, cts.Token);
                await TestWait.UntilAsync(() => OutstandingRents() == 2,
                    "the read loop did not rent the payload buffer next to the encoder's");

                conn.Dispose();
                await AllRentsReturnedAsync("after the dispose ended the read inside a payload");
            });
        }

        [Test]
        public void PoolOwnership_DisposeOnTheReadLoopInsideAFrame_LoopReturnsTheFrameThenTheEncoderGoesBack()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                int heldAfterDispose = -1;
                conn.TestHookAfterActiveStreamRemoved = _ =>
                {
                    // On the read loop, inside the response's HEADERS frame, whose payload it still leases.
                    conn.Dispose();
                    heldAfterDispose = OutstandingRents();
                };

                var responseTask = SendGetAsync(conn, "/dispose-inside-frame", cts.Token);
                var headers = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                var stream = GetActiveStreams(conn)[headers.StreamId];
                await WaitForConditionAsync(() => stream.IsLocalClosed, cts.Token);
                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);

                try
                {
                    using (await WithWatchdogResult(responseTask, cts.Token)) { }
                }
                catch (UHttpException)
                {
                    // The dispose may fail the request before its response was complete.
                }

                await AllRentsReturnedAsync("after the read loop disposed its own connection");
                Assert.GreaterOrEqual(heldAfterDispose, 2, "the dispose must not return what the running loop still uses");
            });
        }

        [Test]
        public void PoolOwnership_DisposeHandsTheHeldWriteLockToAQueuedRequest_LastHolderReturnsTheEncoder()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, _, gate) = await CreateGatedConnectionAsync(cts.Token);

                var headersHeld = gate.BlockWrite(count => count > LargestControlFrameBytes, holdUntilReleased: true);
                var writing = SendGetAsync(conn, "/holds-the-lock", cts.Token);
                await WithWatchdog(headersHeld, cts.Token);
                var queued = SendGetAsync(conn, "/waits-for-the-lock", cts.Token);

                conn.Dispose();
                await TestWait.UntilAsync(() => ReadIntField(conn, "_encoderReleaseState") == 1,
                    "the dispose did not request the encoder release");
                Assert.AreEqual(2, OutstandingRents(), "the held write keeps the encoder's buffer and its frame buffer");

                gate.Release();
                await AssertFailsWithHttpErrorAsync(writing, cts.Token);
                await AssertFailsWithHttpErrorAsync(queued, cts.Token);
                await AllRentsReturnedAsync("after the last write-lock holder left");
                StringAssert.Contains("encoder release=2", conn.DescribeReleaseStateForTest());
            });
        }

        private static async Task AssertFailsWithHttpErrorAsync(Task<UHttpResponse> request, CancellationToken ct)
        {
            try
            {
                using (await WithWatchdogResult(request, ct)) { }
            }
            catch (UHttpException)
            {
                return;
            }

            Assert.Fail("the request on the disposed connection must fail");
        }
    }
}
