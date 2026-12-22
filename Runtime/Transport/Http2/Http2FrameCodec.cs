using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Lease object for frame payload buffers rented from ArrayPool.
    /// Dispose returns the rented payload buffer to the pool.
    /// </summary>
    internal sealed class Http2FrameReadLease : IDisposable
    {
        public Http2Frame Frame { get; }
        private byte[] _rentedPayload;

        internal Http2FrameReadLease(Http2Frame frame, byte[] rentedPayload)
        {
            Frame = frame;
            _rentedPayload = rentedPayload;
        }

        public void Dispose()
        {
            var buffer = _rentedPayload;
            if (buffer != null)
            {
                _rentedPayload = null;
                ByteArrayPool.Return(buffer);
            }
        }
    }

    /// <summary>
    /// Reads and writes HTTP/2 frames from/to a stream. RFC 9113 Section 4.1.
    /// NOT thread-safe — callers must serialize access (write lock for writes,
    /// single read loop for reads).
    /// </summary>
    internal class Http2FrameCodec
    {
        private readonly Stream _stream;

        // Reusable buffer for 9-byte frame headers (single-threaded read loop)
        private readonly byte[] _readHeaderBuffer = new byte[Http2Constants.FrameHeaderSize];
        // Reused for every frame that fits: the control frames (a payload of at most 8 bytes) and an empty
        // DATA frame, so they rent nothing. Owned by the caller of WriteFrameAsync (writes under lock).
        private readonly byte[] _smallFrameBuffer = new byte[Http2Constants.FrameHeaderSize + 8];

        // A frame larger than one slice is written in slices of this size (the header counts towards the
        // first) so a large DATA frame (the peer's SETTINGS_MAX_FRAME_SIZE may reach 2^24-1) records progress
        // per slice. 16384 is the smallest legal SETTINGS_MAX_FRAME_SIZE (RFC 9113 Section 6.5.2), so
        // default-sized frames are one write, and the plaintext limit of one TLS record (RFC 8446 Section
        // 5.1), so a slice fills one record.
        internal const int WriteProgressSliceBytes = 16384;

        // Http2MonotonicClock timestamp of the last progress of the frame write in flight (set before
        // each slice and flush write), 0 while no frame write is in flight. Written by
        // the single writer (serialized by the connection's _writeLock), read by the connection's
        // maintenance loop: Interlocked on both sides, because a 64-bit Volatile access is not atomic
        // on 32-bit IL2CPP targets (ARMv7) and a torn read would report a false send stall.
        private long _writeProgressTimestamp;

        public Http2FrameCodec(Stream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        }

        /// <summary>
        /// True when a frame write is in flight and its last progress (a slice or flush write
        /// starting) is at least <paramref name="timeoutMilliseconds"/> before
        /// <paramref name="nowTimestamp"/> (an <see cref="Http2MonotonicClock"/> timestamp). Safe to
        /// call from any thread.
        /// </summary>
        internal bool IsWriteStalled(long nowTimestamp, long timeoutMilliseconds)
        {
            long lastProgress = Interlocked.Read(ref _writeProgressTimestamp);
            return lastProgress != 0 &&
                   Http2MonotonicClock.HasElapsedMilliseconds(lastProgress, nowTimestamp, timeoutMilliseconds);
        }

        private void MarkWriteProgress()
        {
            long now = Http2MonotonicClock.GetTimestamp();
            Interlocked.Exchange(ref _writeProgressTimestamp, now == 0 ? 1 : now);
        }

        /// <summary>
        /// Read a single HTTP/2 frame and lease pooled payload storage.
        /// Callers must Dispose the returned lease after consuming the frame.
        /// </summary>
        public async Task<Http2FrameReadLease> ReadFrameLeaseAsync(int maxFrameSize, CancellationToken ct)
        {
            // Reuse pre-allocated header buffer (single-threaded read loop)
            await ReadExactAsync(_readHeaderBuffer, Http2Constants.FrameHeaderSize, ct).ConfigureAwait(false);

            int length = (_readHeaderBuffer[0] << 16) | (_readHeaderBuffer[1] << 8) | _readHeaderBuffer[2];
            var type = (Http2FrameType)_readHeaderBuffer[3];
            var flags = (Http2FrameFlags)_readHeaderBuffer[4];
            int streamId = ((_readHeaderBuffer[5] & 0x7F) << 24) | (_readHeaderBuffer[6] << 16) |
                           (_readHeaderBuffer[7] << 8) | _readHeaderBuffer[8];

            if (length > maxFrameSize)
                throw new Http2ProtocolException(Http2ErrorCode.FrameSizeError,
                    $"Frame length {length} exceeds maximum {maxFrameSize}");

            byte[] payload;
            byte[] rentedBuffer = null;
            if (length > 0)
            {
                try
                {
                    rentedBuffer = ByteArrayPool.Rent(length);
                    await ReadExactAsync(rentedBuffer, length, ct).ConfigureAwait(false);
                    payload = rentedBuffer;
                }
                catch
                {
                    if (rentedBuffer != null)
                        ByteArrayPool.Return(rentedBuffer);
                    throw;
                }
            }
            else
            {
                payload = Array.Empty<byte>();
            }

            return new Http2FrameReadLease(new Http2Frame
            {
                Length = length,
                Type = type,
                Flags = flags,
                StreamId = streamId,
                Payload = payload
            }, rentedBuffer);
        }

        /// <summary>
        /// Writes one HTTP/2 frame. The stream is the TLS stream, which emits at least one record per write,
        /// so the header never goes alone (#720): a frame with a payload of up to
        /// <see cref="WriteProgressSliceBytes"/> is copied behind its header and written at once; a larger one
        /// goes out in slices of that size, the first carrying the header and the others zero-copy. The copy
        /// is in a pooled buffer owned by this call until the write has ended.
        /// </summary>
        public async Task WriteFrameAsync(
            Http2FrameType type,
            Http2FrameFlags flags,
            int streamId,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct,
            bool flush = true)
        {
            // Payload bytes already written, or copied into the first write.
            int offset = payload.Length <= WriteProgressSliceBytes
                ? payload.Length
                : WriteProgressSliceBytes - Http2Constants.FrameHeaderSize;
            byte[] buffer = Http2Constants.FrameHeaderSize + offset <= _smallFrameBuffer.Length
                ? _smallFrameBuffer
                : ByteArrayPool.Rent(Http2Constants.FrameHeaderSize + offset);
            try
            {
                WriteFrameHeader(buffer, type, flags, streamId, payload.Length);
                payload.Span.Slice(0, offset).CopyTo(buffer.AsSpan(Http2Constants.FrameHeaderSize));

                MarkWriteProgress();
                await _stream.WriteAsync(buffer, 0, Http2Constants.FrameHeaderSize + offset, ct)
                    .ConfigureAwait(false);

                while (offset < payload.Length)
                {
                    int slice = Math.Min(WriteProgressSliceBytes, payload.Length - offset);
                    MarkWriteProgress();
                    await _stream.WriteAsync(payload.Slice(offset, slice), ct).ConfigureAwait(false);
                    offset += slice;
                }

                if (flush)
                {
                    MarkWriteProgress();
                    await _stream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _writeProgressTimestamp, 0);
                if (buffer != _smallFrameBuffer)
                    ByteArrayPool.Return(buffer);
            }
        }

        // RFC 9113 Section 4.1.
        private static void WriteFrameHeader(
            byte[] buffer, Http2FrameType type, Http2FrameFlags flags, int streamId, int payloadLength)
        {
            buffer[0] = (byte)((payloadLength >> 16) & 0xFF);
            buffer[1] = (byte)((payloadLength >> 8) & 0xFF);
            buffer[2] = (byte)(payloadLength & 0xFF);
            buffer[3] = (byte)type;
            buffer[4] = (byte)flags;
            buffer[5] = (byte)((streamId >> 24) & 0x7F); // mask reserved bit
            buffer[6] = (byte)((streamId >> 16) & 0xFF);
            buffer[7] = (byte)((streamId >> 8) & 0xFF);
            buffer[8] = (byte)(streamId & 0xFF);
        }

        /// <summary>
        /// Write the HTTP/2 connection preface. RFC 9113 Section 3.4.
        /// </summary>
        public async Task WritePrefaceAsync(CancellationToken ct)
        {
            await _stream.WriteAsync(Http2Constants.ConnectionPreface, 0,
                Http2Constants.ConnectionPreface.Length, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private async Task ReadExactAsync(byte[] buffer, int count, CancellationToken ct)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = await _stream.ReadAsync(buffer, offset, count - offset, ct).ConfigureAwait(false);
                if (read == 0)
                    throw new IOException("Unexpected end of HTTP/2 stream");
                offset += read;
            }
        }
    }
}
