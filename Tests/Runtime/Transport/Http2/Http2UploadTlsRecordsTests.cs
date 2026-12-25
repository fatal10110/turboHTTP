using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Tests.Transport.Tls;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1704: DATA frames and TLS records of a 1 MiB upload over the bundled BouncyCastle client. While more body
    /// follows, a DATA frame with its 9-byte header fills whole records (RFC 8446 Section 5.1: at most 2^14 of
    /// plaintext each), and a read of a streamed body ends at a frame boundary, so no read leaves a small tail
    /// frame. The send windows are opened up front, so only MAX_FRAME_SIZE limits a frame.
    /// </summary>
    [TestFixture]
    public sealed class Http2UploadTlsRecordsTests
    {
        private const int BodyBytes = 1024 * 1024;
        private const int RecordPlaintextBytes = 16384;
        private const int FrameHeaderBytes = 9;

        public enum BodyKind
        {
            Buffered,
            StreamedKnownLength,
            StreamedUnknownLength
        }

        [Test]
        public void DefaultMaxFrameSize_TakesOneRecordPerDataFrame([Values] BodyKind kind)
        {
            // 64 frames of 16375 bytes and the rest.
            AssertUpload(kind, maxFrameSize: 16384, fullFramePayload: 16375, fullFrames: 64, records: 65);
        }

        [TestCase(BodyKind.Buffered, 65527, 16)]
        // The default 32 KiB send buffer, not the frame size, limits these frames: two records each.
        [TestCase(BodyKind.StreamedKnownLength, 32759, 32)]
        [TestCase(BodyKind.StreamedUnknownLength, 32759, 32)]
        public void LargerMaxFrameSize_FillsWholeRecords(BodyKind kind, int fullFramePayload, int fullFrames)
        {
            AssertUpload(kind, maxFrameSize: 65536, fullFramePayload, fullFrames, records: 65);
        }

        private static void AssertUpload(
            BodyKind kind, int maxFrameSize, int fullFramePayload, int fullFrames, int records)
        {
            AssertAsync.Run(async () =>
            {
                var peer = new UploadPeer(maxFrameSize);
                using var server = BouncyCastleLoopbackServer.TryStartTlsAsync(peer.ServeAsync);
                if (server == null)
                {
                    TestRequirements.IgnoreEnvironment(
                        "The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
                    return;
                }

                // After the server: loading the test certificate registers the test trust anchor.
                var provider = BouncyCastleLoopbackServer.GetProviderOrFail();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var cancelPeer = cts.Token.Register(peer.Cancel);
                var recorder = new TlsRecordRecorder(await BouncyCastleLoopbackServer.ConnectAsync(server.Port));
                var tls = await provider.WrapAsync(recorder, "localhost", Array.Empty<string>(), cts.Token);
                using var connection = new Http2Connection(
                    tls.SecureStream, new Http2Options(), new StreamingOptions());
                await connection.InitializeAndAwaitSettingsAckAsync(cts.Token);
                await peer.WindowsOpen;

                recorder.StartRecording();
                using var request = CreateUpload(kind);
                using var response = await connection.SendRequestAsync(request, new RequestContext(request), cts.Token);
                int recordsWritten = recorder.StopRecordingAndCountRecords();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsNull(server.HandlerError);
                Assert.AreEqual(Http2FrameType.Headers, peer.RequestFrames[0].Type);
                var data = peer.RequestFrames.Skip(1).ToList();
                Assert.IsTrue(data.All(frame => frame.Type == Http2FrameType.Data), "only DATA follows HEADERS");
                string measured = $"{data.Count} DATA frames in {recordsWritten - 1} TLS records";
                TestContext.WriteLine($"{kind}, MAX_FRAME_SIZE {maxFrameSize}: {measured}");

                var expected = Enumerable.Repeat(fullFramePayload, fullFrames).ToList();
                expected.Add(BodyBytes - fullFrames * fullFramePayload);
                if (kind == BodyKind.StreamedUnknownLength)
                {
                    expected.Add(0); // the end of the body is known only after the last read: an empty END_STREAM frame
                    records++;
                }

                CollectionAssert.AreEqual(expected, data.Select(frame => frame.Length), measured);
                Assert.AreEqual(0, (fullFramePayload + FrameHeaderBytes) % RecordPlaintextBytes, "test premise");
                Assert.AreEqual(1 + records, recordsWritten, "TLS records of HEADERS and the DATA frames");
                Assert.AreEqual(data.Count - 1, data.FindIndex(frame => frame.EndStream), "END_STREAM is on the last frame");
            });
        }

        private static UHttpRequest CreateUpload(BodyKind kind)
        {
            var body = new byte[BodyBytes];
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://localhost/upload"));
            return kind == BodyKind.Buffered
                ? request.WithBody(body)
                : request.WithStreamBody(
                    new MemoryStream(body), kind == BodyKind.StreamedKnownLength ? body.Length : (long?)null);
        }

        /// <summary>
        /// The server side: opens both send windows for the whole body, records the frames of one request and
        /// answers it with 200.
        /// </summary>
        private sealed class UploadPeer
        {
            private readonly int _maxFrameSize;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly TaskCompletionSource<bool> _windowsOpen =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal UploadPeer(int maxFrameSize) => _maxFrameSize = maxFrameSize;

            /// <summary>Complete once the client acknowledged everything the peer sent before the request.</summary>
            internal Task WindowsOpen => _windowsOpen.Task;

            /// <summary>The request's frames; read them after its response has arrived.</summary>
            internal List<(Http2FrameType Type, int Length, bool EndStream)> RequestFrames { get; } =
                new List<(Http2FrameType Type, int Length, bool EndStream)>();

            internal void Cancel()
            {
                _cts.Cancel();
                _windowsOpen.TrySetCanceled();
            }

            internal async Task ServeAsync(Stream stream)
            {
                try
                {
                    await BouncyCastleLoopbackServer.ReadExactAsync(stream, new byte[24], 24); // connection preface
                    var codec = new Http2FrameCodec(stream);
                    await WriteAsync(codec, Http2FrameType.Settings, 0, Settings(
                        (Http2SettingId.InitialWindowSize, 2 * BodyBytes), (Http2SettingId.MaxFrameSize, _maxFrameSize)));
                    await WriteAsync(codec, Http2FrameType.Settings, 0, Array.Empty<byte>(), Http2FrameFlags.Ack);
                    await WriteAsync(codec, Http2FrameType.WindowUpdate, 0, BigEndian(2 * BodyBytes));
                    // The client acknowledges SETTINGS in order, so its second ACK covers the WINDOW_UPDATE too.
                    await WriteAsync(codec, Http2FrameType.Settings, 0, Array.Empty<byte>());
                    for (int acks = 0; acks < 2;)
                    {
                        var frame = await codec.ReadFrameAsync(_maxFrameSize, _cts.Token);
                        if (frame.Type == Http2FrameType.Settings && frame.HasFlag(Http2FrameFlags.Ack))
                            acks++;
                    }

                    _windowsOpen.TrySetResult(true);

                    int streamId;
                    bool endStream;
                    do
                    {
                        var frame = await codec.ReadFrameAsync(_maxFrameSize, _cts.Token);
                        streamId = frame.StreamId;
                        endStream = frame.HasFlag(Http2FrameFlags.EndStream);
                        RequestFrames.Add((frame.Type, frame.Length, endStream));
                    }
                    while (!endStream);

                    // 0x88: the indexed field ":status: 200" (RFC 7541 Appendix A).
                    await WriteAsync(codec, Http2FrameType.Headers, streamId, new byte[] { 0x88 },
                        Http2FrameFlags.EndHeaders | Http2FrameFlags.EndStream);
                    await BouncyCastleLoopbackServer.DrainUntilClosedAsync(stream);
                }
                catch (Exception ex)
                {
                    _windowsOpen.TrySetException(ex);
                    throw;
                }
            }

            private Task WriteAsync(
                Http2FrameCodec codec, Http2FrameType type, int streamId, byte[] payload,
                Http2FrameFlags flags = Http2FrameFlags.None) =>
                codec.WriteFrameAsync(type, flags, streamId, payload, _cts.Token);

            private static byte[] Settings(params (Http2SettingId Id, int Value)[] settings) =>
                settings.SelectMany(s => new[] { (byte)((int)s.Id >> 8), (byte)s.Id }.Concat(BigEndian(s.Value))).ToArray();

            private static byte[] BigEndian(int value) =>
                new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
        }
    }
}
