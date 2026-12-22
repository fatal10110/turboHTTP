using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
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
                var recorder = new WriteRecorder(await BouncyCastleLoopbackServer.ConnectAsync(server.Port));
                var tls = await provider.WrapAsync(recorder, "localhost", Array.Empty<string>(), cts.Token);
                using var secure = tls.SecureStream;
                recorder.StartRecording();

                await new Http2FrameCodec(secure).WriteFrameAsync(
                    (Http2FrameType)frameType, Http2FrameFlags.None, 1, new byte[payloadLength], cts.Token);

                Assert.AreEqual(expectedRecords, CountApplicationDataRecords(recorder.StopRecording()));
            });
        }

        private static int CountApplicationDataRecords(byte[] ciphertext)
        {
            const int recordHeaderBytes = 5;
            const byte applicationData = 23;
            int records = 0;
            int offset = 0;
            while (offset < ciphertext.Length)
            {
                Assert.AreEqual(applicationData, ciphertext[offset], "only application data follows the handshake");
                offset += recordHeaderBytes + ((ciphertext[offset + 3] << 8) | ciphertext[offset + 4]);
                records++;
            }

            Assert.AreEqual(ciphertext.Length, offset, "the capture ends at a record boundary");
            return records;
        }

        /// <summary>Forwards to the inner stream and, while recording, keeps a copy of the bytes written.</summary>
        private sealed class WriteRecorder : Stream
        {
            private readonly Stream _inner;
            private readonly object _gate = new object();
            private MemoryStream _recorded;

            internal WriteRecorder(Stream inner) => _inner = inner;

            internal void StartRecording()
            {
                lock (_gate)
                    _recorded = new MemoryStream();
            }

            internal byte[] StopRecording()
            {
                lock (_gate)
                {
                    var bytes = _recorded.ToArray();
                    _recorded = null;
                    return bytes;
                }
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                _inner.ReadAsync(buffer, offset, count, ct);

            public override void Write(byte[] buffer, int offset, int count)
            {
                Record(new ReadOnlySpan<byte>(buffer, offset, count));
                _inner.Write(buffer, offset, count);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                Record(new ReadOnlySpan<byte>(buffer, offset, count));
                return _inner.WriteAsync(buffer, offset, count, ct);
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            {
                Record(buffer.Span);
                return _inner.WriteAsync(buffer, ct);
            }

            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();
                base.Dispose(disposing);
            }

            private void Record(ReadOnlySpan<byte> bytes)
            {
                lock (_gate)
                    _recorded?.Write(bytes);
            }
        }
    }
}
