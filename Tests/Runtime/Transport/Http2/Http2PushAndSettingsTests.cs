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
    /// Server push is off by default (#520, #677), refused pushed streams are tracked as reset (#678),
    /// a server ENABLE_PUSH=1 is a connection error (#726), a zero InitialWindowSize is rejected (#680)
    /// and the advertised MaxHeaderListSize is the enforced limit (#681).
    /// </summary>
    public partial class Http2ConnectionTests
    {
        // --- #520 / #677: ENABLE_PUSH = 0 by default ---

        [Test]
        public void DefaultOptions_InitialSettings_AdvertiseEnablePushZero()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var duplex = new TestDuplexStream();
                using var conn = new Http2Connection(duplex.ClientStream,
                    new Http2Options(), new StreamingOptions());
                var serverCodec = new Http2FrameCodec(duplex.ServerStream);

                var serverTask = Task.Run(async () =>
                {
                    var preface = new byte[24];
                    int read = 0;
                    while (read < 24)
                    {
                        int n = await duplex.ServerStream.ReadAsync(preface, read, 24 - read, cts.Token);
                        if (n == 0) throw new IOException("Unexpected end of stream");
                        read += n;
                    }

                    var clientSettings = await serverCodec.ReadFrameAsync(16384, cts.Token);
                    Assert.AreEqual(Http2FrameType.Settings, clientSettings.Type);
                    Assert.IsFalse(clientSettings.HasFlag(Http2FrameFlags.Ack));
                    // Parsed before the next read can reuse the frame's buffer.
                    var parsed = Http2Settings.ParsePayload(clientSettings.Payload, clientSettings.Length);
                    await WriteServerSettingsAsync(serverCodec, Array.Empty<byte>(), cts.Token);
                    await serverCodec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Settings,
                        Flags = Http2FrameFlags.Ack,
                        StreamId = 0,
                        Payload = Array.Empty<byte>(),
                        Length = 0
                    }, cts.Token);
                    await serverCodec.ReadClientSettingsAckAsync(cts.Token);
                    return parsed;
                }, cts.Token);

                await conn.InitializeAndAwaitSettingsAckAsync(cts.Token);
                var settings = await serverTask;

                bool found = false;
                foreach (var (id, value) in settings)
                {
                    if (id != Http2SettingId.EnablePush)
                        continue;
                    found = true;
                    Assert.AreEqual(0u, value, "RFC 9113 Section 6.5.2: the client advertises ENABLE_PUSH = 0");
                }
                Assert.IsTrue(found, "The initial SETTINGS frame carries SETTINGS_ENABLE_PUSH");
            });
        }

        [Test]
        public void DefaultOptions_PushPromise_IsConnectionProtocolError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);

                await WritePushPromiseAsync(serverCodec, serverEncoder, headers.StreamId, promisedStreamId: 2, cts.Token);

                // RFC 9113 Section 8.4: PUSH_PROMISE after ENABLE_PUSH = 0 is a connection PROTOCOL_ERROR.
                var goaway = await ReadMatchingFrameAsync(serverCodec,
                    f => f.Type == Http2FrameType.GoAway || f.Type == Http2FrameType.RstStream, 5000);
                Assert.AreEqual(Http2FrameType.GoAway, goaway.Type, "The push is not refused stream by stream");
                Assert.AreEqual((uint)Http2ErrorCode.ProtocolError, ReadGoAwayErrorCode(goaway));

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(async () => await responseTask);
                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
                var pex = ex.HttpError.InnerException as Http2ProtocolException;
                Assert.IsNotNull(pex, ex.ToString());
                Assert.AreEqual(Http2ErrorCode.ProtocolError, pex.ErrorCode);
                Assert.IsFalse(conn.IsAlive);

                conn.Dispose();
            });
        }

        // --- #678: a refused promised stream is tracked as reset ---

        [Test]
        public void RefusedPush_LateDataFrames_NoRstStreamPerFrame_ConnectionCreditReturned()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    new Http2Options { EnablePush = true },
                    new StreamingOptions { MaxConnectionBufferedBytes = 65535 }); // keeps the window at 65535 (#406)
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/a"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);

                const int promisedStreamId = 2;
                await WritePushPromiseAsync(serverCodec, serverEncoder, headers.StreamId, promisedStreamId, cts.Token);

                // Four full DATA frames (65536 bytes) exceed the initial 65535-byte connection window: the
                // last one is accepted only if the discarded frames' credit was returned.
                const int dataFrames = 4;
                var chunk = new byte[16384];
                for (int i = 0; i < dataFrames; i++)
                {
                    await serverCodec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Data,
                        Flags = Http2FrameFlags.None,
                        StreamId = promisedStreamId,
                        Payload = chunk,
                        Length = chunk.Length
                    }, cts.Token);
                }

                // The PING ACK is queued behind every control frame the DATA frames caused.
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Ping,
                    Flags = Http2FrameFlags.None,
                    StreamId = 0,
                    Payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 },
                    Length = 8
                }, cts.Token);

                int rstOnPromised = 0;
                int connectionWindowUpdates = 0;
                using (var readCts = new CancellationTokenSource(5000))
                {
                    while (true)
                    {
                        var frame = await serverCodec.ReadFrameAsync(16384, readCts.Token);
                        Assert.AreNotEqual(Http2FrameType.GoAway, frame.Type, "The connection must survive");
                        if (frame.Type == Http2FrameType.RstStream && frame.StreamId == promisedStreamId)
                        {
                            rstOnPromised++;
                            Assert.AreEqual((uint)Http2ErrorCode.RefusedStream, ReadErrorCode(frame));
                        }
                        else if (frame.Type == Http2FrameType.WindowUpdate && frame.StreamId == 0)
                        {
                            connectionWindowUpdates++;
                        }
                        else if (frame.Type == Http2FrameType.Ping && frame.HasFlag(Http2FrameFlags.Ack))
                        {
                            break;
                        }
                    }
                }

                Assert.AreEqual(1, rstOnPromised, "Only the refusal itself is sent; late DATA is discarded silently");
                Assert.GreaterOrEqual(connectionWindowUpdates, 1, "Discarded DATA still returns connection credit");

                var response = serverEncoder.Encode(new List<(string, string)> { (":status", "200") }).ToArray();
                await WriteFieldBlockAsync(serverCodec, Http2FrameType.Headers, headers.StreamId,
                    Array.Empty<byte>(), response, endStream: true, split: false, cts.Token);

                var result = await responseTask;
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        // --- #726: a server ENABLE_PUSH = 1 is a connection PROTOCOL_ERROR ---

        [Test]
        public void ServerSettings_EnablePushOne_IsConnectionProtocolError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                await serverCodec.ReadFrameAsync(16384, cts.Token);

                await WriteServerSettingsAsync(serverCodec, new byte[] { 0x00, 0x02, 0, 0, 0, 1 }, cts.Token);

                var reply = await ReadMatchingFrameAsync(serverCodec,
                    f => f.Type == Http2FrameType.GoAway
                         || (f.Type == Http2FrameType.Settings && f.HasFlag(Http2FrameFlags.Ack)), 5000);
                Assert.AreEqual(Http2FrameType.GoAway, reply.Type, "RFC 9113 Section 6.5.2: not acknowledged");
                Assert.AreEqual((uint)Http2ErrorCode.ProtocolError, ReadGoAwayErrorCode(reply));

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(async () => await responseTask);
                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
                var pex = ex.HttpError.InnerException as Http2ProtocolException;
                Assert.IsNotNull(pex, ex.ToString());
                Assert.AreEqual(Http2ErrorCode.ProtocolError, pex.ErrorCode);
                Assert.IsFalse(conn.IsAlive);

                conn.Dispose();
            });
        }

        [Test]
        public void ServerSettings_EnablePushZero_IsAcknowledged()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                await WriteServerSettingsAsync(serverCodec, new byte[] { 0x00, 0x02, 0, 0, 0, 0 }, cts.Token);

                var reply = await ReadMatchingFrameAsync(serverCodec,
                    f => f.Type == Http2FrameType.GoAway
                         || (f.Type == Http2FrameType.Settings && f.HasFlag(Http2FrameFlags.Ack)), 5000);
                Assert.AreEqual(Http2FrameType.Settings, reply.Type);
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        [Test]
        public void LocalSettings_EnablePush_KeepsZeroOrOneRule()
        {
            var settings = new Http2Settings();
            settings.Apply(Http2SettingId.EnablePush, 1);
            Assert.IsTrue(settings.EnablePush);
            settings.Apply(Http2SettingId.EnablePush, 0);
            Assert.IsFalse(settings.EnablePush);
            var ex = Assert.Throws<Http2ProtocolException>(() => settings.Apply(Http2SettingId.EnablePush, 2));
            Assert.AreEqual(Http2ErrorCode.ProtocolError, ex.ErrorCode);
        }

        // --- #680: a zero receive window is rejected ---

        [TestCase(0)]
        [TestCase(-1)]
        [TestCase(int.MinValue)]
        public void InitialWindowSize_BelowOne_IsRejected(int value)
        {
            var options = new Http2Options();
            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => options.InitialWindowSize = value);
            StringAssert.Contains("Must be between 1 and 2147483647", ex.Message);
            Assert.AreEqual(Http2Options.DefaultInitialWindowSize, options.InitialWindowSize, "A rejected value leaves the option unchanged");
        }

        [Test]
        public void InitialWindowSize_One_IsAdvertised()
        {
            var options = new Http2Options { InitialWindowSize = 1 };
            var settings = Http2TestConveniences.ParseSettingsPayload(new Http2Settings(options).SerializeClientSettings());
            bool found = false;
            foreach (var (id, value) in settings)
            {
                if (id != Http2SettingId.InitialWindowSize)
                    continue;
                found = true;
                Assert.AreEqual(1u, value);
            }
            Assert.IsTrue(found);
        }

        // --- #681: the advertised MaxHeaderListSize is the enforced limit ---

        [Test]
        public void HeaderList_Above256KB_WithinConfiguredLimit_IsAccepted()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                // Default MaxDecodedHeaderBytes (256 KB) is below the advertised list size.
                var options = new Http2Options { MaxHeaderListSize = 512 * 1024 };
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, options);
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/big"));
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);

                string big = new string('a', 300 * 1024);
                var block = serverEncoder.Encode(new List<(string, string)>
                {
                    (":status", "200"),
                    ("x-big", big)
                }).ToArray();
                await WriteChunkedFieldBlockAsync(serverCodec, headers.StreamId, block, endStream: true, cts.Token);

                var result = await task;
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                Assert.AreEqual(big.Length, result.Headers.Get("x-big").Length);
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        [Test]
        public void HeaderList_AboveAdvertisedLimit_IsStreamErrorOnly()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                // Defaults: MaxHeaderListSize 64 KB advertised, hard limit 256 KB.
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/big"));
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);

                // Encoded above 64 KB (with or without Huffman), decoded below 256 KB.
                var block = serverEncoder.Encode(new List<(string, string)>
                {
                    (":status", "200"),
                    ("x-big", new string('a', 200 * 1024))
                }).ToArray();
                Assert.Greater(block.Length, 64 * 1024);
                await WriteChunkedFieldBlockAsync(serverCodec, headers.StreamId, block, endStream: true, cts.Token);

                var reset = await ReadMatchingFrameAsync(serverCodec,
                    f => f.Type == Http2FrameType.GoAway
                         || (f.Type == Http2FrameType.RstStream && f.StreamId == headers.StreamId), 5000);
                Assert.AreEqual(Http2FrameType.RstStream, reset.Type, "RFC 9113 Section 10.5.1: only the stream fails");
                Assert.AreEqual((uint)Http2ErrorCode.ProtocolError, ReadErrorCode(reset));

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(async () => await task);
                Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type);
                Assert.IsTrue(conn.IsAlive);

                // The HPACK state stayed in sync: the next request on the connection succeeds.
                var request2 = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/next"));
                var task2 = conn.SendRequestAsync(request2, new RequestContext(request2), cts.Token).AsTask();
                var headers2 = await ReadMatchingFrameAsync(serverCodec, f => f.Type == Http2FrameType.Headers, 5000);
                var ok = serverEncoder.Encode(new List<(string, string)> { (":status", "200") }).ToArray();
                await WriteFieldBlockAsync(serverCodec, Http2FrameType.Headers, headers2.StreamId,
                    Array.Empty<byte>(), ok, endStream: true, split: false, cts.Token);
                var result2 = await task2;
                Assert.AreEqual(HttpStatusCode.OK, result2.StatusCode);

                conn.Dispose();
            });
        }

        [Test]
        public void MaxHeaderListSize_IntMax_IsAdvertisedAsCeiling()
        {
            var options = new Http2Options { MaxHeaderListSize = int.MaxValue };
            var local = new Http2Settings(options);
            Assert.AreEqual(Http2Connection.MaxHeaderBlockBytesCeiling, local.MaxHeaderListSize,
                "The enforced list size (ApplyDecodedHeaders) is the clamped value");

            bool found = false;
            foreach (var (id, value) in Http2TestConveniences.ParseSettingsPayload(local.SerializeClientSettings()))
            {
                if (id != Http2SettingId.MaxHeaderListSize)
                    continue;
                found = true;
                Assert.AreEqual((uint)Http2Connection.MaxHeaderBlockBytesCeiling, value, "Advertised = enforced");
            }
            Assert.IsTrue(found);
        }

        [Test]
        public void MaxHeaderListSize_IntMax_HeaderBlockAboveCeiling_IsEnhanceYourCalm()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var options = new Http2Options { MaxHeaderListSize = int.MaxValue, MaxDecodedHeaderBytes = int.MaxValue };
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, options);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/flood"));
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);

                // One byte past the ceiling, in full-size frames: rejected on buffering, before any decode.
                var block = new byte[Http2Connection.MaxHeaderBlockBytesCeiling + 1];
                var writeTask = Task.Run(() =>
                    WriteChunkedFieldBlockAsync(serverCodec, headers.StreamId, block, endStream: false, cts.Token));

                var goaway = await ReadMatchingFrameAsync(serverCodec, f => f.Type == Http2FrameType.GoAway, 10000);
                Assert.AreEqual((uint)Http2ErrorCode.EnhanceYourCalm, ReadGoAwayErrorCode(goaway),
                    "CLAUDE.md section 3 / RFC 9113 Section 10.5.1: the buffered block stays bounded");

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(async () => await task);
                Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type, "#1754: a retry would meet the same limit");

                conn.Dispose();
                cts.Cancel();
                try
                {
                    await writeTask;
                }
                catch (Exception)
                {
                    // The client closed the connection while the flood was still being written.
                }
            });
        }

        private static Task WriteServerSettingsAsync(Http2FrameCodec codec, byte[] payload, CancellationToken ct)
        {
            return codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Settings,
                Flags = Http2FrameFlags.None,
                StreamId = 0,
                Payload = payload,
                Length = payload.Length
            }, ct);
        }

        // HEADERS plus CONTINUATION frames of at most 16384 bytes each.
        private static async Task WriteChunkedFieldBlockAsync(
            Http2FrameCodec codec, int streamId, byte[] block, bool endStream, CancellationToken ct)
        {
            const int maxFrame = 16384;
            int offset = 0;
            bool first = true;
            while (first || offset < block.Length)
            {
                int length = Math.Min(maxFrame, block.Length - offset);
                bool last = offset + length >= block.Length;
                var flags = last ? Http2FrameFlags.EndHeaders : Http2FrameFlags.None;
                if (first && endStream)
                    flags |= Http2FrameFlags.EndStream;

                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = first ? Http2FrameType.Headers : Http2FrameType.Continuation,
                    Flags = flags,
                    StreamId = streamId,
                    Payload = Slice(block, offset, length),
                    Length = length
                }, ct);
                offset += length;
                first = false;
            }
        }
    }
}
