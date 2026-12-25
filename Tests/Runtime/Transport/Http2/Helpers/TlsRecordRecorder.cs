using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// The socket stream under a TLS client: forwards to the inner stream and, while recording, keeps a copy of
    /// the ciphertext written, in which it counts the TLS application data records.
    /// </summary>
    internal sealed class TlsRecordRecorder : Stream
    {
        private readonly Stream _inner;
        private readonly object _gate = new object();
        private MemoryStream _recorded;

        internal TlsRecordRecorder(Stream inner) => _inner = inner;

        internal void StartRecording()
        {
            lock (_gate)
                _recorded = new MemoryStream();
        }

        internal int StopRecordingAndCountRecords()
        {
            lock (_gate)
            {
                var bytes = _recorded.ToArray();
                _recorded = null;
                return CountApplicationDataRecords(bytes);
            }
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
