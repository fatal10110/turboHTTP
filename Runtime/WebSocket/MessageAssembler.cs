using System;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Reassembles fragmented data frames into complete messages. The frame reader stages each fragment here
    /// before it reads the payload, so the payload lands in one pooled buffer per message, without a copy (#1096).
    /// Control frames are surfaced immediately and do not affect fragment state.
    /// Used by one receive loop only.
    /// </summary>
    internal sealed class MessageAssembler
    {
        private const int MaxArrayLength = 0x7FFFFFC7;

        private readonly int _maxMessageSize;
        private readonly int _maxFragmentCount;

        // The one message this assembler hands out, again for every message (#1146).
        private readonly WebSocketAssembledMessage _message = new WebSocketAssembledMessage();

        // The payload of the fragmented message so far, bytes [0, _accumulatedPayloadBytes); null while it is empty.
        private byte[] _messageBuffer;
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
        /// Accepts the next fragment by its header, before its payload is read, and returns where the payload goes:
        /// <paramref name="payloadLength"/> bytes of the message buffer from <paramref name="offset"/>. The
        /// assembler keeps the buffer. The reader has checked that the opcode fits the fragmentation state; the
        /// fragment-count and message-size limits are checked here, before the buffer grows.
        /// </summary>
        /// <returns>The message buffer; null while the message is empty.</returns>
        internal byte[] StageFragment(
            WebSocketOpcode opcode,
            byte rsvBits,
            bool isFinal,
            int payloadLength,
            out int offset)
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

            offset = _accumulatedPayloadBytes;
            EnsureCapacity(offset + payloadLength, isFinal);
            _accumulatedPayloadBytes = offset + payloadLength;
            _fragmentCount++;
            _fragmentStaged = true;
            return _messageBuffer;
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
        /// Clears fragment state and returns the message buffer. Never called while a read into it is in flight.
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
            ByteArrayPool.Return(buffer);
        }

        /// <summary>
        /// Doubles the buffer up to the message limit, so growing copies each byte about once on average however
        /// finely the message is fragmented. The last fragment gives the message size: no spare room is requested.
        /// </summary>
        private void EnsureCapacity(int required, bool isFinal)
        {
            int capacity = _messageBuffer?.Length ?? 0;
            if (required <= capacity)
                return;

            int requested = isFinal
                ? required
                : (int)Math.Max(required, Math.Min(2L * capacity, Math.Min(_maxMessageSize, MaxArrayLength)));

            var grown = ByteArrayPool.Rent(requested);
            if (_accumulatedPayloadBytes > 0)
                Buffer.BlockCopy(_messageBuffer, 0, grown, 0, _accumulatedPayloadBytes);

            ByteArrayPool.Return(_messageBuffer);
            _messageBuffer = grown;
        }

        private WebSocketAssembledMessage TakeFragmentedMessage()
        {
            _message.Assign(_fragmentedOpcode, _messageBuffer, _accumulatedPayloadBytes, _fragmentedFirstRsvBits);
            _messageBuffer = null;
            Reset();
            return _message;
        }

        private WebSocketAssembledMessage CreateMessageFromLease(WebSocketFrameReadLease frameLease)
        {
            var frame = frameLease.Frame;
            var buffer = frameLease.DetachPayloadBuffer(out var length);
            _message.Assign(frame.Opcode, buffer, length, frame.RsvBits);
            return _message;
        }
    }

    /// <summary>
    /// Leased assembled message payload.
    /// Dispose to return pooled payload buffer to ArrayPool. One instance per assembler, valid until the next
    /// message (#1146).
    /// </summary>
    internal sealed class WebSocketAssembledMessage : IDisposable
    {
        private byte[] _payloadBuffer;
        private int _payloadLength;

        internal void ThrowIfHeld()
        {
            if (_payloadBuffer != null)
                throw new InvalidOperationException("The previous message was not disposed.");
        }

        internal void Assign(WebSocketOpcode opcode, byte[] payloadBuffer, int payloadLength, byte rsvBits)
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

        internal byte[] DetachPayloadBuffer(out int length)
        {
            var buffer = _payloadBuffer;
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
            ByteArrayPool.Return(buffer);
        }
    }
}
