using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Reads individual WebSocket frames from a stream.
    /// This reader is protocol-stateless; callers provide current fragmentation state.
    /// It reads ahead into a pooled receive buffer (#1147), so it is bound to one stream and owned by the single
    /// loop that calls <see cref="ReadAsync"/>: that loop disposes it once no read is in flight.
    /// </summary>
    internal sealed class WebSocketFrameReader : IDisposable
    {
        // One TLS record of plaintext (RFC 8446 section 5.1).
        internal const int ReceiveBufferSize = 16 * 1024;

        private const string PartialFrameEofMessage = "Unexpected end of stream while reading WebSocket frame.";

        private readonly int _maxFrameSize;
        private readonly int _maxMessageSize;
        private readonly byte _allowedRsvMask;
        private readonly bool _rejectMaskedServerFrames;

        // Stopwatch timestamp of the last socket read that returned bytes (#1131): keep-alive liveness.
        // Written by the single reading loop with Interlocked, read by the keep-alive loop with Volatile.
        private long _lastBytesReceivedTimestamp;

        // Bytes [_bufferStart, _bufferEnd) were read from the stream and not parsed yet. Rented by the first
        // read, returned by Dispose; used by the reading loop only.
        private byte[] _receiveBuffer;
        private int _bufferStart;
        private int _bufferEnd;
        private bool _disposed;

        /// <summary>
        /// Creates a frame reader.
        /// </summary>
        /// <param name="maxFrameSize">Largest accepted frame payload; larger frames fail with close code 1009.</param>
        /// <param name="allowedRsvMask">RSV bits negotiated by extensions (data frames only).</param>
        /// <param name="rejectMaskedServerFrames">Reject masked frames (client role, RFC 6455 section 5.1).</param>
        /// <param name="maxMessageSize">
        /// Largest accepted message; a single data frame larger than this fails with close code 1009 before
        /// its payload is read.
        /// </param>
        public WebSocketFrameReader(
            int maxFrameSize = WebSocketConstants.DefaultMaxFrameSize,
            byte allowedRsvMask = 0,
            bool rejectMaskedServerFrames = true,
            int maxMessageSize = WebSocketConstants.DefaultMaxMessageSize)
        {
            if (maxFrameSize < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxFrameSize),
                    maxFrameSize,
                    "Max frame size must be positive.");
            }

            if ((allowedRsvMask & ~0x70) != 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(allowedRsvMask),
                    allowedRsvMask,
                    "Only RSV bits (0x70) can be enabled.");
            }

            if (maxMessageSize < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxMessageSize),
                    maxMessageSize,
                    "Max message size must be positive.");
            }

            _maxFrameSize = maxFrameSize;
            _maxMessageSize = maxMessageSize;
            _allowedRsvMask = (byte)(allowedRsvMask & 0x70);
            _rejectMaskedServerFrames = rejectMaskedServerFrames;
        }

        /// <summary>
        /// Reads a single frame. Returns null on clean EOF before any header bytes are read.
        /// </summary>
        /// <param name="stream">Connected network stream.</param>
        /// <param name="fragmentedMessageInProgress">
        /// True when a fragmented text/binary message is currently awaiting continuation frames.
        /// </param>
        public async Task<WebSocketFrameReadLease> ReadAsync(
            Stream stream,
            bool fragmentedMessageInProgress,
            CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            if (_disposed)
                throw new ObjectDisposedException(nameof(WebSocketFrameReader));

            _receiveBuffer ??= ByteArrayPool.Rent(ReceiveBufferSize);
            byte[] payloadBuffer = null;

            // A frame taken from the buffer counts as received now, as when each frame had its own reads: a
            // slow consumer draining buffered frames does not make the peer look silent (#1131).
            if (_bufferEnd - _bufferStart >= 2)
                MarkBytesReceived();

            try
            {
                if (!await EnsureBufferedAsync(stream, 2, ct).ConfigureAwait(false))
                    return null;

                byte first = _receiveBuffer[_bufferStart];
                byte second = _receiveBuffer[_bufferStart + 1];
                _bufferStart += 2;
                int headerByteCount = 2;

                bool isFinal = (first & 0x80) != 0;
                byte rsvBits = (byte)(first & 0x70);
                if ((rsvBits & (byte)~_allowedRsvMask) != 0)
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.ProtocolViolation,
                        "RSV bits set without a negotiated extension.");
                }

                byte opcodeValue = (byte)(first & 0x0F);
                if (WebSocketConstants.IsReservedOpcode(opcodeValue))
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.ReservedOpcode,
                        "Received reserved WebSocket opcode.");
                }

                if (!WebSocketConstants.TryParseOpcode(opcodeValue, out var opcode))
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.InvalidFrame,
                        "Received invalid WebSocket opcode.");
                }

                // RFC 6455 section 5.2 / RFC 7692 section 6: extensions define RSV bits for data frames
                // only, so a control frame with any RSV bit set is a protocol error (#82).
                if (rsvBits != 0 && WebSocketFrame.IsControlOpcode(opcode))
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.ProtocolViolation,
                        "Control frame must not set RSV bits.");
                }

                bool isMasked = (second & 0x80) != 0;
                ulong payloadLength = (ulong)(second & 0x7F);

                if (payloadLength == 126)
                {
                    if (!await EnsureBufferedAsync(stream, 2, ct).ConfigureAwait(false))
                        throw new IOException("Unexpected end of stream while reading extended payload length.");

                    payloadLength = BinaryPrimitives.ReadUInt16BigEndian(
                        new ReadOnlySpan<byte>(_receiveBuffer, _bufferStart, 2));
                    _bufferStart += 2;

                    // The minimal number of bytes must encode the length (RFC 6455 section 5.2, #1148).
                    if (payloadLength < 126)
                    {
                        throw new WebSocketProtocolException(
                            WebSocketError.InvalidFrame,
                            "Non-minimal 16-bit payload length encoding.");
                    }

                    headerByteCount += 2;
                }
                else if (payloadLength == 127)
                {
                    if (!await EnsureBufferedAsync(stream, 8, ct).ConfigureAwait(false))
                        throw new IOException("Unexpected end of stream while reading extended payload length.");

                    payloadLength = BinaryPrimitives.ReadUInt64BigEndian(
                        new ReadOnlySpan<byte>(_receiveBuffer, _bufferStart, 8));
                    _bufferStart += 8;

                    if ((payloadLength & 0x8000000000000000UL) != 0)
                    {
                        throw new WebSocketProtocolException(
                            WebSocketError.PayloadLengthOverflow,
                            "Invalid 64-bit payload length. Most significant bit must be zero.");
                    }

                    if (payloadLength <= 0xFFFF)
                    {
                        throw new WebSocketProtocolException(
                            WebSocketError.InvalidFrame,
                            "Non-minimal 64-bit payload length encoding.");
                    }

                    headerByteCount += 8;
                }

                // One data frame larger than the message limit makes the message too big whether or not it
                // is final; reject it before the payload is read or buffered (RFC 6455 section 7.4.1, #80).
                if (!WebSocketFrame.IsControlOpcode(opcode) && payloadLength > (ulong)_maxMessageSize)
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.MessageTooLarge,
                        "Frame payload exceeds configured max message size.",
                        WebSocketCloseCode.MessageTooBig);
                }

                if (payloadLength > (ulong)_maxFrameSize)
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.FrameTooLarge,
                        "Frame payload exceeds configured max frame size.",
                        WebSocketCloseCode.MessageTooBig);
                }

                if (payloadLength > int.MaxValue)
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.PayloadLengthOverflow,
                        "Payload length exceeds supported range.");
                }

                if (WebSocketFrame.IsControlOpcode(opcode))
                {
                    if (!isFinal)
                    {
                        throw new WebSocketProtocolException(
                            WebSocketError.ProtocolViolation,
                            "Control frame must not be fragmented.");
                    }

                    if (payloadLength > WebSocketConstants.MaxControlFramePayloadLength)
                    {
                        throw new WebSocketProtocolException(
                            WebSocketError.InvalidFrame,
                            "Control frame payload exceeds 125 bytes.");
                    }
                }

                if (opcode == WebSocketOpcode.Continuation && !fragmentedMessageInProgress)
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.UnexpectedContinuation,
                        "Received continuation frame without an active fragmented message.");
                }

                if ((opcode == WebSocketOpcode.Text || opcode == WebSocketOpcode.Binary) &&
                    fragmentedMessageInProgress)
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.ProtocolViolation,
                        "Received a new data frame while a fragmented message is in progress.");
                }

                uint maskKey = 0;
                if (isMasked)
                {
                    if (_rejectMaskedServerFrames)
                    {
                        throw new WebSocketProtocolException(
                            WebSocketError.MaskedServerFrame,
                            "Server-to-client frame is masked, which violates RFC 6455.");
                    }

                    if (!await EnsureBufferedAsync(stream, 4, ct).ConfigureAwait(false))
                        throw new IOException("Unexpected end of stream while reading mask key.");

                    maskKey = BinaryPrimitives.ReadUInt32BigEndian(
                        new ReadOnlySpan<byte>(_receiveBuffer, _bufferStart, 4));
                    _bufferStart += 4;
                    headerByteCount += 4;
                }

                int payloadLengthInt = (int)payloadLength;
                int frameByteCount = checked(headerByteCount + payloadLengthInt);
                if (payloadLengthInt > 0)
                {
                    payloadBuffer = ByteArrayPool.Rent(payloadLengthInt);
                    if (!await ReadPayloadAsync(stream, payloadBuffer, payloadLengthInt, ct).ConfigureAwait(false))
                        throw new IOException("Unexpected end of stream while reading frame payload.");

                    if (isMasked)
                        ApplyMask(payloadBuffer, payloadLengthInt, maskKey);

                    var frameWithPayload = new WebSocketFrame(
                        opcode,
                        isFinal,
                        isMasked,
                        maskKey,
                        new ReadOnlyMemory<byte>(payloadBuffer, 0, payloadLengthInt),
                        rsvBits);

                    return new WebSocketFrameReadLease(
                        frameWithPayload,
                        payloadBuffer,
                        payloadLengthInt,
                        frameByteCount);
                }

                var frame = new WebSocketFrame(
                    opcode,
                    isFinal,
                    isMasked,
                    maskKey,
                    ReadOnlyMemory<byte>.Empty,
                    rsvBits);

                return new WebSocketFrameReadLease(frame, null, 0, frameByteCount);
            }
            catch (Exception ex)
            {
                // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                // caught by a later one (#320). The payload buffer goes back on every failure, the
                // cancellation-mapped ones included.
                if (payloadBuffer != null)
                    ByteArrayPool.Return(payloadBuffer);

                if (ct.IsCancellationRequested && (ex is ObjectDisposedException || ex is IOException))
                    throw new OperationCanceledException("WebSocket frame read was canceled.", ct);

                throw;
            }
        }

        /// <summary>Returns the receive buffer. Called by the reading loop, never while a read is in flight.</summary>
        public void Dispose()
        {
            _disposed = true;
            byte[] buffer = _receiveBuffer;
            _receiveBuffer = null;
            _bufferStart = 0;
            _bufferEnd = 0;
            ByteArrayPool.Return(buffer);
        }

        /// <summary>
        /// Stopwatch timestamp of the last stream read that returned bytes, partial frames included, or of the
        /// last frame taken from the receive buffer (#1131); zero before the first read.
        /// </summary>
        internal long LastBytesReceivedTimestamp => Interlocked.Read(ref _lastBytesReceivedTimestamp);

        private void MarkBytesReceived()
        {
            Interlocked.Exchange(ref _lastBytesReceivedTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
        }

        /// <summary>
        /// Makes at least <paramref name="count"/> unparsed bytes available in the receive buffer. False when the
        /// stream ended before any of them.
        /// </summary>
        private ValueTask<bool> EnsureBufferedAsync(Stream stream, int count, CancellationToken ct)
        {
            return _bufferEnd - _bufferStart >= count
                ? new ValueTask<bool>(true)
                : FillAsync(stream, count, ct);
        }

        private async ValueTask<bool> FillAsync(Stream stream, int count, CancellationToken ct)
        {
            // At most a partial header field (7 bytes) moves to the front, so each read gets the whole buffer.
            if (_bufferStart > 0)
            {
                int unparsed = _bufferEnd - _bufferStart;
                Buffer.BlockCopy(_receiveBuffer, _bufferStart, _receiveBuffer, 0, unparsed);
                _bufferStart = 0;
                _bufferEnd = unparsed;
            }

            while (_bufferEnd < count)
            {
                int read = await stream.ReadAsync(
                    _receiveBuffer,
                    _bufferEnd,
                    _receiveBuffer.Length - _bufferEnd,
                    ct).ConfigureAwait(false);

                if (read == 0)
                {
                    if (_bufferEnd == 0)
                        return false;

                    throw new IOException(PartialFrameEofMessage);
                }

                MarkBytesReceived();
                _bufferEnd += read;
            }

            return true;
        }

        /// <summary>
        /// Fills the payload buffer: buffered bytes first, then straight from the stream while a receive buffer
        /// or more is missing; a shorter tail comes through the receive buffer together with the frames behind it.
        /// False when the stream ended before any payload byte.
        /// </summary>
        private async ValueTask<bool> ReadPayloadAsync(
            Stream stream,
            byte[] payload,
            int count,
            CancellationToken ct)
        {
            int received = TakeBuffered(payload, 0, count);
            while (received < count)
            {
                int missing = count - received;
                int read;
                if (missing >= _receiveBuffer.Length)
                {
                    read = await stream.ReadAsync(payload, received, missing, ct).ConfigureAwait(false);
                    if (read > 0)
                        MarkBytesReceived();
                }
                else
                {
                    read = await FillAsync(stream, 1, ct).ConfigureAwait(false)
                        ? TakeBuffered(payload, received, missing)
                        : 0;
                }

                if (read == 0)
                {
                    if (received == 0)
                        return false;

                    throw new IOException(PartialFrameEofMessage);
                }

                received += read;
            }

            return true;
        }

        private int TakeBuffered(byte[] destination, int offset, int count)
        {
            int taken = Math.Min(count, _bufferEnd - _bufferStart);
            Buffer.BlockCopy(_receiveBuffer, _bufferStart, destination, offset, taken);
            _bufferStart += taken;
            return taken;
        }

        private static void ApplyMask(byte[] payload, int payloadLength, uint maskKey)
        {
            byte key0 = (byte)(maskKey >> 24);
            byte key1 = (byte)(maskKey >> 16);
            byte key2 = (byte)(maskKey >> 8);
            byte key3 = (byte)maskKey;

            for (int i = 0; i < payloadLength; i += 4)
            {
                payload[i] ^= key0;
                if (i + 1 < payloadLength) payload[i + 1] ^= key1;
                if (i + 2 < payloadLength) payload[i + 2] ^= key2;
                if (i + 3 < payloadLength) payload[i + 3] ^= key3;
            }
        }
    }

    /// <summary>
    /// Leases a pooled payload buffer for a parsed frame.
    /// </summary>
    internal sealed class WebSocketFrameReadLease : IDisposable
    {
        private byte[] _payloadBuffer;
        private int _payloadLength;

        internal WebSocketFrameReadLease(
            WebSocketFrame frame,
            byte[] payloadBuffer,
            int payloadLength,
            int frameByteCount)
        {
            Frame = frame;
            _payloadBuffer = payloadBuffer;
            _payloadLength = payloadLength;
            FrameByteCount = frameByteCount;
        }

        public WebSocketFrame Frame { get; }

        public int FrameByteCount { get; }

        public void Dispose()
        {
            var buffer = _payloadBuffer;
            if (buffer == null)
                return;

            _payloadBuffer = null;
            _payloadLength = 0;
            ByteArrayPool.Return(buffer);
        }

        internal byte[] DetachPayloadBuffer(out int length)
        {
            var buffer = _payloadBuffer;
            length = _payloadLength;
            _payloadBuffer = null;
            _payloadLength = 0;
            return buffer;
        }
    }
}
