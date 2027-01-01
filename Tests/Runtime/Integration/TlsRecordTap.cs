using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Tests.Integration
{
    /// <summary>
    /// Passes the bytes between an <c>SslStream</c> and its socket through unchanged and reads the TLS record headers in
    /// them (RFC 5246 section 6.2.1). The content type of a TLS 1.2 record is plaintext, so a renegotiation shows here on
    /// every runtime, whatever text its exception carries: handshake records after the first handshake.
    /// Like the stream it wraps, it takes one reader and one writer at a time.
    /// </summary>
    internal sealed class TlsRecordTap : Stream
    {
        private const byte AlertRecord = 21;
        private const byte HandshakeRecord = 22;

        private readonly Stream _inner;
        private readonly RecordParser _inbound = new RecordParser();
        private readonly RecordParser _outbound = new RecordParser();
        private volatile bool _watching;
        private volatile bool _peerRequestedHandshake;
        private volatile bool _clientSentHandshake;
        private volatile bool _peerEnded;
        private volatile bool _disposed;

        public TlsRecordTap(Stream inner)
        {
            _inner = inner;
            _inbound.RecordStarted = type =>
            {
                if (!_watching)
                    return;
                if (type == HandshakeRecord)
                    _peerRequestedHandshake = true;
                else if (type == AlertRecord)
                    _peerEnded = true;
            };
            _outbound.RecordStarted = type =>
            {
                if (_watching && type == HandshakeRecord)
                    _clientSentHandshake = true;
            };
        }

        /// <summary>The server sent a handshake record after <see cref="WatchFromNow"/>: its HelloRequest.</summary>
        public bool PeerRequestedHandshake => _peerRequestedHandshake;

        /// <summary>The client sent a handshake record after <see cref="WatchFromNow"/>: it takes part in a renegotiation.</summary>
        public bool ClientSentHandshake => _clientSentHandshake;

        /// <summary>
        /// After <see cref="WatchFromNow"/> the server sent an alert or closed the connection, or a read or write failed (a
        /// reset). A failure this side caused, by disposing the tap or cancelling the call, does not count.
        /// </summary>
        public bool PeerEnded => _peerEnded;

        /// <summary>Call when the first handshake is complete; the records before it are not reported.</summary>
        public void WatchFromNow() => _watching = true;

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read;
            try
            {
                read = _inner.Read(buffer, offset, count);
            }
            catch
            {
                Failed(CancellationToken.None);
                throw;
            }

            return Received(buffer.AsSpan(offset, count), read);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read;
            try
            {
                read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Failed(cancellationToken);
                throw;
            }

            return Received(buffer.Span, read);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _outbound.Feed(buffer.AsSpan(offset, count));
            try
            {
                _inner.Write(buffer, offset, count);
            }
            catch
            {
                Failed(CancellationToken.None);
                throw;
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _outbound.Feed(buffer.Span);
            try
            {
                await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Failed(cancellationToken);
                throw;
            }
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            // First: a pending read fails when the inner stream goes, and that is not the server's doing.
            _disposed = true;
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }

        private void Failed(CancellationToken cancellationToken)
        {
            if (_watching && !_disposed && !cancellationToken.IsCancellationRequested)
                _peerEnded = true;
        }

        private int Received(ReadOnlySpan<byte> buffer, int read)
        {
            // A zero-byte read asks for readiness only; its 0 is not the end of the stream.
            if (read == 0 && buffer.Length > 0 && _watching)
                _peerEnded = true;
            _inbound.Feed(buffer.Slice(0, read));
            return read;
        }

        /// <summary>Reports the content type of each record: a 5-byte header (type, version, length), then the fragment.</summary>
        private sealed class RecordParser
        {
            private const int HeaderBytes = 5;

            private int _headerRead;
            private int _fragmentLength;
            private byte _type;

            public Action<byte> RecordStarted;

            public void Feed(ReadOnlySpan<byte> bytes)
            {
                while (bytes.Length > 0)
                {
                    if (_headerRead < HeaderBytes)
                    {
                        byte value = bytes[0];
                        bytes = bytes.Slice(1);
                        if (_headerRead == 0)
                            _type = value;
                        else if (_headerRead == 3)
                            _fragmentLength = value << 8;
                        else if (_headerRead == 4)
                            _fragmentLength |= value;

                        if (++_headerRead < HeaderBytes)
                            continue;
                        RecordStarted(_type);
                    }

                    int skipped = Math.Min(_fragmentLength, bytes.Length);
                    bytes = bytes.Slice(skipped);
                    _fragmentLength -= skipped;
                    if (_fragmentLength == 0)
                        _headerRead = 0;
                }
            }
        }
    }
}
