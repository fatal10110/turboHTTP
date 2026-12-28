using System;
using System.IO;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Managed raw DEFLATE decoder (RFC 1951) for the inbound messages of one connection whose server may take its
    /// LZ77 window over from message to message (no <c>server_no_context_takeover</c> agreed, RFC 7692 section
    /// 7.2.2). It keeps the last 32768 bytes it decoded, so a message may refer back into earlier ones.
    /// </summary>
    /// <remarks>
    /// Not a kept <see cref="System.IO.Compression.DeflateStream"/>: that one stops for good at a final block, which a
    /// message may contain anywhere (RFC 7692 sections 7.2.1 and 7.2.3.4) while the window lives on, and it reports
    /// neither that nor a message that ends inside a block, so the next message would decode to wrong bytes. This
    /// decoder is also the same code on every runtime. A message must end exactly at the end of a block once
    /// 00 00 FF FF is appended. Output is bounded by the caller's stream; work is linear in input plus output, with
    /// no recursion. After an exception the window is unusable. Not thread-safe.
    /// </remarks>
    internal sealed class ContextTakeoverInflater
    {
        private const int EndOfBlock = 256;
        private const int MaxLiteralCodes = 286;
        private const int MaxDistanceCodes = 30;

        // The order in which a dynamic block sends the lengths of its code length codes (RFC 1951 section 3.2.7).
        private static readonly byte[] CodeLengthOrder =
        {
            16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
        };

        private static readonly HuffmanTable FixedLiterals = BuildFixedLiterals();
        private static readonly HuffmanTable FixedDistances = BuildFixedDistances();

        private readonly DeflateHistory _history = new DeflateHistory();
        private readonly HuffmanTable _literals = new HuffmanTable();
        private readonly HuffmanTable _distances = new HuffmanTable();
        private readonly byte[] _codeLengths = new byte[MaxLiteralCodes + MaxDistanceCodes];

        /// <summary>
        /// Decodes one message into <paramref name="output"/> and adds it to the window.
        /// </summary>
        /// <exception cref="InvalidDataException">The payload is not a DEFLATE message.</exception>
        /// <exception cref="WebSocketException">The message does not fit into <paramref name="output"/>.</exception>
        public void Inflate(ReadOnlySpan<byte> payload, PooledMessageStream output)
        {
            // A sender whose flush had nothing to write; it has no block and changes no window.
            if (payload.IsEmpty)
                return;

            var input = new BitReader(payload);
            do
            {
                bool final = input.Read(1) != 0;
                switch (input.Read(2))
                {
                    case 0:
                        CopyStored(ref input, output);
                        break;
                    case 1:
                        DecodeBlock(ref input, FixedLiterals, FixedDistances, output);
                        break;
                    case 2:
                        ReadDynamicTables(ref input);
                        DecodeBlock(ref input, _literals, _distances, output);
                        break;
                    default:
                        throw new InvalidDataException("Reserved DEFLATE block type.");
                }

                // The next block follows at a byte boundary (RFC 7692 section 7.2.1); the window stays.
                if (final)
                    input.AlignToByte();
            }
            while (!input.AtEnd);

            _history.Append(output.WrittenSpan);
        }

        private static void CopyStored(ref BitReader input, PooledMessageStream output)
        {
            input.AlignToByte();
            int length = input.Read(16);
            if (input.Read(16) != (length ^ 0xFFFF))
                throw new InvalidDataException("Stored DEFLATE block with a wrong length check.");

            input.AlignToByte();
            ThrowIfTooLarge(output, length);
            input.CopyTo(output, length);
        }

        private void DecodeBlock(
            ref BitReader input,
            HuffmanTable literals,
            HuffmanTable distances,
            PooledMessageStream output)
        {
            while (true)
            {
                int symbol = literals.Decode(ref input);
                if (symbol < EndOfBlock)
                {
                    ThrowIfTooLarge(output, 1);
                    output.WriteByte((byte)symbol);
                    continue;
                }

                if (symbol == EndOfBlock)
                    return;

                int lengthCode = symbol - EndOfBlock - 1;
                if (lengthCode >= SyncFlushDeflater.LengthBase.Length)
                    throw new InvalidDataException("Invalid DEFLATE length code.");
                int length = SyncFlushDeflater.LengthBase[lengthCode]
                    + input.Read(SyncFlushDeflater.LengthExtraBits[lengthCode]);

                int distanceCode = distances.Decode(ref input);
                if (distanceCode >= SyncFlushDeflater.DistanceBase.Length)
                    throw new InvalidDataException("Invalid DEFLATE distance code.");
                int distance = SyncFlushDeflater.DistanceBase[distanceCode]
                    + input.Read(SyncFlushDeflater.DistanceExtraBits[distanceCode]);

                ThrowIfTooLarge(output, length);
                CopyMatch(output, distance, length);
            }
        }

        private void CopyMatch(PooledMessageStream output, int distance, int length)
        {
            int beforeMessage = distance - output.WrittenLength;
            if (beforeMessage > 0)
            {
                ReadOnlySpan<byte> history = _history.Bytes;
                if (beforeMessage > history.Length)
                    throw new InvalidDataException("DEFLATE distance goes back past the first message.");

                int fromHistory = Math.Min(beforeMessage, length);
                output.Write(history.Slice(history.Length - beforeMessage, fromHistory));
                length -= fromHistory;
            }

            if (length > 0)
                output.Repeat(distance, length);
        }

        /// <summary>Reads a dynamic block's two code tables (RFC 1951 section 3.2.7), as strictly as zlib.</summary>
        private void ReadDynamicTables(ref BitReader input)
        {
            int literalCount = input.Read(5) + 257;
            int distanceCount = input.Read(5) + 1;
            int codeLengthCount = input.Read(4) + 4;
            if (literalCount > MaxLiteralCodes || distanceCount > MaxDistanceCodes)
                throw new InvalidDataException("Too many DEFLATE length or distance codes.");

            byte[] lengths = _codeLengths;
            Array.Clear(lengths, 0, CodeLengthOrder.Length);
            for (int i = 0; i < codeLengthCount; i++)
                lengths[CodeLengthOrder[i]] = (byte)input.Read(3);

            // The literal table holds the code length code until the lengths are read.
            HuffmanTable codeLengthCode = _literals;
            codeLengthCode.Build(new ReadOnlySpan<byte>(lengths, 0, CodeLengthOrder.Length), allowSingleCode: false);

            int total = literalCount + distanceCount;
            int index = 0;
            while (index < total)
            {
                int symbol = codeLengthCode.Decode(ref input);
                if (symbol < 16)
                {
                    lengths[index++] = (byte)symbol;
                    continue;
                }

                byte repeated = 0;
                int count;
                if (symbol == 16)
                {
                    if (index == 0)
                        throw new InvalidDataException("DEFLATE code length repeat without a length before it.");
                    repeated = lengths[index - 1];
                    count = 3 + input.Read(2);
                }
                else
                {
                    count = symbol == 17 ? 3 + input.Read(3) : 11 + input.Read(7);
                }

                if (count > total - index)
                    throw new InvalidDataException("DEFLATE code length repeat past the last code.");
                new Span<byte>(lengths, index, count).Fill(repeated);
                index += count;
            }

            if (lengths[EndOfBlock] == 0)
                throw new InvalidDataException("DEFLATE block without an end-of-block code.");

            _literals.Build(new ReadOnlySpan<byte>(lengths, 0, literalCount), allowSingleCode: true);
            _distances.Build(new ReadOnlySpan<byte>(lengths, literalCount, distanceCount), allowSingleCode: true);
        }

        private static void ThrowIfTooLarge(PooledMessageStream output, int count)
        {
            if (count > output.Remaining)
            {
                throw new WebSocketException(
                    WebSocketError.DecompressedMessageTooLarge,
                    "Decompressed payload exceeds configured MaxMessageSize.");
            }
        }

        private static HuffmanTable BuildFixedLiterals()
        {
            // RFC 1951 section 3.2.6. Codes 286 and 287 complete the table; DecodeBlock rejects them.
            Span<byte> lengths = stackalloc byte[288];
            lengths.Slice(0, 144).Fill(8);
            lengths.Slice(144, 112).Fill(9);
            lengths.Slice(256, 24).Fill(7);
            lengths.Slice(280, 8).Fill(8);

            var table = new HuffmanTable();
            table.Build(lengths, allowSingleCode: false);
            return table;
        }

        private static HuffmanTable BuildFixedDistances()
        {
            // Codes 30 and 31 complete the table; DecodeBlock rejects them.
            Span<byte> lengths = stackalloc byte[32];
            lengths.Fill(5);

            var table = new HuffmanTable();
            table.Build(lengths, allowSingleCode: false);
            return table;
        }

        /// <summary>A canonical Huffman code (RFC 1951 section 3.2.2); rebuilt in place for each dynamic block.</summary>
        private sealed class HuffmanTable
        {
            private const int MaxBits = 15;
            private const int FastBits = 9;
            private const int SymbolBits = 9;

            // Indexed by the next FastBits input bits: the code's length and symbol, or 0 for a longer or unused code.
            private readonly ushort[] _fast = new ushort[1 << FastBits];
            private readonly ushort[] _count = new ushort[MaxBits + 1];
            // Every symbol with a code, by code length and then by value.
            private readonly ushort[] _symbols = new ushort[288];

            /// <summary>
            /// Accepts what zlib accepts: a complete code, or with <paramref name="allowSingleCode"/> also a single
            /// one-bit code or none at all.
            /// </summary>
            public void Build(ReadOnlySpan<byte> lengths, bool allowSingleCode)
            {
                Array.Clear(_fast, 0, _fast.Length);
                Array.Clear(_count, 0, _count.Length);
                foreach (byte length in lengths)
                    _count[length]++;

                int symbolCount = lengths.Length - _count[0];
                _count[0] = 0;

                Span<int> nextCode = stackalloc int[MaxBits + 1];
                Span<int> nextIndex = stackalloc int[MaxBits + 1];
                int free = 1;
                int code = 0;
                int index = 0;
                for (int length = 1; length <= MaxBits; length++)
                {
                    free = (free << 1) - _count[length];
                    if (free < 0)
                        throw new InvalidDataException("Over-subscribed DEFLATE code.");

                    code <<= 1;
                    nextCode[length] = code;
                    nextIndex[length] = index;
                    code += _count[length];
                    index += _count[length];
                }

                if (free > 0 && !(allowSingleCode && symbolCount == _count[1]))
                    throw new InvalidDataException("Incomplete DEFLATE code.");

                for (int symbol = 0; symbol < lengths.Length; symbol++)
                {
                    int length = lengths[symbol];
                    if (length == 0)
                        continue;

                    _symbols[nextIndex[length]++] = (ushort)symbol;
                    int symbolCode = nextCode[length]++;
                    if (length > FastBits)
                        continue;

                    // Huffman codes arrive most significant bit first (RFC 1951 section 3.1.1).
                    var entry = (ushort)((length << SymbolBits) | symbol);
                    for (int i = SyncFlushDeflater.Reverse(symbolCode, length); i < _fast.Length; i += 1 << length)
                        _fast[i] = entry;
                }
            }

            public int Decode(ref BitReader input)
            {
                int bits = input.Peek(MaxBits);
                int entry = _fast[bits & ((1 << FastBits) - 1)];
                if (entry != 0)
                {
                    input.Skip(entry >> SymbolBits);
                    return entry & ((1 << SymbolBits) - 1);
                }

                int code = 0;
                int first = 0;
                int index = 0;
                for (int length = 1; length <= MaxBits; length++)
                {
                    code |= bits & 1;
                    bits >>= 1;
                    int count = _count[length];
                    if (code - first < count)
                    {
                        input.Skip(length);
                        return _symbols[index + code - first];
                    }

                    index += count;
                    first = (first + count) << 1;
                    code <<= 1;
                }

                throw new InvalidDataException("Invalid DEFLATE code.");
            }
        }

        /// <summary>
        /// Reads the payload and the 00 00 FF FF the sender removed from its end (RFC 7692 section 7.2.2), least
        /// significant bit first. Every read past that end throws.
        /// </summary>
        private ref struct BitReader
        {
            private readonly ReadOnlySpan<byte> _payload;
            private readonly int _end;
            private int _position;
            private ulong _bits;
            private int _bitCount;

            public BitReader(ReadOnlySpan<byte> payload)
            {
                _payload = payload;
                _end = checked(payload.Length + DeflatePayloadStream.Tail.Length);
                _position = 0;
                _bits = 0;
                _bitCount = 0;
            }

            /// <summary>True when every bit was read.</summary>
            public bool AtEnd => _bitCount == 0 && _position == _end;

            /// <summary>The next <paramref name="count"/> (at most 16) bits; those past the end are 0.</summary>
            public int Peek(int count)
            {
                if (_bitCount < count)
                    Fill();
                return (int)_bits & ((1 << count) - 1);
            }

            /// <summary>Consumes bits <see cref="Peek"/> returned.</summary>
            public void Skip(int count)
            {
                if (count > _bitCount)
                    ThrowTruncated();
                _bits >>= count;
                _bitCount -= count;
            }

            public int Read(int count)
            {
                int value = Peek(count);
                Skip(count);
                return value;
            }

            /// <summary>Skips the rest of a partly read byte and unreads the whole bytes after it.</summary>
            public void AlignToByte()
            {
                _position -= _bitCount >> 3;
                _bits = 0;
                _bitCount = 0;
            }

            /// <summary>Copies whole bytes; only after <see cref="AlignToByte"/>.</summary>
            public void CopyTo(PooledMessageStream output, int count)
            {
                if (count > _end - _position)
                    ThrowTruncated();

                int fromPayload = Math.Max(0, Math.Min(count, _payload.Length - _position));
                if (fromPayload > 0)
                    output.Write(_payload.Slice(_position, fromPayload));
                if (count > fromPayload)
                {
                    int tailOffset = _position + fromPayload - _payload.Length;
                    output.Write(new ReadOnlySpan<byte>(DeflatePayloadStream.Tail, tailOffset, count - fromPayload));
                }

                _position += count;
            }

            private void Fill()
            {
                while (_bitCount <= 56 && _position < _end)
                {
                    byte next = _position < _payload.Length
                        ? _payload[_position]
                        : DeflatePayloadStream.Tail[_position - _payload.Length];
                    _bits |= (ulong)next << _bitCount;
                    _bitCount += 8;
                    _position++;
                }
            }

            private static void ThrowTruncated() =>
                throw new InvalidDataException("The compressed message ends inside a DEFLATE block.");
        }
    }
}
