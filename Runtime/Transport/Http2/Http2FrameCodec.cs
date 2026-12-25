using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// The frame <see cref="Http2FrameCodec.TryReadFrame"/> returned and its pooled payload buffer. The codec
    /// reuses one lease and one <see cref="Http2Frame"/> for every frame (#724), so both are valid only until
    /// <see cref="Dispose"/>, which returns the payload buffer unless <see cref="TakePayload"/> handed it over.
    /// </summary>
    internal sealed class Http2FrameReadLease : IDisposable
    {
        private byte[] _rentedPayload;

        public Http2Frame Frame { get; } = new Http2Frame();

        internal void Set(int length, Http2FrameType type, Http2FrameFlags flags, int streamId)
        {
            Frame.Length = length;
            Frame.Type = type;
            Frame.Flags = flags;
            Frame.StreamId = streamId;
        }

        /// <summary>The lease owns <paramref name="rentedPayload"/> (null for an empty payload) from here on.</summary>
        internal void SetPayload(byte[] rentedPayload)
        {
            _rentedPayload = rentedPayload;
            Frame.Payload = rentedPayload ?? Array.Empty<byte>();
        }

        /// <summary>
        /// Hands the rented payload buffer to the caller, which returns it to <see cref="ByteArrayPool"/>
        /// exactly once; the frame has no payload afterwards.
        /// </summary>
        internal byte[] TakePayload()
        {
            var buffer = _rentedPayload ?? throw new InvalidOperationException("The frame owns no payload buffer.");
            _rentedPayload = null;
            Frame.Payload = Array.Empty<byte>();
            return buffer;
        }

        public void Dispose()
        {
            var buffer = _rentedPayload;
            _rentedPayload = null;
            Frame.Payload = Array.Empty<byte>();
            if (buffer != null)
                ByteArrayPool.Return(buffer);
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

        /// <summary>
        /// Read buffer of a connection's codec (#724): a frame header plus a payload of
        /// <see cref="Http2ResponseBodySource.SmallDataFrameBytes"/>. Frames that fit are read through it, so a
        /// burst of small frames costs one stream read; a larger payload is read straight into its own pooled
        /// buffer. It is not larger because every payload byte that passes through it is copied once more.
        /// </summary>
        internal const int ConnectionReadBufferBytes =
            Http2Constants.FrameHeaderSize + Http2ResponseBodySource.SmallDataFrameBytes;

        // Read state, owned by the single reader (the connection's read loop). _readBuffer[_readStart.._readEnd)
        // holds received bytes not yet parsed.
        private readonly byte[] _readBuffer;
        // Bytes read past a large payload into the end of its buffer: the next frame's header, so a run of
        // large frames costs one stream read per frame. 0: never read past the current frame.
        private readonly int _readAheadBytes;
        private int _readStart;
        private int _readEnd;
        private readonly Http2FrameReadLease _readLease = new Http2FrameReadLease();
        // Rented buffer of the large payload being read, null between them; ReleaseReadBuffer returns it when
        // the reader ends inside a payload.
        private byte[] _pendingPayload;
        private int _pendingPayloadRead;

        // Reused for every frame that fits: the control frames (a payload of at most 8 bytes) and an empty
        // DATA frame, so they rent nothing. Owned by the caller of WriteFrameAsync (writes under lock).
        private readonly byte[] _smallFrameBuffer = new byte[Http2Constants.FrameHeaderSize + 8];

        // A frame larger than one slice is written in slices of this size (the header counts towards the
        // first) so a large DATA frame (the peer's SETTINGS_MAX_FRAME_SIZE may reach 2^24-1) records progress
        // per slice. 16384 is the smallest legal SETTINGS_MAX_FRAME_SIZE (RFC 9113 Section 6.5.2), so
        // default-sized frames are one write, and the plaintext limit of one TLS record (RFC 8446 Section
        // 5.1), so a slice fills one record.
        internal const int WriteProgressSliceBytes = 16384;

        /// <summary>
        /// The largest payload up to <paramref name="maxPayloadBytes"/> whose frame, header included, fills
        /// whole TLS records; <paramref name="maxPayloadBytes"/> itself when that is less than one record.
        /// </summary>
        internal static int GetRecordFillingPayloadSize(int maxPayloadBytes)
        {
            int records = (maxPayloadBytes + Http2Constants.FrameHeaderSize) / WriteProgressSliceBytes;
            return records == 0
                ? maxPayloadBytes
                : records * WriteProgressSliceBytes - Http2Constants.FrameHeaderSize;
        }

        // Http2MonotonicClock timestamp of the last progress of the frame write in flight (set before
        // each slice and flush write), 0 while no frame write is in flight. Written by
        // the single writer (serialized by the connection's _writeLock), read by the connection's
        // maintenance loop: Interlocked on both sides, because a 64-bit Volatile access is not atomic
        // on 32-bit IL2CPP targets (ARMv7) and a torn read would report a false send stall.
        private long _writeProgressTimestamp;

        /// <summary>
        /// With the default <paramref name="readBufferBytes"/> the codec never reads past the frame it returns;
        /// a larger buffer (<see cref="ConnectionReadBufferBytes"/>) reads ahead, so the codec must then be the
        /// only reader of <paramref name="stream"/>.
        /// </summary>
        public Http2FrameCodec(Stream stream, int readBufferBytes = Http2Constants.FrameHeaderSize)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            if (readBufferBytes < Http2Constants.FrameHeaderSize)
                throw new ArgumentOutOfRangeException(nameof(readBufferBytes));
            _readBuffer = new byte[readBufferBytes];
            _readAheadBytes = readBufferBytes > Http2Constants.FrameHeaderSize ? Http2Constants.FrameHeaderSize : 0;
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

        /// <summary>True while a frame write is in flight. Safe to call from any thread.</summary>
        internal bool IsWriteInFlight => Interlocked.Read(ref _writeProgressTimestamp) != 0;

        private void MarkWriteProgress()
        {
            long now = Http2MonotonicClock.GetTimestamp();
            Interlocked.Exchange(ref _writeProgressTimestamp, now == 0 ? 1 : now);
        }

        /// <summary>
        /// Returns the next frame when all its bytes were received, else false: the reader then awaits
        /// <see cref="ReadMoreAsync"/>, passes the result to <see cref="CompleteRead"/> and tries again. Split
        /// this way so the only await per stream read is the reader's own and no frame allocates a state
        /// machine (#724). The caller disposes the lease before the next call. Throws FRAME_SIZE_ERROR from the
        /// header alone, before any payload buffer is rented (RFC 9113 Section 4.2).
        /// </summary>
        public bool TryReadFrame(int maxFrameSize, out Http2FrameReadLease lease)
        {
            lease = null;
            var frame = _readLease.Frame;
            if (_pendingPayload == null)
            {
                int available = _readEnd - _readStart;
                if (available < Http2Constants.FrameHeaderSize)
                    return false;

                var header = new ReadOnlySpan<byte>(_readBuffer, _readStart, Http2Constants.FrameHeaderSize);
                int length = (header[0] << 16) | (header[1] << 8) | header[2];
                if (length > maxFrameSize)
                    throw new Http2ProtocolException(Http2ErrorCode.FrameSizeError,
                        $"Frame length {length} exceeds maximum {maxFrameSize}");

                int frameBytes = Http2Constants.FrameHeaderSize + length;
                bool buffered = frameBytes <= _readBuffer.Length;
                if (buffered && available < frameBytes)
                    return false;

                int streamId = ((header[5] & 0x7F) << 24) | (header[6] << 16) | (header[7] << 8) | header[8];
                _readLease.Set(length, (Http2FrameType)header[3], (Http2FrameFlags)header[4], streamId);

                int payloadStart = _readStart + Http2Constants.FrameHeaderSize;
                if (buffered)
                {
                    byte[] payload = length == 0 ? null : ByteArrayPool.Rent(length);
                    if (payload != null)
                        Buffer.BlockCopy(_readBuffer, payloadStart, payload, 0, length);
                    _readStart += frameBytes;
                    _readLease.SetPayload(payload);
                    lease = _readLease;
                    return true;
                }

                // The frame is longer than the read buffer, so everything after its header is its payload.
                _pendingPayload = ByteArrayPool.Rent(length + _readAheadBytes);
                _pendingPayloadRead = _readEnd - payloadStart;
                Buffer.BlockCopy(_readBuffer, payloadStart, _pendingPayload, 0, _pendingPayloadRead);
                _readStart = 0;
                _readEnd = 0;
            }

            int ahead = _pendingPayloadRead - frame.Length;
            if (ahead < 0)
                return false;

            Buffer.BlockCopy(_pendingPayload, frame.Length, _readBuffer, 0, ahead);
            _readEnd = ahead;
            _readLease.SetPayload(_pendingPayload);
            _pendingPayload = null;
            lease = _readLease;
            return true;
        }

        /// <summary>
        /// Starts one stream read for the bytes <see cref="TryReadFrame"/> is missing. The awaited count goes to
        /// <see cref="CompleteRead"/>.
        /// </summary>
        public ValueTask<int> ReadMoreAsync(CancellationToken ct)
        {
            if (_pendingPayload != null)
            {
                return _stream.ReadAsync(
                    new Memory<byte>(
                        _pendingPayload,
                        _pendingPayloadRead,
                        _readLease.Frame.Length + _readAheadBytes - _pendingPayloadRead),
                    ct);
            }

            if (_readStart != 0)
            {
                // An incomplete small frame: moved to the front so that it fits.
                Buffer.BlockCopy(_readBuffer, _readStart, _readBuffer, 0, _readEnd - _readStart);
                _readEnd -= _readStart;
                _readStart = 0;
            }

            return _stream.ReadAsync(new Memory<byte>(_readBuffer, _readEnd, _readBuffer.Length - _readEnd), ct);
        }

        /// <summary>Accounts the bytes a <see cref="ReadMoreAsync"/> received; 0 is the end of the stream.</summary>
        public void CompleteRead(int count)
        {
            if (count == 0)
                throw new IOException("Unexpected end of HTTP/2 stream");

            if (_pendingPayload != null)
                _pendingPayloadRead += count;
            else
                _readEnd += count;
        }

        /// <summary>
        /// Returns the buffer of a payload that was only partly received. The reader calls it once it stopped
        /// reading for good.
        /// </summary>
        public void ReleaseReadBuffer()
        {
            var payload = _pendingPayload;
            _pendingPayload = null;
            if (payload != null)
                ByteArrayPool.Return(payload);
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
                // The Memory overload: the byte[] one costs a Task per pending write on a SAEA stream (#1814).
                await _stream.WriteAsync(
                        new ReadOnlyMemory<byte>(buffer, 0, Http2Constants.FrameHeaderSize + offset), ct)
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
            await _stream.WriteAsync(new ReadOnlyMemory<byte>(Http2Constants.ConnectionPreface), ct)
                .ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }
}
