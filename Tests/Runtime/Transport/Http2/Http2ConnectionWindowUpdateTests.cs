using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #891: a WINDOW_UPDATE on stream 0 raises the connection send window (RFC 9113 Section 6.9.1), so an
    /// upload blocked on a zero connection window sends exactly the granted number of DATA bytes. An
    /// ignored update leaves the upload blocked and the bounded reads below fail the test.
    /// </summary>
    [TestFixture]
    public class Http2ConnectionWindowUpdateTests
    {
        private const int InitialWindow = 65535; // RFC 9113 Section 6.9.2: the connection window starts here
        private const int FirstGrant = 1000;
        private const int SecondGrant = 2000;

        [Test]
        public void WindowUpdateOnStreamZero_UnblocksExactlyTheGrantedDataBytes()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var (conn, serverStream) = await CreateInitializedConnectionAsync(cts.Token);
                UHttpRequest request = null;
                try
                {
                    var serverCodec = new Http2FrameCodec(serverStream);

                    var body = new byte[InitialWindow + FirstGrant + SecondGrant];
                    new Random(891).NextBytes(body);
                    request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"), body: body);
                    var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token);

                    var headersFrame = await ReadUntilAsync(serverCodec, Http2FrameType.Headers, cts.Token);
                    int streamId = headersFrame.StreamId;

                    // Only the connection window may block: open the stream window far beyond the body.
                    await WriteWindowUpdateAsync(serverCodec, streamId, 1 << 20, cts.Token);

                    // The connection window allows the first 65535 bytes and nothing more.
                    var phase = await ReadDataAsync(serverCodec, streamId, InitialWindow, cts.Token);
                    Assert.AreEqual(InitialWindow, phase.Bytes, "DATA beyond the initial connection window");
                    Assert.IsFalse(phase.EndStream);
                    Assert.AreEqual(0, await ReadDataUntilBarrierAsync(serverCodec, cts.Token),
                        "DATA was sent on a zero connection window");

                    await WriteWindowUpdateAsync(serverCodec, 0, FirstGrant, cts.Token);
                    phase = await ReadDataAsync(serverCodec, streamId, FirstGrant, cts.Token);
                    Assert.AreEqual(FirstGrant, phase.Bytes, "DATA after the first stream-0 WINDOW_UPDATE");
                    Assert.IsFalse(phase.EndStream);
                    Assert.AreEqual(0, await ReadDataUntilBarrierAsync(serverCodec, cts.Token),
                        "DATA beyond the granted connection window");

                    await WriteWindowUpdateAsync(serverCodec, 0, SecondGrant, cts.Token);
                    phase = await ReadDataAsync(serverCodec, streamId, SecondGrant, cts.Token, untilEndStream: true);
                    Assert.AreEqual(SecondGrant, phase.Bytes, "DATA after the second stream-0 WINDOW_UPDATE");
                    Assert.IsTrue(phase.EndStream, "the body ends with the last granted byte");

                    await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                    using var response = await responseTask;
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                }
                finally
                {
                    // Also on a failed assertion or the cts timeout: stop the read loop before later tests run.
                    conn.Dispose();
                    request?.Dispose();
                }
            });
        }

        // Reads DATA frames of the stream until expectedBytes arrived, or with untilEndStream until
        // END_STREAM (it may ride on an empty last frame). Other frames are skipped.
        private static async Task<(int Bytes, bool EndStream)> ReadDataAsync(
            Http2FrameCodec serverCodec, int streamId, int expectedBytes, CancellationToken ct, bool untilEndStream = false)
        {
            int received = 0;
            bool endStream = false;
            while (!endStream && (received < expectedBytes || untilEndStream))
            {
                var frame = await serverCodec.ReadFrameAsync(16384, ct);
                if (frame.Type != Http2FrameType.Data)
                    continue;

                Assert.AreEqual(streamId, frame.StreamId);
                received += frame.Length;
                endStream = frame.HasFlag(Http2FrameFlags.EndStream);
            }

            return (received, endStream);
        }

        // Sends a PING and returns the DATA bytes read before its ACK. The read loop answers the PING after
        // it handled every frame sent before it (RFC 9113 Section 6.7), so the client knows the windows the
        // test granted by then.
        private static async Task<int> ReadDataUntilBarrierAsync(Http2FrameCodec serverCodec, CancellationToken ct)
        {
            var payload = new byte[] { 0x08, 0x91, 0x0C, 0x0E, 0x57, 0x1A, 0x1E, 0x00 };
            await serverCodec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Ping,
                Flags = Http2FrameFlags.None,
                StreamId = 0,
                Payload = (byte[])payload.Clone(),
                Length = 8
            }, ct);

            int data = 0;
            while (true)
            {
                var frame = await serverCodec.ReadFrameAsync(16384, ct);
                if (frame.Type == Http2FrameType.Data)
                    data += frame.Length;
                else if (frame.Type == Http2FrameType.Ping && frame.HasFlag(Http2FrameFlags.Ack) &&
                         new ReadOnlySpan<byte>(frame.Payload, 0, 8).SequenceEqual(payload))
                    return data;
            }
        }

        private static async Task<Http2Frame> ReadUntilAsync(Http2FrameCodec serverCodec, Http2FrameType type, CancellationToken ct)
        {
            while (true)
            {
                var frame = await serverCodec.ReadFrameAsync(16384, ct);
                if (frame.Type == type)
                    return frame;
            }
        }

        private static Task WriteWindowUpdateAsync(Http2FrameCodec serverCodec, int streamId, int increment, CancellationToken ct)
        {
            var payload = new byte[4];
            payload[0] = (byte)((increment >> 24) & 0x7F);
            payload[1] = (byte)((increment >> 16) & 0xFF);
            payload[2] = (byte)((increment >> 8) & 0xFF);
            payload[3] = (byte)(increment & 0xFF);
            return serverCodec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.WindowUpdate,
                Flags = Http2FrameFlags.None,
                StreamId = streamId,
                Payload = payload,
                Length = 4
            }, ct);
        }

        private static async Task<(Http2Connection Conn, Stream ServerStream)> CreateInitializedConnectionAsync(CancellationToken ct)
        {
            var duplex = new TestDuplexStream();
            var conn = new Http2Connection(
                duplex.ClientStream,
                "test.example.com",
                443,
                new Http2Options(), new StreamingOptions());

            var serverCodec = new Http2FrameCodec(duplex.ServerStream);
            var serverTask = Task.Run(async () =>
            {
                var preface = new byte[24];
                int read = 0;
                while (read < 24)
                {
                    int n = await duplex.ServerStream.ReadAsync(preface, read, 24 - read, ct);
                    if (n == 0) throw new IOException("Unexpected end of stream");
                    read += n;
                }

                await serverCodec.ReadFrameAsync(16384, ct); // client SETTINGS
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Settings,
                    Flags = Http2FrameFlags.None,
                    StreamId = 0,
                    Payload = Array.Empty<byte>(),
                    Length = 0
                }, ct);
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Settings,
                    Flags = Http2FrameFlags.Ack,
                    StreamId = 0,
                    Payload = Array.Empty<byte>(),
                    Length = 0
                }, ct);
                await serverCodec.ReadFrameAsync(16384, ct); // client SETTINGS ACK
            }, ct);

            await conn.InitializeAsync(ct);
            await serverTask;
            return (conn, duplex.ServerStream);
        }

        private static Http2Frame BuildResponseHeadersFrame(int streamId, int statusCode)
        {
            var headerBlock = new HpackEncoder().Encode(new List<(string, string)>
            {
                (":status", statusCode.ToString())
            }).ToArray();
            return new Http2Frame
            {
                Type = Http2FrameType.Headers,
                Flags = Http2FrameFlags.EndHeaders | Http2FrameFlags.EndStream,
                StreamId = streamId,
                Payload = headerBlock,
                Length = headerBlock.Length
            };
        }
    }
}
