using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Tests.Transport.Tls;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #720: TLS records per HTTP/2 frame, counted in the ciphertext the bundled BouncyCastle client writes to
    /// its socket. A frame takes as few records as its bytes allow (RFC 8446 Section 5.1: at most 2^14 of
    /// plaintext each): one, unless the frame with its 9-byte header is larger than that.
    /// </summary>
    [TestFixture]
    public sealed class Http2TlsRecordsPerFrameTests
    {
        private const int RecordPlaintextBytes = 16384;
        private const int FrameHeaderBytes = 9;

        [TestCase((int)Http2FrameType.Settings, 0, 1)]
        [TestCase((int)Http2FrameType.WindowUpdate, 4, 1)]
        [TestCase((int)Http2FrameType.Headers, 300, 1)]
        [TestCase((int)Http2FrameType.Data, 777, 1)]
        [TestCase((int)Http2FrameType.Data, RecordPlaintextBytes - FrameHeaderBytes, 1)]
        [TestCase((int)Http2FrameType.Data, RecordPlaintextBytes, 2)]
        [TestCase((int)Http2FrameType.Data, 40000, 3)]
        public void Frame_TakesTheFewestTlsRecords(int frameType, int payloadLength, int expectedRecords)
        {
            AssertAsync.Run(async () =>
            {
                using var server = BouncyCastleLoopbackServer.TryStartTlsAsync(
                    BouncyCastleLoopbackServer.DrainUntilClosedAsync);
                if (server == null)
                {
                    TestRequirements.IgnoreEnvironment(
                        "The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
                    return;
                }

                // After the server: loading the test certificate registers the test trust anchor.
                var provider = BouncyCastleLoopbackServer.GetProviderOrFail();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var recorder = new TlsRecordRecorder(await BouncyCastleLoopbackServer.ConnectAsync(server.Port));
                var tls = await provider.WrapAsync(recorder, "localhost", Array.Empty<string>(), cts.Token);
                using var secure = tls.SecureStream;
                recorder.StartRecording();

                await new Http2FrameCodec(secure).WriteFrameAsync(
                    (Http2FrameType)frameType, Http2FrameFlags.None, 1, new byte[payloadLength], cts.Token);

                Assert.AreEqual(expectedRecords, recorder.StopRecordingAndCountRecords());
            });
        }
    }
}
