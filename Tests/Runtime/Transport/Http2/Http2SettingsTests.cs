using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    [TestFixture]
    public class Http2SettingsTests
    {
        [Test]
        public void Default_MaxHeaderListSize_Is64KB()
        {
            var settings = new Http2Settings();
            Assert.AreEqual(64 * 1024, settings.MaxHeaderListSize);
        }

        [Test]
        public void SerializeClientSettings_IncludesMaxHeaderListSize()
        {
            var settings = new Http2Settings(new Http2Options());
            var payload = settings.SerializeClientSettings();

            // 4 settings x 6 bytes each = 24 bytes: MAX_FRAME_SIZE at its default 16384 is not sent.
            Assert.AreEqual(24, payload.Length);

            // Third setting: InitialWindowSize (0x0004) = 1 MiB
            int initialWindowOffset = 12;
            var initialWindowId = (Http2SettingId)((payload[initialWindowOffset] << 8) | payload[initialWindowOffset + 1]);
            uint initialWindowValue = ((uint)payload[initialWindowOffset + 2] << 24) | ((uint)payload[initialWindowOffset + 3] << 16) |
                                      ((uint)payload[initialWindowOffset + 4] << 8) | payload[initialWindowOffset + 5];

            Assert.AreEqual(Http2SettingId.InitialWindowSize, initialWindowId);
            Assert.AreEqual(1024u * 1024u, initialWindowValue);

            // Fourth setting: MaxHeaderListSize (0x0006) = 65536
            int maxHeaderListOffset = 18;
            var maxHeaderListId = (Http2SettingId)((payload[maxHeaderListOffset] << 8) | payload[maxHeaderListOffset + 1]);
            uint maxHeaderListValue = ((uint)payload[maxHeaderListOffset + 2] << 24) | ((uint)payload[maxHeaderListOffset + 3] << 16) |
                                      ((uint)payload[maxHeaderListOffset + 4] << 8) | payload[maxHeaderListOffset + 5];

            Assert.AreEqual(Http2SettingId.MaxHeaderListSize, maxHeaderListId);
            Assert.AreEqual(64u * 1024u, maxHeaderListValue);
        }

        [Test]
        public void Apply_ClampsUintSettingsToIntMax()
        {
            var settings = new Http2Settings();
            uint tooLarge = (uint)int.MaxValue + 1u;

            settings.Apply(Http2SettingId.HeaderTableSize, tooLarge);
            settings.Apply(Http2SettingId.MaxConcurrentStreams, uint.MaxValue);
            settings.Apply(Http2SettingId.MaxHeaderListSize, tooLarge);

            Assert.AreEqual(int.MaxValue, settings.HeaderTableSize);
            Assert.AreEqual(int.MaxValue, settings.MaxConcurrentStreams);
            Assert.AreEqual(int.MaxValue, settings.MaxHeaderListSize);
        }

        // --- #727: the configured MAX_CONCURRENT_STREAMS and MAX_FRAME_SIZE go on the wire ---

        [Test]
        public void SerializeClientSettings_DefaultOptions_Sends100Streams_AndNoMaxFrameSize()
        {
            var parsed = Http2TestConveniences.ParseSettingsPayload(new Http2Settings(new Http2Options()).SerializeClientSettings());

            CollectionAssert.AreEqual(new[] { 100u }, ValuesOf(parsed, Http2SettingId.MaxConcurrentStreams));
            CollectionAssert.IsEmpty(ValuesOf(parsed, Http2SettingId.MaxFrameSize),
                "the 16384 default is implied when MAX_FRAME_SIZE is absent (RFC 9113 Section 6.5.2)");
        }

        [Test]
        public void InitializeAsync_SettingsFrame_CarriesConfiguredStreamsAndFrameSize()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var options = new Http2Options { MaxConcurrentStreams = 7, MaxFrameSize = 32768 };
                var duplex = new TestDuplexStream();
                var conn = new Http2Connection(duplex.ClientStream, options, new StreamingOptions());
                try
                {
                    var initTask = conn.InitializeAndAwaitSettingsAckAsync(cts.Token);
                    var serverCodec = await ReadPrefaceAsync(duplex, cts.Token);

                    var settingsFrame = await serverCodec.ReadFrameAsync(16384, cts.Token);
                    Assert.AreEqual(Http2FrameType.Settings, settingsFrame.Type);
                    Assert.IsFalse(settingsFrame.HasFlag(Http2FrameFlags.Ack));
                    var parsed = Http2Settings.ParsePayload(settingsFrame.Payload, settingsFrame.Length);

                    CollectionAssert.AreEqual(new[] { 7u }, ValuesOf(parsed, Http2SettingId.MaxConcurrentStreams));
                    CollectionAssert.AreEqual(new[] { 32768u }, ValuesOf(parsed, Http2SettingId.MaxFrameSize));

                    await WriteSettingsAsync(serverCodec, ack: false, cts.Token);
                    await WriteSettingsAsync(serverCodec, ack: true, cts.Token);
                    await initTask;
                }
                finally
                {
                    conn.Dispose();
                }
            });
        }

        [Test]
        public void ReadLoop_FrameAboveDefault_BeforeSettingsAck_IsFrameSizeError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var duplex = new TestDuplexStream();
                var conn = new Http2Connection(
                    duplex.ClientStream, new Http2Options { MaxFrameSize = 32768 }, new StreamingOptions());
                try
                {
                    var initTask = conn.InitializeAndAwaitSettingsAckAsync(cts.Token);
                    var serverCodec = await ReadPrefaceAsync(duplex, cts.Token);
                    await serverCodec.ReadFrameAsync(16384, cts.Token); // client SETTINGS, not yet ACKed

                    await WriteSettingsAsync(serverCodec, ack: false, cts.Token);
                    // 20,000 bytes: within the configured 32768, above the 16384 the server may assume
                    // until it ACKs (RFC 9113 Section 4.2).
                    await WriteUnknownFrameAsync(serverCodec, 20000, cts.Token);

                    uint errorCode = await Http2TestSync.ReadGoAwayErrorCodeAsync(serverCodec);
                    Assert.AreEqual((uint)Http2ErrorCode.FrameSizeError, errorCode);

                    Exception initFailure = null;
                    try
                    {
                        await initTask;
                    }
                    catch (Exception ex)
                    {
                        initFailure = ex;
                    }
                    Assert.IsNotNull(initFailure, "initialization must fail with the connection");
                }
                finally
                {
                    conn.Dispose();
                }
            });
        }

        [Test]
        public void ReadLoop_FrameAboveDefault_AfterSettingsAck_IsAccepted()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var duplex = new TestDuplexStream();
                var conn = new Http2Connection(
                    duplex.ClientStream, new Http2Options { MaxFrameSize = 32768 }, new StreamingOptions());
                try
                {
                    var initTask = conn.InitializeAndAwaitSettingsAckAsync(cts.Token);
                    var serverCodec = await ReadPrefaceAsync(duplex, cts.Token);
                    await serverCodec.ReadFrameAsync(16384, cts.Token);

                    await WriteSettingsAsync(serverCodec, ack: false, cts.Token);
                    await WriteSettingsAsync(serverCodec, ack: true, cts.Token);
                    await initTask;

                    // Unknown frame types are ignored (RFC 9113 Section 5.5); the PING barrier proves the
                    // read loop consumed it without a connection error.
                    await WriteUnknownFrameAsync(serverCodec, 20000, cts.Token);
                    await Http2TestSync.ReadLoopBarrierAsync(serverCodec, cts.Token);
                    Assert.IsTrue(conn.IsAlive, "a frame within the acknowledged MAX_FRAME_SIZE is accepted");

                    // Above the acknowledged size is still a connection error.
                    await WriteUnknownFrameAsync(serverCodec, 32769, cts.Token);
                    uint errorCode = await Http2TestSync.ReadGoAwayErrorCodeAsync(serverCodec);
                    Assert.AreEqual((uint)Http2ErrorCode.FrameSizeError, errorCode);
                }
                finally
                {
                    conn.Dispose();
                }
            });
        }

        private static uint[] ValuesOf(List<(Http2SettingId Id, uint Value)> parsed, Http2SettingId id)
        {
            return parsed.Where(s => s.Id == id).Select(s => s.Value).ToArray();
        }

        private static async Task<Http2FrameCodec> ReadPrefaceAsync(TestDuplexStream duplex, CancellationToken ct)
        {
            var preface = new byte[24];
            int read = 0;
            while (read < preface.Length)
            {
                int n = await duplex.ServerStream.ReadAsync(preface, read, preface.Length - read, ct);
                if (n == 0)
                    throw new InvalidOperationException("client closed before the connection preface");
                read += n;
            }

            return new Http2FrameCodec(duplex.ServerStream);
        }

        private static Task WriteSettingsAsync(Http2FrameCodec serverCodec, bool ack, CancellationToken ct)
        {
            return serverCodec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Settings,
                Flags = ack ? Http2FrameFlags.Ack : Http2FrameFlags.None,
                StreamId = 0,
                Payload = Array.Empty<byte>(),
                Length = 0
            }, ct);
        }

        private static Task WriteUnknownFrameAsync(Http2FrameCodec serverCodec, int length, CancellationToken ct)
        {
            return serverCodec.WriteFrameAsync(new Http2Frame
            {
                Type = (Http2FrameType)0xEE,
                Flags = Http2FrameFlags.None,
                StreamId = 0,
                Payload = new byte[length],
                Length = length
            }, ct);
        }
    }
}
