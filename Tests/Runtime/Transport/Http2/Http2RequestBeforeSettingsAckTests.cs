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
    /// #714: requests go out as soon as the client preface and SETTINGS are written (RFC 9113 Section 3.4).
    /// The SETTINGS ACK deadline (Section 6.5.3) runs in the background, and the server's SETTINGS apply to
    /// the streams already open when they arrive (Sections 6.5.2, 6.9.2).
    /// </summary>
    [TestFixture]
    public class Http2RequestBeforeSettingsAckTests
    {
        [Test]
        public void Request_IsWrittenBeforeTheServerSentAnything_AndCompletesBeforeTheAck()
        {
            Run(async (peer, ct) =>
            {
                // The server has not written a byte: neither its SETTINGS nor the ACK of ours.
                var response = peer.SendAsync(HttpMethod.POST, "/first", new byte[] { 1, 2, 3 }, ct);
                int streamId = await peer.ReadHeadersAsync(ct);
                Assert.IsFalse(peer.Connection.SettingsAcknowledged.IsCompleted);

                await peer.WriteSettingsAsync(ct);
                await peer.RespondAsync(streamId, ct);
                using (var result = await response)
                    Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                Assert.IsFalse(peer.Connection.SettingsAcknowledged.IsCompleted);

                await peer.WriteSettingsAckAsync(ct);
                Assert.IsTrue(await peer.Connection.SettingsAcknowledged);
                peer.Connection.FailIfSettingsNotAcknowledged();
                Assert.IsTrue(peer.Connection.IsAlive, "the deadline has no effect once the ACK arrived");
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MissingAck_AtTheDeadline_FailsTheConnection_AndItsOpenStreamsAsReplayable(bool serverSettingsArrived)
        {
            Run(async (peer, ct) =>
            {
                var response = peer.SendAsync(HttpMethod.GET, "/open", null, ct);
                await peer.ReadHeadersAsync(ct);
                if (serverSettingsArrived)
                {
                    await peer.WriteSettingsAsync(ct);
                    await Http2TestSync.ReadLoopBarrierAsync(peer.Codec, ct);
                }

                peer.Connection.FailIfSettingsNotAcknowledged();

                var error = await TestHelpers.AssertThrowsInstanceOfAsync<Http2RetryableRequestException>(() => response);
                Assert.IsFalse(error.RequestNotProcessed, "the request was sent: only an idempotent one is replayed");
                Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
                StringAssert.Contains("SETTINGS ACK timeout", error.HttpError.Message);
                Assert.IsFalse(peer.Connection.IsAlive);
                Assert.IsFalse(await peer.Connection.SettingsAcknowledged);
                // Without the server's SETTINGS it is a failed dial, with them a failed HTTP/2 connection.
                Assert.AreEqual(serverSettingsArrived, peer.Connection.HandshakeFailure == null);
            });
        }

        [Test]
        public void MissingAck_BackgroundDeadline_ClosesTheIdleConnection()
        {
            Run(async (peer, ct) =>
            {
                await peer.WriteSettingsAsync(ct);

                // Nothing but the deadline (shortened) can end the connection; the test only awaits that.
                Assert.IsFalse(await peer.Connection.SettingsAcknowledged);
                Assert.IsFalse(peer.Connection.IsAlive);
                Assert.AreEqual((uint)Http2ErrorCode.NoError, await Http2TestSync.ReadGoAwayErrorCodeAsync(peer.Codec));
            }, settingsAckTimeoutMilliseconds: 50);
        }

        [Test]
        public void PeerClosesAtOnce_FailsTheHandshakeWithANetworkError()
        {
            Run(async (peer, ct) =>
            {
                peer.CloseServerSide();

                Assert.IsFalse(await peer.Connection.SettingsAcknowledged);
                Assert.AreEqual(UHttpErrorType.NetworkError, peer.Connection.HandshakeFailure.Type);

                // The later dispose does not replace the cause.
                var cause = peer.Connection.HandshakeFailure;
                peer.Connection.Dispose();
                Assert.AreSame(cause, peer.Connection.HandshakeFailure);
            });
        }

        [Test]
        public void LaterLowerInitialWindow_AppliesToTheStreamAlreadyOpen()
        {
            Run(async (peer, ct) =>
            {
                const int defaultWindow = Http2Constants.DefaultInitialWindowSize;
                const int laterWindow = 1000;
                var response = peer.SendAsync(HttpMethod.POST, "/upload", new byte[defaultWindow + 500], ct);
                int streamId = await peer.ReadHeadersAsync(ct);
                await peer.ReadDataAsync(defaultWindow, ct);

                // RFC 9113 Section 6.9.2: the open stream's window goes from 0 to 1000 - 65535.
                await peer.WriteSettingsAsync(ct, (Http2SettingId.InitialWindowSize, laterWindow));
                await peer.WriteSettingsAckAsync(ct);
                await peer.WriteWindowUpdateAsync(0, defaultWindow, ct);
                await peer.WriteWindowUpdateAsync(streamId, defaultWindow - laterWindow, ct);
                await Http2TestSync.ReadLoopBarrierAsync(peer.Codec, ct); // the window is 0 again

                // With the old window still in force, all 500 bytes would have been sent by now.
                await peer.WriteWindowUpdateAsync(streamId, 100, ct);
                var data = await peer.ReadFrameAsync(Http2FrameType.Data, ct);
                Assert.AreEqual(100, data.Length);
                Assert.IsFalse(data.HasFlag(Http2FrameFlags.EndStream));

                await peer.WriteWindowUpdateAsync(streamId, 400, ct);
                await peer.ReadDataAsync(400, ct);
                await peer.RespondAsync(streamId, ct);
                using var result = await response;
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            });
        }

        [Test]
        public void LaterLowerMaxConcurrentStreams_KeepsOpenStreams_AndHoldsNewOnes()
        {
            Run(async (peer, ct) =>
            {
                var first = peer.SendAsync(HttpMethod.GET, "/1", null, ct);
                int firstId = await peer.ReadHeadersAsync(ct);
                var second = peer.SendAsync(HttpMethod.GET, "/2", null, ct);
                int secondId = await peer.ReadHeadersAsync(ct);

                await peer.WriteSettingsAsync(ct, (Http2SettingId.MaxConcurrentStreams, 1));
                await peer.WriteSettingsAckAsync(ct);
                await Http2TestSync.ReadLoopBarrierAsync(peer.Codec, ct);

                // Two streams are open above the limit of one: a new request waits for both.
                var third = peer.SendAsync(HttpMethod.GET, "/3", null, ct);
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => peer.Connection.QueuedAdmissionCount == 1, "the third request was not queued");

                await peer.RespondAsync(firstId, ct);
                using (var result = await first)
                    Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                await Http2TestSync.ReadLoopBarrierAsync(peer.Codec, ct);
                Assert.AreEqual(1, peer.Connection.QueuedAdmissionCount, "the limit is still reached");

                await peer.RespondAsync(secondId, ct);
                using (var result = await second)
                    Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                await peer.RespondAsync(await peer.ReadHeadersAsync(ct), ct);
                using (var result = await third)
                    Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            });
        }

        [Test]
        public void Burst_BeforeServerSettings_StaysAtTheRecommendedMinimum_UntilTheyArrive()
        {
            Run(async (peer, ct) =>
            {
                const int limit = Http2Connection.MaxConcurrentStreamsBeforeServerSettings;
                var responses = new List<Task<UHttpResponse>>();
                for (int i = 0; i <= limit; i++)
                    responses.Add(peer.SendAsync(HttpMethod.GET, "/" + i, null, ct));

                var streamIds = new List<int>();
                for (int i = 0; i < limit; i++)
                    streamIds.Add(await peer.ReadHeadersAsync(ct));
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => peer.Connection.QueuedAdmissionCount == 1, "the request above the limit was not queued");

                // SETTINGS without MAX_CONCURRENT_STREAMS: no limit from here on (RFC 9113 Section 6.5.2).
                await peer.WriteSettingsAsync(ct);
                streamIds.Add(await peer.ReadHeadersAsync(ct));

                foreach (int streamId in streamIds)
                    await peer.RespondAsync(streamId, ct);
                foreach (var response in responses)
                {
                    using var result = await response;
                    Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                }
            });
        }

        private static void Run(Func<Peer, CancellationToken, Task> test, int settingsAckTimeoutMilliseconds = 60_000)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var peer = await Peer.ConnectAsync(settingsAckTimeoutMilliseconds, cts.Token);
                await test(peer, cts.Token);
            });
        }

        /// <summary>
        /// A connection whose <see cref="Http2Connection.InitializeAsync"/> completed while the server only read
        /// the client preface and SETTINGS; the test writes everything the server says.
        /// </summary>
        private sealed class Peer : IDisposable
        {
            private readonly TestDuplexStream _duplex;

            private Peer(TestDuplexStream duplex, Http2Connection connection)
            {
                _duplex = duplex;
                Connection = connection;
                Codec = new Http2FrameCodec(duplex.ServerStream);
            }

            public Http2Connection Connection { get; }
            public Http2FrameCodec Codec { get; }

            public static async Task<Peer> ConnectAsync(int settingsAckTimeoutMilliseconds, CancellationToken ct)
            {
                var duplex = new TestDuplexStream();
                var peer = new Peer(duplex, new Http2Connection(
                    duplex.ClientStream,
                    new Http2Options { PingInterval = TimeSpan.Zero },
                    new StreamingOptions(),
                    new Http2Connection.TestTuning { SettingsAckTimeoutMilliseconds = settingsAckTimeoutMilliseconds }));
                await peer.Connection.InitializeAsync(ct);

                var preface = new byte[Http2Constants.ConnectionPreface.Length];
                int read = 0;
                while (read < preface.Length)
                {
                    int n = await duplex.ServerStream.ReadAsync(preface, read, preface.Length - read, ct);
                    if (n == 0)
                        throw new IOException("closed before the preface");
                    read += n;
                }

                var settings = await peer.Codec.ReadFrameAsync(16384, ct);
                Assert.AreEqual(Http2FrameType.Settings, settings.Type);
                return peer;
            }

            public Task<UHttpResponse> SendAsync(HttpMethod method, string path, byte[] body, CancellationToken ct)
            {
                var request = new UHttpRequest(method, new Uri("https://early.example.com" + path), body: body);
                return Connection.SendRequestAsync(request, new RequestContext(request), ct).AsTask();
            }

            public async Task<Http2Frame> ReadFrameAsync(Http2FrameType type, CancellationToken ct)
            {
                while (true)
                {
                    var frame = await Codec.ReadFrameAsync(16384, ct);
                    if (frame.Type == type)
                        return frame;
                }
            }

            public async Task<int> ReadHeadersAsync(CancellationToken ct) =>
                (await ReadFrameAsync(Http2FrameType.Headers, ct)).StreamId;

            public async Task ReadDataAsync(int length, CancellationToken ct)
            {
                while (length > 0)
                    length -= (await ReadFrameAsync(Http2FrameType.Data, ct)).Length;
                Assert.AreEqual(0, length, "more DATA than the window allows");
            }

            public Task WriteSettingsAsync(CancellationToken ct, params (Http2SettingId Id, int Value)[] settings)
            {
                var payload = new byte[settings.Length * 6];
                for (int i = 0; i < settings.Length; i++)
                {
                    payload[i * 6] = (byte)((int)settings[i].Id >> 8);
                    payload[i * 6 + 1] = (byte)settings[i].Id;
                    WriteInt32(payload, i * 6 + 2, settings[i].Value);
                }

                return WriteAsync(Http2FrameType.Settings, Http2FrameFlags.None, 0, payload, ct);
            }

            public Task WriteSettingsAckAsync(CancellationToken ct) =>
                WriteAsync(Http2FrameType.Settings, Http2FrameFlags.Ack, 0, Array.Empty<byte>(), ct);

            public Task WriteWindowUpdateAsync(int streamId, int increment, CancellationToken ct)
            {
                var payload = new byte[4];
                WriteInt32(payload, 0, increment);
                return WriteAsync(Http2FrameType.WindowUpdate, Http2FrameFlags.None, streamId, payload, ct);
            }

            public Task RespondAsync(int streamId, CancellationToken ct) => WriteAsync(
                Http2FrameType.Headers,
                Http2FrameFlags.EndHeaders | Http2FrameFlags.EndStream,
                streamId,
                Http2CodecTestConveniences.EncodeHeaderBlock(new List<(string, string)> { (":status", "200") }),
                ct);

            public void CloseServerSide() => _duplex.ServerStream.Dispose();

            public void Dispose()
            {
                Connection.Dispose();
                _duplex.ClientStream.Dispose();
                _duplex.ServerStream.Dispose();
            }

            private Task WriteAsync(
                Http2FrameType type, Http2FrameFlags flags, int streamId, byte[] payload, CancellationToken ct) =>
                Codec.WriteFrameAsync(new Http2Frame
                {
                    Type = type,
                    Flags = flags,
                    StreamId = streamId,
                    Payload = payload,
                    Length = payload.Length
                }, ct);

            private static void WriteInt32(byte[] target, int offset, int value)
            {
                target[offset] = (byte)(value >> 24);
                target[offset + 1] = (byte)(value >> 16);
                target[offset + 2] = (byte)(value >> 8);
                target[offset + 3] = (byte)value;
            }
        }
    }
}
