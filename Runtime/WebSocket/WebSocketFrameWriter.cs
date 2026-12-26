using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Writes masked client WebSocket frames to a stream.
    /// Not thread-safe; callers must serialize sends.
    /// </summary>
    internal sealed class WebSocketFrameWriter : IDisposable
    {
        private const int MaxHeaderLength = 14;

        /// <summary>
        /// Payload bytes masked and written at once (#1149): a frame up to the default fragmentation threshold is
        /// one stream write. It caps the pooled write buffer, whatever threshold the connection is configured with.
        /// </summary>
        internal const int MaxPayloadBytesPerWrite = WebSocketConstants.DefaultFragmentationThreshold;

        private const int MaskKeyBatchByteSize = 256; // 64 mask keys * 4 bytes

        private readonly RandomNumberGenerator _rng;
        private readonly byte[] _maskKeyBatchBuffer;
        private int _maskKeyBatchOffset;
        private int _disposed;

        public WebSocketFrameWriter()
        {
            _rng = RandomNumberGenerator.Create();
            if (_rng == null)
                throw new PlatformNotSupportedException("Random number generator is unavailable.");

            _maskKeyBatchBuffer = new byte[MaskKeyBatchByteSize];
            _maskKeyBatchOffset = _maskKeyBatchBuffer.Length;
        }

        /// <summary>
        /// Wire length (header, mask key and payload) of the last frame started: valid once its write completed and
        /// until the next one starts, so the caller reads it before it lets go of the frame lock.
        /// </summary>
        public long LastFrameLength { get; private set; }

        public Task WritePingAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            ThrowIfDisposed();
            return WriteFrameAsync(stream, WebSocketOpcode.Ping, isFinal: true, payload, ct);
        }

        public Task WritePongAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            ThrowIfDisposed();
            return WriteFrameAsync(stream, WebSocketOpcode.Pong, isFinal: true, payload, ct);
        }

        public async Task WriteCloseAsync(
            Stream stream,
            WebSocketCloseCode code,
            string reason,
            CancellationToken ct)
        {
            ThrowIfDisposed();

            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            if (!WebSocketConstants.ValidateCloseCode((int)code, allowReservedLocal: false))
            {
                throw new WebSocketProtocolException(
                    WebSocketError.InvalidCloseCode,
                    "Close code is not valid for wire transmission.",
                    WebSocketCloseCode.ProtocolError);
            }

            reason = reason ?? string.Empty;

            int reasonBytes;
            int reasonChars;
            try
            {
                reasonBytes = WebSocketConstants.GetTruncatedCloseReasonByteCount(reason, out reasonChars);
            }
            catch (Exception ex)
            {
                throw new ArgumentException("Close reason is not valid UTF-8 encodable text.", nameof(reason), ex);
            }

            int payloadLength = 2 + reasonBytes;
            byte[] closePayload = ByteArrayPool.Rent(payloadLength);
            try
            {
                BinaryPrimitives.WriteUInt16BigEndian(
                    new Span<byte>(closePayload, 0, 2),
                    (ushort)code);

                if (reasonBytes > 0)
                {
                    _ = WebSocketConstants.StrictUtf8.GetBytes(
                        reason,
                        0,
                        reasonChars,
                        closePayload,
                        2);
                }

                await WriteFrameAsync(
                    stream,
                    WebSocketOpcode.Close,
                    isFinal: true,
                    new ReadOnlyMemory<byte>(closePayload, 0, payloadLength),
                    ct).ConfigureAwait(false);
            }
            finally
            {
                ByteArrayPool.Return(closePayload);
            }
        }

        /// <summary>
        /// Writes a single frame; client frames are always masked. The header leaves with the first payload chunk, any
        /// payload beyond <see cref="MaxPayloadBytesPerWrite"/> follows in further chunks, and the write buffer is held
        /// until the last chunk is written. One async method, so a pending write boxes one state machine (#1120).
        /// </summary>
        public async Task WriteFrameAsync(
            Stream stream,
            WebSocketOpcode opcode,
            bool isFinal,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct,
            byte rsvBits = 0)
        {
            ValidateFrame(stream, opcode, isFinal, payload, rsvBits);

            uint maskKey = NextMaskKey();
            int chunk = Math.Min(payload.Length, MaxPayloadBytesPerWrite);
            byte[] buffer = ByteArrayPool.Rent(MaxHeaderLength + chunk);
            try
            {
                int start = BuildHeader(buffer, opcode, isFinal, rsvBits, payload.Length, maskKey);
                LastFrameLength = (long)start + payload.Length;
                int offset = 0;
                do
                {
                    payload.Slice(offset, chunk).CopyTo(new Memory<byte>(buffer, start, chunk));
                    ApplyMaskInPlace(buffer, start, chunk, maskKey, offset);
                    // The Memory overload: the byte[] one costs a Task per pending write on a SAEA stream (#1814).
                    await stream.WriteAsync(new ReadOnlyMemory<byte>(buffer, 0, start + chunk), ct)
                        .ConfigureAwait(false);

                    start = 0;
                    offset += chunk;
                    chunk = Math.Min(payload.Length - offset, MaxPayloadBytesPerWrite);
                }
                while (chunk > 0);
            }
            finally
            {
                ByteArrayPool.Return(buffer);
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            _rng.Dispose();
        }

        private void ValidateFrame(
            Stream stream,
            WebSocketOpcode opcode,
            bool isFinal,
            ReadOnlyMemory<byte> payload,
            byte rsvBits)
        {
            ThrowIfDisposed();

            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            if (!WebSocketConstants.TryParseOpcode((byte)opcode, out _))
            {
                throw new ArgumentOutOfRangeException(nameof(opcode), opcode, "Unsupported or reserved opcode.");
            }

            if ((rsvBits & ~0x70) != 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(rsvBits),
                    rsvBits,
                    "Only RSV bits (0x70) can be set.");
            }

            if (WebSocketFrame.IsControlOpcode(opcode))
            {
                if (!isFinal)
                {
                    throw new ArgumentException(
                        "Control frames must not be fragmented.",
                        nameof(isFinal));
                }

                if (payload.Length > WebSocketConstants.MaxControlFramePayloadLength)
                {
                    throw new ArgumentException(
                        "Control frame payload exceeds 125 bytes.",
                        nameof(payload));
                }

                if (rsvBits != 0)
                {
                    throw new ArgumentException(
                        "Control frames must not set RSV bits.",
                        nameof(rsvBits));
                }
            }
        }

        private static int BuildHeader(
            byte[] buffer,
            WebSocketOpcode opcode,
            bool isFinal,
            byte rsvBits,
            int payloadLength,
            uint maskKey)
        {
            int offset = 0;
            buffer[offset++] = (byte)(((isFinal ? 1 : 0) << 7) | (rsvBits & 0x70) | ((byte)opcode & 0x0F));

            if (payloadLength <= 125)
            {
                buffer[offset++] = (byte)(0x80 | payloadLength);
            }
            else if (payloadLength <= ushort.MaxValue)
            {
                buffer[offset++] = 0xFE; // MASK set + 126 length indicator
                BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(buffer, offset, 2), (ushort)payloadLength);
                offset += 2;
            }
            else
            {
                buffer[offset++] = 0xFF; // MASK set + 127 length indicator
                BinaryPrimitives.WriteUInt64BigEndian(new Span<byte>(buffer, offset, 8), (ulong)payloadLength);
                offset += 8;
            }

            BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(buffer, offset, 4), maskKey);
            offset += 4;

            return offset;
        }

        // Callers serialize writes (the connection's frame lock), as frames on one stream require; the mask-key
        // batch needs no lock of its own (#1134).
        private uint NextMaskKey()
        {
            if (_maskKeyBatchOffset >= _maskKeyBatchBuffer.Length)
            {
                _rng.GetBytes(_maskKeyBatchBuffer);
                _maskKeyBatchOffset = 0;
            }

            uint maskKey = BinaryPrimitives.ReadUInt32BigEndian(
                new ReadOnlySpan<byte>(_maskKeyBatchBuffer, _maskKeyBatchOffset, 4));

            _maskKeyBatchOffset += 4;
            return maskKey;
        }

        /// <summary>
        /// XORs payload octet i with key octet (i mod 4) (RFC 6455 section 5.3). <paramref name="payloadOffset"/> is the
        /// position in the payload of the first of the <paramref name="count"/> bytes at <paramref name="start"/>.
        /// </summary>
        internal static void ApplyMaskInPlace(
            byte[] buffer,
            int start,
            int count,
            uint maskKey,
            int payloadOffset)
        {
            // Rotated so its first (most significant) octet masks the first byte. A shift by 32 is a shift by 0 in C#.
            int rotation = (payloadOffset & 0x3) * 8;
            uint key = (maskKey << rotation) | (maskKey >> (32 - rotation));

            var bytes = new Span<byte>(buffer, start, count);
            for (int i = MaskWords(bytes, key); i < bytes.Length; i++)
                bytes[i] ^= (byte)(key >> (24 - ((i & 0x3) * 8)));
        }

        /// <summary>
        /// Masks the whole 8-byte words at the front of <paramref name="bytes"/> and returns how many bytes that is; fewer
        /// than eight are left. The first byte takes the most significant octet of <paramref name="key"/>.
        /// </summary>
        /// <remarks>
        /// The payload starts behind a 6, 8 or 14-byte header, so words are not aligned: BinaryPrimitives reads and
        /// writes them unaligned, where a span cast to ulong could fault on 32-bit ARM (#1150).
        /// </remarks>
        internal static int MaskWords(Span<byte> bytes, uint key)
        {
            // Little-endian words, the byte order of every target, so no word is swapped.
            uint littleEndianKey = BinaryPrimitives.ReverseEndianness(key);
            ulong wideKey = ((ulong)littleEndianKey << 32) | littleEndianKey;
            var rest = bytes;
            while (rest.Length >= sizeof(ulong))
            {
                BinaryPrimitives.WriteUInt64LittleEndian(rest, BinaryPrimitives.ReadUInt64LittleEndian(rest) ^ wideKey);
                rest = rest.Slice(sizeof(ulong));
            }

            return bytes.Length - rest.Length;
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(WebSocketFrameWriter));
        }
    }
}
