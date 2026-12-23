using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1565: a body consumer's stream WINDOW_UPDATE never follows the client's own RST_STREAM for that
    /// stream (RFC 9113 Section 5.1: a closed stream gets no frame but PRIORITY; Section 6.9).
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void StreamLifecycleReset_ConsumerWindowUpdateRacingOwnReset_IsNotSentAfterRst()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                // The 4 consumed bytes are half the window, so they are worth a WINDOW_UPDATE (#725).
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, new Http2Options { InitialWindowSize = 8 });
                var serverCodec = new Http2FrameCodec(serverStream);

                // Holds the consumer after its early closed-for-receive check, before it sends the WINDOW_UPDATE.
                var hookEntered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var hookRelease = new ManualResetEventSlim();
                conn.TestHookBeforeStreamWindowUpdate = id =>
                {
                    hookEntered.TrySetResult(id);
                    hookRelease.Wait(cts.Token);
                };

                try
                {
                    var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/consume-reset"));
                    var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token)
                        .AsTask();
                    var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                    int streamId = headers.StreamId;

                    await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(
                        streamId, 200, new Dictionary<string, string> { { "content-length", "10" } }), cts.Token);
                    await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "abcd", endStream: false), cts.Token);

                    await using var response = await WithWatchdogResult(responseTask, cts.Token);
                    var buffer = new byte[16];
                    // On its own thread: the hook blocks the reader.
                    var readTask = Task.Run(() => response.Body.ReadAsync(buffer, cts.Token).AsTask());

                    // The consumer consumed the 4 bytes and passed its check while the stream was still open.
                    Assert.AreEqual(streamId, await WithWatchdogResult(hookEntered.Task, cts.Token));

                    // RFC 9113 Section 8.1.1: trailers ending a 4-byte body with content-length 10 are malformed,
                    // so the read loop resets the stream; the write lock is free, so that RST_STREAM is written now.
                    await serverCodec.WriteFrameAsync(BuildTrailingHeadersFrame(
                        streamId, new Dictionary<string, string> { { "x-checksum", "1" } }), cts.Token);
                    await AssertResetAsync(serverCodec, streamId, Http2ErrorCode.ProtocolError, cts.Token);

                    // The consumer resumes after the reset reached the wire. ReadAsync returns only after it queued
                    // its WINDOW_UPDATE and tried to drain, so a frame it caused comes before the PING ACK below.
                    hookRelease.Set();
                    Assert.AreEqual(4, await WithWatchdogResult(readTask, cts.Token));
                    await AssertNoStreamWindowUpdateBeforePingAckAsync(serverCodec, streamId, cts.Token);

                    Assert.AreEqual(0, GetActiveStreams(conn).Count);
                    Assert.IsTrue(conn.IsAlive);
                }
                finally
                {
                    conn.TestHookBeforeStreamWindowUpdate = null;
                    hookRelease.Set();
                }

                conn.Dispose();
            });
        }

        /// <summary>
        /// Sends a PING and reads frames up to its ACK, failing on a WINDOW_UPDATE for
        /// <paramref name="streamId"/>. The client writes frames in order, so any such frame written before
        /// the PING was answered is read here.
        /// </summary>
        private static async Task AssertNoStreamWindowUpdateBeforePingAckAsync(
            Http2FrameCodec serverCodec, int streamId, CancellationToken ct)
        {
            var payload = new byte[] { 0x15, 0x65, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01 };
            await serverCodec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Ping,
                Flags = Http2FrameFlags.None,
                StreamId = 0,
                Payload = (byte[])payload.Clone(),
                Length = 8
            }, ct);

            while (true)
            {
                var frame = await serverCodec.ReadFrameAsync(16384, ct);
                if (frame.Type == Http2FrameType.WindowUpdate && frame.StreamId == streamId)
                    Assert.Fail($"WINDOW_UPDATE on stream {streamId} after the client's RST_STREAM for it");

                if (frame.Type == Http2FrameType.Ping && frame.HasFlag(Http2FrameFlags.Ack) && frame.Length == 8 &&
                    new ReadOnlySpan<byte>(frame.Payload, 0, 8).SequenceEqual(payload))
                {
                    return;
                }
            }
        }
    }
}
