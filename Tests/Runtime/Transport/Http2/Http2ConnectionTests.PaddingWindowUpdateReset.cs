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
    /// #1572: the stream WINDOW_UPDATE the read loop queues for a padding-only DATA frame never follows the
    /// client's own RST_STREAM for that stream when an off-loop reset races the enqueue (RFC 9113
    /// Section 5.1: a closed stream gets no frame but PRIORITY; Section 6.9).
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void PaddingWindowUpdate_RacingOwnResetUnderHeldWriteLock_IsNotSentAfterRst()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                // The 9-byte padding frame is more than half the window, so it is worth a WINDOW_UPDATE (#725).
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, new Http2Options { InitialWindowSize = 16 });
                var serverCodec = new Http2FrameCodec(serverStream);
                var writeLock = GetWriteLock(conn);
                bool lockHeld = false;

                using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                var hookEntered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

                // On the read loop, after its closed-for-receive check and before it queues the WINDOW_UPDATE:
                // the request is cancelled, so the stream leaves the active set and its RST_STREAM(CANCEL)
                // writer waits for the write lock held below.
                conn.TestHookBeforeStreamWindowUpdate = id =>
                {
                    requestCts.Cancel();
                    hookEntered.TrySetResult(id);
                };

                try
                {
                    var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/padding-reset"));
                    var responseTask = conn.SendRequestAsync(request, new RequestContext(request), requestCts.Token)
                        .AsTask();
                    var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                    int streamId = headers.StreamId;

                    // Every client write waits from here on: the frames queued meanwhile are written by the next
                    // holder, the reset writer, in queue order after its own RST_STREAM.
                    await writeLock.WaitAsync(cts.Token);
                    lockHeld = true;

                    await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);

                    // A PING ahead of the padding frame: its ACK is queued before the WINDOW_UPDATE, so the
                    // dropped WINDOW_UPDATE is the last queued frame after a written one.
                    var firstPing = new byte[] { 0x15, 0x72, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02 };
                    await serverCodec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Ping,
                        Flags = Http2FrameFlags.None,
                        StreamId = 0,
                        Payload = (byte[])firstPing.Clone(),
                        Length = 8
                    }, cts.Token);

                    // RFC 9113 Section 6.1: padding-only DATA (pad length 8, no data) is flow-controlled, so the
                    // read loop returns its 9 bytes of stream credit with a queued WINDOW_UPDATE.
                    await serverCodec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Data,
                        Flags = Http2FrameFlags.Padded,
                        StreamId = streamId,
                        Payload = new byte[] { 8, 0, 0, 0, 0, 0, 0, 0, 0 },
                        Length = 9
                    }, cts.Token);

                    Assert.AreEqual(streamId, await WithWatchdogResult(hookEntered.Task, cts.Token));
                    Assert.IsFalse(GetActiveStreams(conn).ContainsKey(streamId));

                    // A plain release hands the lock to the waiting reset writer (SemaphoreSlim serves a waiter
                    // first), which writes RST_STREAM and then drains the queue.
                    lockHeld = false;
                    writeLock.Release();

                    var reset = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.RstStream, cts.Token);
                    Assert.AreEqual(streamId, reset.StreamId);
                    Assert.AreEqual((byte)Http2ErrorCode.Cancel, reset.Payload[3]);

                    // The frames written after the reset, up to the PING ACK below, include every frame the
                    // read loop queued for the padding frame.
                    await AssertNoStreamWindowUpdateBeforePingAckAsync(serverCodec, streamId, cts.Token);
                    await AssertCancelledAsync(responseTask, cts.Token);

                    Assert.AreEqual(0, GetActiveStreams(conn).Count);
                    Assert.IsTrue(conn.IsAlive);
                }
                finally
                {
                    conn.TestHookBeforeStreamWindowUpdate = null;
                    if (lockHeld)
                        writeLock.Release();
                }

                conn.Dispose();
            });
        }
    }
}
