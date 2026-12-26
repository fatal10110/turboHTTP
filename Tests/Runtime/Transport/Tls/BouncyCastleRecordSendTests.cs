using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #908: a full TLS record (2^14 bytes of plaintext, RFC 8446 section 5.1, plus the record overhead)
    /// leaves in one SAEA send operation, not in a 16384-byte send and a tail of about 25 bytes.
    /// </summary>
    [TestFixture]
    public class BouncyCastleRecordSendTests
    {
        private const int OneMiB = 1024 * 1024;

        // 16384: an HTTP/1.1 body copy or a full HTTP/2 slice. 16393: an HTTP/2 DATA frame of the default
        // SETTINGS_MAX_FRAME_SIZE written with its 9-byte header (Http2FrameCodec.WriteFrameAsync).
        [TestCase(16384)]
        [TestCase(16393)]
        public void Saea_Upload_SendsEachWriteOfAFullRecordInOneOperation(int writeBytes)
        {
            BouncyCastleStreamHarness.RunWithServer(BouncyCastleStreamHarness.Drain, async (provider, port) =>
            {
                var hooks = new SocketChannelHooks();
                var channel = await BouncyCastleStreamHarness.ConnectSaeaAsync(port, new SocketChannelOptions(observer: hooks));
                using var secure = await BouncyCastleStreamHarness.HandshakeAsync(provider, new SocketChannelStream(channel));

                int sends = 0;
                hooks.SendResult = () => Interlocked.Increment(ref sends);

                var data = new byte[writeBytes];
                const int Writes = OneMiB / 16384;
                for (int i = 0; i < Writes; i++)
                    await secure.WriteAsync(data, 0, data.Length, CancellationToken.None);

                TestContext.WriteLine($"[#908] SAEA send operations for {Writes} writes of {writeBytes} bytes: {Volatile.Read(ref sends)}");
                Assert.AreEqual(Writes, Volatile.Read(ref sends), "One send operation per full-record write.");
            });
        }

        [Test]
        public void Saea_OneLargeWrite_SendsOneOperationPerRecord()
        {
            BouncyCastleStreamHarness.RunWithServer(BouncyCastleStreamHarness.Drain, async (provider, port) =>
            {
                var hooks = new SocketChannelHooks();
                var channel = await BouncyCastleStreamHarness.ConnectSaeaAsync(port, new SocketChannelOptions(observer: hooks));
                using var secure = await BouncyCastleStreamHarness.HandshakeAsync(provider, new SocketChannelStream(channel));

                int sends = 0;
                hooks.SendResult = () => Interlocked.Increment(ref sends);
                await secure.WriteAsync(new byte[OneMiB], 0, OneMiB, CancellationToken.None);

                TestContext.WriteLine($"[#908] SAEA send operations for one 1 MiB write: {Volatile.Read(ref sends)}");
                Assert.AreEqual(OneMiB / 16384, Volatile.Read(ref sends), "One send operation per record.");
            });
        }

        // The records on the wire do not depend on how they are grouped into inner writes: 2^14 bytes of
        // plaintext per record until the last one.
        [TestCase(16384, new[] { 16384 }, 1)]
        [TestCase(16393, new[] { 16384, 9 }, 1)]
        [TestCase(17408, new[] { 16384, 1024 }, 1)]
        [TestCase(17409, new[] { 16384, 1025 }, 2)]
        [TestCase(33000, new[] { 16384, 16384, 232 }, 2)]
        public void Write_ProducesFullRecordsAndOneTail(int writeBytes, int[] plaintextPerRecord, int innerWrites)
        {
            BouncyCastleStreamHarness.RunWithServer(BouncyCastleStreamHarness.Drain, async (provider, port) =>
            {
                var inner = new RecordingStream(await BouncyCastleLoopbackServer.ConnectAsync(port));
                using var secure = await BouncyCastleStreamHarness.HandshakeAsync(provider, inner);

                inner.Start();
                await secure.WriteAsync(new byte[1], 0, 1, CancellationToken.None);
                int overhead = RecordLengths(inner.Take(out _))[0] - 1;

                await secure.WriteAsync(new byte[writeBytes], 0, writeBytes, CancellationToken.None);
                var lengths = RecordLengths(inner.Take(out int writes));
                for (int i = 0; i < lengths.Count; i++)
                    lengths[i] -= overhead;

                CollectionAssert.AreEqual(plaintextPerRecord, lengths, "plaintext bytes per record");
                Assert.AreEqual(innerWrites, writes, "inner writes");
            });
        }

        // Record header: type, version (2 bytes), length (2 bytes) (RFC 5246 section 6.2.1).
        private static List<int> RecordLengths(byte[] ciphertext)
        {
            var lengths = new List<int>();
            for (int i = 0; i < ciphertext.Length;)
            {
                Assert.AreEqual(23, ciphertext[i], "application_data record");
                int length = (ciphertext[i + 3] << 8) | ciphertext[i + 4];
                lengths.Add(length);
                i += 5 + length;
            }

            return lengths;
        }

        /// <summary>Copies the ciphertext of the async writes; everything else passes through.</summary>
        private sealed class RecordingStream : Stream
        {
            private readonly Stream _inner;
            private MemoryStream _written;
            private int _writes;

            public RecordingStream(Stream inner)
            {
                _inner = inner;
            }

            public void Start() => _written = new MemoryStream();

            public byte[] Take(out int writes)
            {
                byte[] bytes = _written.ToArray();
                writes = _writes;
                _written.SetLength(0);
                _writes = 0;
                return bytes;
            }

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                _written?.Write(buffer, offset, count);
                _writes++;
                return _inner.WriteAsync(buffer, offset, count, cancellationToken);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
