using System;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Accumulates the one field block a peer splits over HEADERS or PUSH_PROMISE and CONTINUATION frames
    /// (RFC 9113 Sections 4.3 and 6.10), within the byte and frame-count limits. The frames of a block are
    /// contiguous on the wire, so at most one block is open per connection, and it accumulates here
    /// independent of the stream: a block for a closed, cancelled or reset stream is still HPACK-decoded and
    /// the dynamic table stays in sync.
    /// Owned by one caller, the connection's read loop: no member is thread-safe. It never decodes the block
    /// and knows no stream state; the caller decodes <see cref="Bytes"/> once a frame carried END_HEADERS and
    /// then calls <see cref="Release"/>. A block that fits one frame never comes here.
    /// </summary>
    internal sealed class Http2HeaderBlockAssembler
    {
        /// <summary>
        /// CONTINUATION frames accepted per block (RFC 9113 Section 10.5.1). Raised when the byte limit
        /// needs more full-size frames (#681).
        /// </summary>
        internal const int MaxContinuationFrames = 128;

        private const int MinBufferBytes = 4096;

        private readonly int _maxBlockBytes;
        private int _continuationCount;

        /// <param name="maxBlockBytes">Hard limit on one encoded block; one full frame is always accepted.</param>
        internal Http2HeaderBlockAssembler(int maxBlockBytes)
        {
            _maxBlockBytes = maxBlockBytes;
        }

        /// <summary>The stream of the open block, 0 when none is open.</summary>
        internal int StreamId { get; private set; }

        /// <summary>True when the frame that opened the block carried END_STREAM.</summary>
        internal bool EndStream { get; private set; }

        /// <summary>True when PUSH_PROMISE opened the block.</summary>
        internal bool IsPushPromise { get; private set; }

        /// <summary>
        /// The pooled buffer with the block in its first <see cref="Length"/> bytes, valid until the next
        /// <see cref="TryAppend"/> or <see cref="Release"/>. Null when no block is open.
        /// </summary>
        internal byte[] Bytes { get; private set; }

        /// <summary>Bytes accumulated so far.</summary>
        internal int Length { get; private set; }

        /// <summary>
        /// RFC 9113 Section 6.10: while a block is open, any frame but CONTINUATION is a connection error of
        /// type PROTOCOL_ERROR.
        /// </summary>
        internal void ThrowIfInterruptedBy(Http2FrameType type)
        {
            if (StreamId != 0 && type != Http2FrameType.Continuation)
            {
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    $"Expected CONTINUATION for stream {StreamId}, got {type}");
            }
        }

        /// <summary>
        /// Opens a block with the fragment of a HEADERS or PUSH_PROMISE frame that has no END_HEADERS.
        /// </summary>
        /// <param name="frame">The opening frame.</param>
        /// <param name="offset">Start of the fragment in the frame payload.</param>
        /// <param name="length">Length of the fragment.</param>
        /// <param name="endStream">Whether the block ends the peer's side of the stream.</param>
        /// <param name="isPushPromise">Whether the frame is a PUSH_PROMISE.</param>
        /// <param name="maxFrameSize">The largest inbound frame accepted now; it can change between blocks.</param>
        /// <param name="overLimit">The limit the block exceeds, when this returns false.</param>
        /// <returns>False when the block is over a limit; nothing was buffered.</returns>
        internal bool TryBegin(
            Http2Frame frame,
            int offset,
            int length,
            bool endStream,
            bool isPushPromise,
            int maxFrameSize,
            out string overLimit)
        {
            if (!IsWithinByteLimit(length, maxFrameSize, out overLimit))
                return false;

            Store(frame.Payload, offset, length, length, maxFrameSize);
            _continuationCount = 0;
            EndStream = endStream;
            IsPushPromise = isPushPromise;
            StreamId = frame.StreamId;
            return true;
        }

        /// <summary>
        /// Appends a CONTINUATION frame to the open block. A frame without an open block, or for another
        /// stream, is a connection error of type PROTOCOL_ERROR (RFC 9113 Section 6.10).
        /// </summary>
        /// <param name="frame">The CONTINUATION frame.</param>
        /// <param name="maxFrameSize">The largest inbound frame accepted now.</param>
        /// <param name="overLimit">The limit the block exceeds, when this returns false.</param>
        /// <returns>False when the block is over a limit; the frame was not buffered.</returns>
        internal bool TryAppend(Http2Frame frame, int maxFrameSize, out string overLimit)
        {
            if (StreamId == 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "Unexpected CONTINUATION frame");

            if (StreamId != frame.StreamId)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    $"CONTINUATION for wrong stream (expected {StreamId}, got {frame.StreamId})");

            // RFC 9113 Section 10.5.1: bound the frame count (zero-length frames included) and the
            // accumulated bytes before buffering anything.
            int frameLimit = ContinuationFrameLimit(maxFrameSize);
            if (++_continuationCount > frameLimit)
            {
                overLimit = $"Header block exceeds {frameLimit} CONTINUATION frames";
                return false;
            }

            int newLength = Length + frame.Length;
            if (!IsWithinByteLimit(newLength, maxFrameSize, out overLimit))
                return false;

            Store(frame.Payload, 0, frame.Length, newLength, maxFrameSize);
            return true;
        }

        /// <summary>Closes the open block, if any, and returns its buffer to the pool.</summary>
        internal void Release()
        {
            var buffer = Bytes;
            Bytes = null;
            Length = 0;
            _continuationCount = 0;
            EndStream = false;
            IsPushPromise = false;
            StreamId = 0;
            if (buffer != null)
                ByteArrayPool.Return(buffer);
        }

        // Encoded block cap: the hard header block limit (at least the advertised header list size),
        // never below one full frame so a single-frame block that is accepted is also accepted when split.
        // Huffman codes can expand a field past its list size (RFC 7541 Appendix B); such a block is a
        // connection error, which RFC 9113 Section 10.5.1 allows.
        private int ByteLimit(int maxFrameSize) => Math.Max(maxFrameSize, _maxBlockBytes);

        // CONTINUATION count cap: 128, or more when the byte limit needs more full-size frames.
        private int ContinuationFrameLimit(int maxFrameSize) =>
            Math.Max(MaxContinuationFrames, ByteLimit(maxFrameSize) / maxFrameSize + 1);

        private bool IsWithinByteLimit(int length, int maxFrameSize, out string overLimit)
        {
            int limit = ByteLimit(maxFrameSize);
            overLimit = length > limit ? $"Header block of {length} bytes exceeds limit {limit}" : null;
            return overLimit == null;
        }

        private void Store(byte[] payload, int offset, int count, int newLength, int maxFrameSize)
        {
            EnsureCapacity(newLength, maxFrameSize);
            if (count > 0)
                Buffer.BlockCopy(payload, offset, Bytes, newLength - count, count);
            Length = newLength;
        }

        private void EnsureCapacity(int required, int maxFrameSize)
        {
            var current = Bytes;
            if (current != null && current.Length >= required)
                return;

            int grown = Math.Min(ByteLimit(maxFrameSize), Math.Max(MinBufferBytes, (current?.Length ?? 0) * 2));
            var next = ByteArrayPool.Rent(Math.Max(required, grown));
            if (current != null)
            {
                Buffer.BlockCopy(current, 0, next, 0, Length);
                ByteArrayPool.Return(current);
            }

            Bytes = next;
        }
    }
}
