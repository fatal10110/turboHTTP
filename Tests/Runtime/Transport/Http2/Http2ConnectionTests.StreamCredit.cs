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
    /// #725: consumed stream credit is batched into one WINDOW_UPDATE per half window and queued, never awaited
    /// by the reader. The peer here honours flow control (RFC 9113 Section 6.9.1), so credit that is withheld
    /// too long stops the download.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void StreamCredit_MultiFrameBody_SendsAtMostOneWindowUpdatePerHalfWindow()
        {
            AssertAsync.Run(async () =>
            {
                const int bodyBytes = 64 * 4096;
                var increments = await DownloadWithinWindowAsync(
                    windowBytes: 65535, bodyBytes, maxFrameBytes: 4096, readBufferBytes: 4096);

                long total = 0;
                foreach (int increment in increments)
                {
                    Assert.GreaterOrEqual(increment, 65535 / 2, "a WINDOW_UPDATE for less than half the window");
                    total += increment;
                }

                Assert.LessOrEqual(increments.Count, bodyBytes / (65535 / 2), "stream WINDOW_UPDATEs for 64 DATA frames");
                Assert.LessOrEqual(total, bodyBytes, "credit beyond the consumed bytes");
            });
        }

        // The window is smaller than, equal to and just above the smallest batches: half of 1 is 0.
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(5)]
        [TestCase(100)]
        public void StreamCredit_SmallWindowAndSlowReader_NeverStopsThePeer(int windowBytes)
        {
            AssertAsync.Run(async () =>
            {
                var increments = await DownloadWithinWindowAsync(
                    windowBytes, bodyBytes: 301, maxFrameBytes: 16384, readBufferBytes: 1);

                foreach (int increment in increments)
                    Assert.That(increment, Is.InRange(Math.Max(1, windowBytes / 2), windowBytes));
            });
        }

        [Test]
        public void StreamCredit_PaddingOnlyFrames_AreBatchedAndStillReturned()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, new Http2Options { InitialWindowSize = 40 });
                var serverCodec = new Http2FrameCodec(serverStream);
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/padding"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int streamId = (await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token)).StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);

                // RFC 9113 Section 6.1: padding is flow-controlled. 8 x 10 bytes is twice the window.
                int window = 40;
                int updates = 0;
                for (int i = 0; i < 8; i++)
                {
                    if (window < 10)
                        Assert.Fail("The peer's window is used up by padding.");
                    await serverCodec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Data,
                        Flags = Http2FrameFlags.Padded,
                        StreamId = streamId,
                        Payload = new byte[] { 9, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
                        Length = 10
                    }, cts.Token);
                    window -= 10;

                    if (i % 2 == 0)
                        continue;
                    var update = await ReadFrameMatchingAsync(
                        serverCodec, f => f.Type == Http2FrameType.WindowUpdate && f.StreamId == streamId, cts.Token);
                    Assert.AreEqual(20, ReadWindowIncrement(update), "two frames are half the window");
                    window += 20;
                    updates++;
                }

                Assert.AreEqual(4, updates);
                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "ok", endStream: true), cts.Token);
                using var response = await WithWatchdogResult(responseTask, cts.Token);
                Assert.AreEqual(2, response.Body.Length);
            });
        }

        [Test]
        public void StreamCredit_MoreReadersThanQueueSlotsWhileAWriteIsHeld_ConnectionStaysAliveAndCreditIsMerged()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(30000);
                const int streams = Http2Connection.MaxQueuedControlFrames + 8;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, new Http2Options { InitialWindowSize = 4 });
                var serverCodec = new Http2FrameCodec(serverStream);
                var writeLock = GetWriteLock(conn);
                var requests = new List<UHttpRequest>();
                var responses = new List<UHttpStreamingResponse>();
                bool lockHeld = false;
                try
                {
                    for (int i = 0; i < streams; i++)
                    {
                        var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/reader-" + i));
                        requests.Add(request);
                        var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                        int streamId = (await ReadFrameMatchingAsync(
                            serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token)).StreamId;
                        await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                        await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "ab", endStream: false), cts.Token);
                        responses.Add(await WithWatchdogResult(responseTask, cts.Token));
                    }

                    // Every client write waits from here on. Each reader consumes its first half window.
                    await writeLock.WaitAsync(cts.Token);
                    lockHeld = true;
                    var buffer = new byte[2];
                    foreach (var response in responses)
                    {
                        Assert.AreEqual(2, await WithWatchdogResult(
                            response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token), cts.Token), "a read waited for the held write");
                    }

                    // The first stream's other half: its credit joins the WINDOW_UPDATE already queued.
                    await serverCodec.WriteFrameAsync(BuildDataFrame(1, "cd", endStream: false), cts.Token);
                    Assert.AreEqual(2, await WithWatchdogResult(
                        responses[0].Body.ReadAsync(buffer, 0, buffer.Length, cts.Token), cts.Token));
                    Assert.IsTrue(conn.IsAlive, "readers filled the control-frame queue");

                    // A write lock holder drains the queue when it releases, here the next request's HEADERS.
                    lockHeld = false;
                    writeLock.Release();
                    var trigger = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/trigger"));
                    requests.Add(trigger);
                    var triggerTask = conn.SendStreamingRequestAsync(trigger, new RequestContext(trigger), cts.Token).AsTask();

                    var credited = new HashSet<int>();
                    int triggerStreamId = 0;
                    while (credited.Count < streams || triggerStreamId == 0)
                    {
                        var frame = await serverCodec.ReadFrameAsync(16384, cts.Token);
                        if (frame.Type == Http2FrameType.Headers)
                        {
                            triggerStreamId = frame.StreamId;
                            continue;
                        }

                        Assert.AreEqual(Http2FrameType.WindowUpdate, frame.Type);
                        if (frame.StreamId == 0)
                            continue;
                        Assert.IsTrue(credited.Add(frame.StreamId), "a second WINDOW_UPDATE for stream " + frame.StreamId);
                        Assert.AreEqual(frame.StreamId == 1 ? 4 : 2, ReadWindowIncrement(frame), "stream " + frame.StreamId);
                    }

                    await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(triggerStreamId, 200, endStream: true), cts.Token);
                    responses.Add(await WithWatchdogResult(triggerTask, cts.Token));
                }
                finally
                {
                    if (lockHeld)
                        writeLock.Release();
                    conn.Dispose();
                    foreach (var response in responses)
                        await response.DisposeAsync();
                    foreach (var request in requests)
                        request.Dispose();
                }
            });
        }

        /// <summary>
        /// Downloads <paramref name="bodyBytes"/> from a peer that never sends beyond the stream window it was
        /// granted, checks the body and returns the stream WINDOW_UPDATE increments the peer received.
        /// </summary>
        private async Task<List<int>> DownloadWithinWindowAsync(
            int windowBytes, int bodyBytes, int maxFrameBytes, int readBufferBytes)
        {
            using var cts = new CancellationTokenSource(20000);
            var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                cts.Token, new Http2Options { InitialWindowSize = windowBytes });
            var serverCodec = new Http2FrameCodec(serverStream);
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/download"));
            var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
            int streamId = (await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token)).StreamId;
            await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
            await using var response = await WithWatchdogResult(responseTask, cts.Token);

            var increments = new List<int>();
            var peer = Task.Run(async () =>
            {
                long streamWindow = windowBytes;
                long connectionWindow = conn.ConnectionReceiveWindowTarget; // raised at the handshake (#406)
                int sent = 0;
                while (sent < bodyBytes)
                {
                    int length = (int)Math.Min(Math.Min(streamWindow, connectionWindow), Math.Min(maxFrameBytes, bodyBytes - sent));
                    if (length == 0)
                    {
                        var update = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.WindowUpdate, cts.Token);
                        if (update.StreamId == 0)
                        {
                            connectionWindow += ReadWindowIncrement(update);
                        }
                        else
                        {
                            increments.Add(ReadWindowIncrement(update));
                            streamWindow += increments[increments.Count - 1];
                        }

                        continue;
                    }

                    var frame = BuildDataFrame(streamId, length);
                    for (int i = 0; i < length; i++)
                        frame.Payload[i] = (byte)((sent + i) * 7);
                    sent += length;
                    streamWindow -= length;
                    connectionWindow -= length;
                    if (sent == bodyBytes)
                        frame.Flags = Http2FrameFlags.EndStream;
                    await serverCodec.WriteFrameAsync(frame, cts.Token);
                }
            });

            var buffer = new byte[readBufferBytes];
            int received = 0;
            while (true)
            {
                int read = await response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token);
                if (read == 0)
                    break;
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)((received + i) * 7))
                        Assert.Fail("body byte " + (received + i) + " differs");
                }

                received += read;
            }

            await WithWatchdog(peer, cts.Token);
            Assert.AreEqual(bodyBytes, received);
            Assert.IsTrue(conn.IsAlive);
            return increments;
        }
    }
}
