using System;
using System.Collections.Generic;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Reassembles fragmented data frames into complete messages. The frame reader stages each fragment here
    /// before it reads the payload, so the payload lands in the assembler's memory directly.
    /// Control frames are surfaced immediately and do not affect fragment state.
    /// Used by one receive loop only.
    /// </summary>
    /// <remarks>
    /// The arrays a fragmented message holds at once, rented and allocated together, never exceed twice its size
    /// (#1096). The size is known only from the last fragment's header, so the fragments before it wait in chunks that
    /// grow with the message. That header then gives the one array of the message; the chunks are copied into it, and
    /// must not exceed the message themselves. A pooled array can be almost twice the message, so where chunks and
    /// pooled array together break the bound the array is allocated at the exact size.
    /// </remarks>
    internal sealed class MessageAssembler
    {
        // The shared pool's arrays are powers of two from this size up; a smaller chunk is allocated.
        private const int SmallestPooledArray = 16;
        private const int LargestPowerOfTwo = 1 << 30;

        private readonly int _maxMessageSize;
        private readonly int _maxFragmentCount;

        // The one message this assembler hands out, again for every message (#1146).
        private readonly WebSocketAssembledMessage _message = new WebSocketAssembledMessage();

        // The payload before the last fragment, in order. All chunks but the last are full.
        private readonly List<byte[]> _chunks = new List<byte[]>();
        private long _chunkCapacity;
        private int _writeChunk;
        private int _writeOffset;

        // The whole payload, from the last fragment's header on; null for an empty message.
        private byte[] _messageBuffer;
        private bool _messageBufferPooled;
        private bool _fragmentStaged;
        private bool _fragmentedMessageInProgress;
        private WebSocketOpcode _fragmentedOpcode;
        private byte _fragmentedFirstRsvBits;
        private int _fragmentCount;
        private int _accumulatedPayloadBytes;

        public MessageAssembler(
            int maxMessageSize = WebSocketConstants.DefaultMaxMessageSize,
            int maxFragmentCount = WebSocketConstants.DefaultMaxFragmentCount)
        {
            if (maxMessageSize < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxMessageSize),
                    maxMessageSize,
                    "Max message size must be positive.");
            }

            if (maxFragmentCount < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxFragmentCount),
                    maxFragmentCount,
                    "Max fragment count must be positive.");
            }

            _maxMessageSize = maxMessageSize;
            _maxFragmentCount = maxFragmentCount;
        }

        public bool FragmentedMessageInProgress => _fragmentedMessageInProgress;

        /// <summary>
        /// Accepts the next fragment by its header, before its payload is read, and makes room for the payload; the
        /// reader then fills it through <see cref="TakeSegment"/>. The reader has checked that the opcode fits the
        /// fragmentation state; the fragment-count and message-size limits are checked here, before memory grows.
        /// </summary>
        internal void StageFragment(WebSocketOpcode opcode, byte rsvBits, bool isFinal, int payloadLength)
        {
            if (opcode == WebSocketOpcode.Continuation)
            {
                if ((rsvBits & 0x40) != 0)
                {
                    Reset();
                    throw new WebSocketProtocolException(
                        WebSocketError.ProtocolViolation,
                        "Continuation frame must not set RSV1.");
                }
            }
            else
            {
                _fragmentedMessageInProgress = true;
                _fragmentedOpcode = opcode;
                _fragmentedFirstRsvBits = rsvBits;
            }

            if (_fragmentCount >= _maxFragmentCount)
            {
                Reset();
                throw new WebSocketProtocolException(
                    WebSocketError.ProtocolViolation,
                    "Fragment count exceeds configured limit.",
                    WebSocketCloseCode.MessageTooBig);
            }

            // The accumulated size never exceeds the limit, so the subtraction cannot overflow.
            if (payloadLength > _maxMessageSize - _accumulatedPayloadBytes)
            {
                Reset();
                throw new WebSocketProtocolException(
                    WebSocketError.MessageTooLarge,
                    "Message size exceeds configured limit.",
                    WebSocketCloseCode.MessageTooBig);
            }

            int messageSize = _accumulatedPayloadBytes + payloadLength;
            if (isFinal)
                AcquireMessageBuffer(messageSize);
            else
                EnsureChunkCapacity(messageSize);

            _accumulatedPayloadBytes = messageSize;
            _fragmentCount++;
            _fragmentStaged = true;
        }

        /// <summary>
        /// Where the next bytes of the staged fragment go: at most <paramref name="missing"/> bytes, the part of its
        /// payload not taken yet. The assembler keeps the array.
        /// </summary>
        internal ArraySegment<byte> TakeSegment(int missing)
        {
            // The last fragment is one segment, at the end of the message.
            if (_messageBuffer != null)
                return new ArraySegment<byte>(_messageBuffer, _accumulatedPayloadBytes - missing, missing);

            if (_writeOffset == _chunks[_writeChunk].Length)
            {
                _writeChunk++;
                _writeOffset = 0;
            }

            var chunk = _chunks[_writeChunk];
            var segment = new ArraySegment<byte>(chunk, _writeOffset, Math.Min(missing, chunk.Length - _writeOffset));
            _writeOffset += segment.Count;
            return segment;
        }

        /// <summary>
        /// Processes a frame and returns a complete assembled message when available.
        /// Ownership of <paramref name="frameLease"/> is consumed by this method. A fragment must come from a
        /// <see cref="WebSocketFrameReader"/> read that was given this assembler. The message is the assembler's
        /// one instance: the caller disposes it before the next call.
        /// </summary>
        public bool TryAssemble(WebSocketFrameReadLease frameLease, out WebSocketAssembledMessage message)
        {
            if (frameLease == null)
                throw new ArgumentNullException(nameof(frameLease));

            _message.ThrowIfHeld();
            message = null;
            var frame = frameLease.Frame;

            // The connection handles control frames before the assembler (RFC 6455 section 5.5); this branch
            // serves callers that do not, the test server and the fuzz harness (#1134).
            if (frame.IsControlFrame)
            {
                message = CreateMessageFromLease(frameLease);
                return true;
            }

            if (frame.Opcode == WebSocketOpcode.Continuation || !frame.IsFinal)
            {
                frameLease.Dispose();
                if (!_fragmentStaged)
                    throw new InvalidOperationException("The fragment was read without this assembler.");

                _fragmentStaged = false;
                if (!frame.IsFinal)
                    return false;

                message = TakeFragmentedMessage();
                return true;
            }

            if (_fragmentedMessageInProgress)
            {
                frameLease.Dispose();
                Reset();
                throw new WebSocketProtocolException(
                    WebSocketError.ProtocolViolation,
                    "New data frame received while previous fragmented message is still in progress.");
            }

            if (frame.PayloadLength > _maxMessageSize)
            {
                frameLease.Dispose();
                throw new WebSocketProtocolException(
                    WebSocketError.MessageTooLarge,
                    "Message payload exceeds configured max message size.",
                    WebSocketCloseCode.MessageTooBig);
            }

            message = CreateMessageFromLease(frameLease);
            return true;
        }

        /// <summary>
        /// Clears fragment state and returns the message's arrays. Never called while a read into them is in flight.
        /// </summary>
        public void Reset()
        {
            var buffer = _messageBuffer;
            _messageBuffer = null;
            _fragmentStaged = false;
            _fragmentedMessageInProgress = false;
            _fragmentedOpcode = WebSocketOpcode.Continuation;
            _fragmentedFirstRsvBits = 0;
            _fragmentCount = 0;
            _accumulatedPayloadBytes = 0;
            if (_messageBufferPooled)
                ByteArrayPool.Return(buffer);

            _messageBufferPooled = false;
            ReturnChunks();
        }

        /// <summary>
        /// Makes the chunks hold <paramref name="required"/> bytes. A chunk is more than half of the message so far, so
        /// their number is logarithmic however finely the message is fragmented, and at most all of it, so together
        /// they stay below twice the message.
        /// </summary>
        private void EnsureChunkCapacity(int required)
        {
            // One chunk for the whole first fragment: a message that ends inside it is handed over without a copy.
            if (_chunks.Count == 0 && required > 0)
                AddChunk(RoundUpToPowerOfTwo(required));

            while (_chunkCapacity < required)
                AddChunk(RoundDownToPowerOfTwo(required));
        }

        /// <summary>
        /// Acquires the array of the whole message, whose size the last fragment has given, and moves the chunks into it.
        /// </summary>
        private void AcquireMessageBuffer(int messageSize)
        {
            if (messageSize == 0)
                return;

            if (_chunks.Count == 1 && messageSize <= _chunkCapacity)
            {
                _messageBuffer = _chunks[0];
                _messageBufferPooled = IsPooledChunk(_messageBuffer);
                ForgetChunks();
                return;
            }

            if (_chunkCapacity > messageSize)
                ShrinkLastChunk(messageSize);

            long pooledSize = Math.Max(SmallestPooledArray, RoundUpToPowerOfTwo(messageSize));
            bool pooled = _chunkCapacity + pooledSize <= 2L * messageSize;
            _messageBuffer = pooled ? ByteArrayPool.Rent(messageSize) : new byte[messageSize];
            _messageBufferPooled = pooled;

            int copied = 0;
            foreach (var chunk in _chunks)
            {
                int count = Math.Min(chunk.Length, _accumulatedPayloadBytes - copied);
                Buffer.BlockCopy(chunk, 0, _messageBuffer, copied, count);
                copied += count;
            }

            ReturnChunks();
        }

        /// <summary>
        /// Moves the bytes of the last, partly filled chunk into smaller ones, so that the chunks hold at most
        /// <paramref name="messageSize"/> bytes. The last chunk is not the first one here, so it is no larger than the
        /// message, and holding it together with its replacements stays within twice the message.
        /// </summary>
        private void ShrinkLastChunk(int messageSize)
        {
            int index = _chunks.Count - 1;
            var last = _chunks[index];
            int room = (int)(messageSize - (_chunkCapacity - last.Length));

            // The pieces go behind the chunk they replace, which leaves the list last: a failed rent loses no array.
            for (int moved = 0; moved < _writeOffset;)
            {
                int remaining = _writeOffset - moved;
                int size = RoundUpToPowerOfTwo(remaining);
                if (size > room - moved)
                    size = remaining < SmallestPooledArray ? remaining : RoundDownToPowerOfTwo(remaining);

                var piece = AddChunk(size);
                int count = Math.Min(remaining, size);
                Buffer.BlockCopy(last, moved, piece, 0, count);
                moved += count;
            }

            _chunks.RemoveAt(index);
            _chunkCapacity -= last.Length;
            if (IsPooledChunk(last))
                ByteArrayPool.Return(last);
        }

        private byte[] AddChunk(int size)
        {
            var chunk = size < SmallestPooledArray ? new byte[size] : ByteArrayPool.Rent(size);
            _chunks.Add(chunk);
            _chunkCapacity += chunk.Length;
            return chunk;
        }

        private static bool IsPooledChunk(byte[] chunk) => chunk.Length >= SmallestPooledArray;

        private void ReturnChunks()
        {
            foreach (var chunk in _chunks)
            {
                if (IsPooledChunk(chunk))
                    ByteArrayPool.Return(chunk);
            }

            ForgetChunks();
        }

        private void ForgetChunks()
        {
            _chunks.Clear();
            _chunkCapacity = 0;
            _writeChunk = 0;
            _writeOffset = 0;
        }

        private static int RoundDownToPowerOfTwo(int value)
        {
            int power = LargestPowerOfTwo;
            while (power > value)
                power >>= 1;

            return power;
        }

        /// <summary>The value itself above the largest power of two, where the pool allocates exact sizes.</summary>
        private static int RoundUpToPowerOfTwo(int value)
        {
            int power = RoundDownToPowerOfTwo(value);
            return power == value || power == LargestPowerOfTwo ? value : power << 1;
        }

        private WebSocketAssembledMessage TakeFragmentedMessage()
        {
            _message.Assign(
                _fragmentedOpcode,
                _messageBuffer,
                _messageBufferPooled,
                _accumulatedPayloadBytes,
                _fragmentedFirstRsvBits);
            _messageBuffer = null;
            _messageBufferPooled = false;
            Reset();
            return _message;
        }

        private WebSocketAssembledMessage CreateMessageFromLease(WebSocketFrameReadLease frameLease)
        {
            var frame = frameLease.Frame;
            var buffer = frameLease.DetachPayloadBuffer(out var length);
            _message.Assign(frame.Opcode, buffer, pooled: true, length, frame.RsvBits);
            return _message;
        }
    }

    /// <summary>
    /// Leased assembled message payload.
    /// Dispose to return a pooled payload buffer to ArrayPool. One instance per assembler, valid until the next
    /// message (#1146).
    /// </summary>
    internal sealed class WebSocketAssembledMessage : IDisposable
    {
        private byte[] _payloadBuffer;
        private bool _pooled;
        private int _payloadLength;

        internal void ThrowIfHeld()
        {
            if (_payloadBuffer != null)
                throw new InvalidOperationException("The previous message was not disposed.");
        }

        internal void Assign(
            WebSocketOpcode opcode,
            byte[] payloadBuffer,
            bool pooled,
            int payloadLength,
            byte rsvBits)
        {
            if (payloadLength < 0)
                throw new ArgumentOutOfRangeException(nameof(payloadLength), payloadLength, "Length cannot be negative.");

            if (payloadLength > 0 && payloadBuffer == null)
            {
                throw new ArgumentNullException(
                    nameof(payloadBuffer),
                    "Non-empty message requires a payload buffer.");
            }

            if ((rsvBits & ~0x70) != 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(rsvBits),
                    rsvBits,
                    "RSV bits must be a subset of mask 0x70.");
            }

            Opcode = opcode;
            RsvBits = (byte)(rsvBits & 0x70);
            _payloadBuffer = payloadBuffer;
            _pooled = pooled;
            _payloadLength = payloadLength;
        }

        public WebSocketOpcode Opcode { get; private set; }

        public byte RsvBits { get; private set; }

        public bool IsRsv1Set => (RsvBits & 0x40) != 0;

        public bool IsRsv2Set => (RsvBits & 0x20) != 0;

        public bool IsRsv3Set => (RsvBits & 0x10) != 0;

        public ReadOnlyMemory<byte> Payload
        {
            get
            {
                var buffer = _payloadBuffer;
                if (buffer == null || _payloadLength == 0)
                    return ReadOnlyMemory<byte>.Empty;

                return new ReadOnlyMemory<byte>(buffer, 0, _payloadLength);
            }
        }

        public int PayloadLength => _payloadLength;

        public bool IsText => Opcode == WebSocketOpcode.Text;

        public bool IsBinary => Opcode == WebSocketOpcode.Binary;

        public bool IsControl => WebSocketFrame.IsControlOpcode(Opcode);

        /// <summary>Hands the buffer over; the new owner returns it to the pool only if it is pooled.</summary>
        internal byte[] DetachPayloadBuffer(out int length, out bool pooled)
        {
            var buffer = _payloadBuffer;
            pooled = _pooled;
            length = _payloadLength;
            _payloadBuffer = null;
            _payloadLength = 0;
            return buffer;
        }

        public void Dispose()
        {
            var buffer = _payloadBuffer;
            if (buffer == null)
                return;

            _payloadBuffer = null;
            _payloadLength = 0;
            if (_pooled)
                ByteArrayPool.Return(buffer);
        }
    }
}
