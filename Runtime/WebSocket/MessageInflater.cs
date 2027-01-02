using System;
using System.Buffers.Binary;
using System.IO;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Managed raw DEFLATE decoder (RFC 1951) for the inbound messages of one connection (RFC 7692 section 7.2.2).
    /// When the server may take its LZ77 window over from message to message (no <c>server_no_context_takeover</c>
    /// agreed) it keeps the last 32768 bytes it decoded, so a message may refer back into earlier ones.
    /// </summary>
    /// <remarks>
    /// Not a <see cref="System.IO.Compression.DeflateStream"/>: that one stops for good at a final block, which a
    /// message may contain anywhere (RFC 7692 sections 7.2.1 and 7.2.3.4), and it reports neither that nor a message
    /// that ends inside a block, so a shortened message would reach the application (#2021). This decoder is also the
    /// same code on every runtime. The 00 00 FF FF the sender removed from the end can only be the length fields of an
    /// empty stored block (RFC 7692 section 7.2.1), so a payload is complete when it ends right before them; they are
    /// never read as anything else, which could make a shortened payload look complete.
    /// Output is bounded by the caller's stream; work is linear in input plus output, with no recursion. After an
    /// exception a kept window is unusable. Not thread-safe.
    /// </remarks>
    internal sealed class MessageInflater
    {
        private const int EndOfBlock = 256;
        private const int MaxLiteralCodes = 286;
        private const int MaxDistanceCodes = 30;
        private const int MaxCodes = 288;

        // The entries the tables of any dynamic block need with their root bits, found by exhaustive search with zlib's
        // examples/enough.c: "enough 286 9 15" and "enough 30 8 15".
        private const int MaxLiteralEntries = 852;
        private const int MaxDistanceEntries = 400;

        // The order in which a dynamic block sends the lengths of its code length codes (RFC 1951 section 3.2.7).
        private static readonly byte[] CodeLengthOrder =
        {
            16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
        };

        // What each symbol means (HuffmanTable.Entry). Declared before the fixed tables, which are built from them.
        private static readonly int[] LiteralEntries = BuildLiteralEntries();
        private static readonly int[] DistanceEntries = BuildBaseEntries(
            SyncFlushDeflater.DistanceBase, SyncFlushDeflater.DistanceExtraBits, firstSymbol: 0, symbolCount: 32);
        private static readonly int[] PlainEntries = BuildPlainEntries(MaxCodes);

        private static readonly HuffmanTable FixedLiterals = BuildFixedLiterals();
        private static readonly HuffmanTable FixedDistances = BuildFixedDistances();

        // Null when no message may refer to an earlier one.
        private readonly DeflateHistory _history;
        private readonly HuffmanTable _literals = new HuffmanTable(MaxLiteralEntries);
        private readonly HuffmanTable _distances = new HuffmanTable(MaxDistanceEntries);
        private readonly byte[] _codeLengths = new byte[MaxLiteralCodes + MaxDistanceCodes];

        /// <summary>Creates an inflater for one connection's inbound messages.</summary>
        /// <param name="keepWindow">Whether a message may refer back into earlier ones (context takeover).</param>
        public MessageInflater(bool keepWindow)
        {
            if (keepWindow)
                _history = new DeflateHistory();
        }

        /// <summary>
        /// Decodes one message into <paramref name="output"/> and adds it to the window, if one is kept.
        /// </summary>
        /// <exception cref="InvalidDataException">The payload is not a DEFLATE message.</exception>
        /// <exception cref="WebSocketException">The message does not fit into <paramref name="output"/>.</exception>
        public void Inflate(ReadOnlySpan<byte> payload, PooledMessageStream output)
        {
            // A sender whose flush had nothing to write; it has no block and changes no window.
            if (payload.IsEmpty)
                return;

            var input = new BitReader(payload);
            while (true)
            {
                bool final = input.Read(1) != 0;
                bool complete = final;
                switch (input.Read(2))
                {
                    case 0:
                        input.AlignToByte();
                        // The message ends with this empty block, whose 00 00 FF FF the sender removed.
                        if (input.AtEnd)
                        {
                            _history?.Append(output.WrittenSpan);
                            return;
                        }

                        complete |= CopyStored(ref input, output) == 0;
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

                // Some servers leave out the empty block behind a final one, or do not remove the 00 00 FF FF. The
                // message is complete then too, and such servers worked before #2021. Not with a kept window, where
                // it was never accepted.
                if (complete && _history == null && input.AtEnd)
                    return;
            }
        }

        /// <summary>Copies a stored block, from its length fields on, and returns its length.</summary>
        private static int CopyStored(ref BitReader input, PooledMessageStream output)
        {
            int length = input.Read(16);
            if (input.Read(16) != (length ^ 0xFFFF))
                throw new InvalidDataException("Stored DEFLATE block with a wrong length check.");

            input.AlignToByte();
            ThrowIfTooLarge(output, length);
            input.CopyTo(output, length);
            return length;
        }

        private void DecodeBlock(
            ref BitReader input,
            HuffmanTable literals,
            HuffmanTable distances,
            PooledMessageStream output)
        {
            while (true)
            {
                if (DecodeFast(ref input, literals, distances, output))
                    return;

                // One symbol with every check: near an end of the payload or the array, or a match into the window.
                int entry = literals.Decode(ref input);
                switch (entry & HuffmanTable.KindMask)
                {
                    case HuffmanTable.LiteralKind:
                        ThrowIfTooLarge(output, 1);
                        output.WriteByte((byte)(entry >> HuffmanTable.ValueShift));
                        continue;
                    case HuffmanTable.EndOfBlockKind:
                        return;
                    case HuffmanTable.InvalidKind:
                        throw new InvalidDataException("Invalid DEFLATE length code.");
                }

                int length = (entry >> HuffmanTable.ValueShift) + input.Read(HuffmanTable.ExtraBits(entry));

                entry = distances.Decode(ref input);
                if ((entry & HuffmanTable.KindMask) == HuffmanTable.InvalidKind)
                    throw new InvalidDataException("Invalid DEFLATE distance code.");
                int distance = (entry >> HuffmanTable.ValueShift) + input.Read(HuffmanTable.ExtraBits(entry));

                ThrowIfTooLarge(output, length);
                CopyMatch(output, distance, length);
            }
        }

        /// <summary>
        /// Decodes symbols while the payload has 8 more bytes to load, the output array has room and matches stay inside
        /// this message. True at the end of the block; false at the first symbol that
        /// needs the caller's checks, which is then still unread.
        /// </summary>
        private static bool DecodeFast(
            ref BitReader input,
            HuffmanTable literals,
            HuffmanTable distances,
            PooledMessageStream output)
        {
            ArraySegment<byte> free = output.FreeSpace;
            byte[] array = free.Array;
            int start = free.Offset;
            int end = start + free.Count;
            int written = start;

            int[] literalTable = literals.Entries;
            int[] distanceTable = distances.Entries;
            ReadOnlySpan<byte> payload = input.Payload;
            int position = input.Position;
            ulong bits = input.Bits;
            int bitCount = input.BitCount;
            bool endOfBlock = false;

            while (written < end)
            {
                // A length and a distance with their extra bits take at most 48 bits.
                if (bitCount < 48)
                {
                    if (payload.Length - position < sizeof(ulong))
                        break;
                    bits |= BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(position)) << bitCount;
                    int loaded = (63 - bitCount) >> 3;
                    position += loaded;
                    bitCount += loaded << 3;
                }

                int entry = literalTable[(int)bits & HuffmanTable.LiteralRootMask];
                int kind = entry & HuffmanTable.KindMask;
                if (kind == HuffmanTable.LiteralKind)
                {
                    // The loaded bits usually hold more literals.
                    do
                    {
                        array[written++] = (byte)(entry >> HuffmanTable.ValueShift);
                        int literalBits = entry & HuffmanTable.CodeLengthMask;
                        bits >>= literalBits;
                        bitCount -= literalBits;
                        entry = literalTable[(int)bits & HuffmanTable.LiteralRootMask];
                    }
                    while ((entry & HuffmanTable.KindMask) == HuffmanTable.LiteralKind
                        && bitCount >= HuffmanTable.LiteralRootBits
                        && written < end);

                    continue;
                }

                if (kind == HuffmanTable.SubtableKind)
                {
                    entry = literalTable[HuffmanTable.SubtableIndex(entry, (int)bits, HuffmanTable.LiteralRootBits)];
                    kind = entry & HuffmanTable.KindMask;
                }

                int used = entry & HuffmanTable.CodeLengthMask;
                if (kind == HuffmanTable.LiteralKind)
                {
                    array[written++] = (byte)(entry >> HuffmanTable.ValueShift);
                    bits >>= used;
                    bitCount -= used;
                    continue;
                }

                if (kind != HuffmanTable.BaseKind)
                {
                    if (kind != HuffmanTable.EndOfBlockKind)
                        break;
                    bits >>= used;
                    bitCount -= used;
                    endOfBlock = true;
                    break;
                }

                // Nothing is consumed before the whole match is known to be one this loop can copy.
                ulong rest = bits >> used;
                int extraBits = HuffmanTable.ExtraBits(entry);
                int length = (entry >> HuffmanTable.ValueShift) + ((int)rest & ((1 << extraBits) - 1));
                rest >>= extraBits;
                used += extraBits;

                entry = distanceTable[(int)rest & HuffmanTable.DistanceRootMask];
                if ((entry & HuffmanTable.KindMask) == HuffmanTable.SubtableKind)
                    entry = distanceTable[HuffmanTable.SubtableIndex(entry, (int)rest, HuffmanTable.DistanceRootBits)];
                if ((entry & HuffmanTable.KindMask) != HuffmanTable.BaseKind)
                    break;

                int codeLength = entry & HuffmanTable.CodeLengthMask;
                rest >>= codeLength;
                extraBits = HuffmanTable.ExtraBits(entry);
                int distance = (entry >> HuffmanTable.ValueShift) + ((int)rest & ((1 << extraBits) - 1));
                used += codeLength + extraBits;
                if (length > end - written || distance > written)
                    break;

                bits >>= used;
                bitCount -= used;
                PooledMessageStream.CopyMatch(array, written, distance, length);
                written += length;
            }

            input.Position = position;
            input.BitCount = bitCount;
            // The bits above bitCount belong to bytes that Position has not passed.
            input.Bits = bits & ((1UL << bitCount) - 1);
            output.Advance(written - start);
            return endOfBlock;
        }

        private void CopyMatch(PooledMessageStream output, int distance, int length)
        {
            int beforeMessage = distance - output.WrittenLength;
            if (beforeMessage > 0)
            {
                ReadOnlySpan<byte> history = _history != null ? _history.Bytes : default;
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
            codeLengthCode.Build(
                new ReadOnlySpan<byte>(lengths, 0, CodeLengthOrder.Length),
                PlainEntries,
                HuffmanTable.CodeLengthRootBits,
                allowSingleCode: false);

            int total = literalCount + distanceCount;
            int index = 0;
            while (index < total)
            {
                int symbol = codeLengthCode.Decode(ref input) >> HuffmanTable.ValueShift;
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

            _literals.Build(
                new ReadOnlySpan<byte>(lengths, 0, literalCount),
                LiteralEntries,
                HuffmanTable.LiteralRootBits,
                allowSingleCode: true);
            _distances.Build(
                new ReadOnlySpan<byte>(lengths, literalCount, distanceCount),
                DistanceEntries,
                HuffmanTable.DistanceRootBits,
                allowSingleCode: true);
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

        private static int[] BuildPlainEntries(int symbolCount)
        {
            var entries = new int[symbolCount];
            for (int symbol = 0; symbol < entries.Length; symbol++)
                entries[symbol] = HuffmanTable.Entry(HuffmanTable.LiteralKind, symbol, extraBits: 0);
            return entries;
        }

        private static int[] BuildLiteralEntries()
        {
            int[] entries = BuildBaseEntries(
                SyncFlushDeflater.LengthBase, SyncFlushDeflater.LengthExtraBits, EndOfBlock + 1, MaxCodes);
            BuildPlainEntries(EndOfBlock).CopyTo(entries, 0);
            entries[EndOfBlock] = HuffmanTable.Entry(HuffmanTable.EndOfBlockKind, 0, extraBits: 0);
            return entries;
        }

        /// <summary>Length or distance codes; the symbols that no base is defined for are invalid.</summary>
        private static int[] BuildBaseEntries(ushort[] bases, byte[] extraBits, int firstSymbol, int symbolCount)
        {
            var entries = new int[symbolCount];
            for (int symbol = firstSymbol; symbol < symbolCount; symbol++)
            {
                int code = symbol - firstSymbol;
                entries[symbol] = code < bases.Length
                    ? HuffmanTable.Entry(HuffmanTable.BaseKind, bases[code], extraBits[code])
                    : HuffmanTable.Entry(HuffmanTable.InvalidKind, 0, extraBits: 0);
            }

            return entries;
        }

        private static HuffmanTable BuildFixedLiterals()
        {
            // RFC 1951 section 3.2.6. Codes 286 and 287 complete the table; their entries are invalid.
            Span<byte> lengths = stackalloc byte[MaxCodes];
            lengths.Slice(0, 144).Fill(8);
            lengths.Slice(144, 112).Fill(9);
            lengths.Slice(256, 24).Fill(7);
            lengths.Slice(280, 8).Fill(8);

            var table = new HuffmanTable(1 << HuffmanTable.LiteralRootBits);
            table.Build(lengths, LiteralEntries, HuffmanTable.LiteralRootBits, allowSingleCode: false);
            return table;
        }

        private static HuffmanTable BuildFixedDistances()
        {
            // Codes 30 and 31 complete the table; their entries are invalid.
            Span<byte> lengths = stackalloc byte[32];
            lengths.Fill(5);

            var table = new HuffmanTable(1 << HuffmanTable.DistanceRootBits);
            table.Build(lengths, DistanceEntries, HuffmanTable.DistanceRootBits, allowSingleCode: false);
            return table;
        }

        /// <summary>
        /// A canonical Huffman code (RFC 1951 section 3.2.2); rebuilt in place for each dynamic block. The next root bits
        /// of the input index the first entries; a longer code continues in a subtable behind them, as in zlib, so every
        /// code takes at most two lookups.
        /// </summary>
        private sealed class HuffmanTable
        {
            // An entry: the code's length, the number of extra bits behind the code, the kind of symbol, and its value
            // (the literal, or the base the extra bits are added to). For a subtable: the number of bits that index it,
            // and where it starts.
            public const int CodeLengthMask = 0xF;
            public const int KindMask = 0x700;
            public const int LiteralKind = 0;
            public const int BaseKind = 0x100;
            public const int EndOfBlockKind = 0x200;
            public const int InvalidKind = 0x300;
            public const int SubtableKind = 0x400;
            public const int ValueShift = 16;

            public const int LiteralRootBits = 9;
            public const int LiteralRootMask = (1 << LiteralRootBits) - 1;
            public const int DistanceRootBits = 8;
            public const int DistanceRootMask = (1 << DistanceRootBits) - 1;
            public const int CodeLengthRootBits = 7;

            private const int MaxBits = 15;
            private const int ExtraBitsShift = 4;

            // No code has these bits. An invalid symbol's entry has a code length as well.
            private const int NoCode = InvalidKind;

            /// <summary>The root entries, by the next root bits, and the subtables behind them.</summary>
            public readonly int[] Entries;

            private int _rootBits;

            public HuffmanTable(int maxEntries)
            {
                Entries = new int[maxEntries];
            }

            /// <summary>A symbol's entry without its code length, which <see cref="Build"/> adds.</summary>
            public static int Entry(int kind, int value, int extraBits) =>
                (value << ValueShift) | kind | (extraBits << ExtraBitsShift);

            public static int ExtraBits(int entry) => (entry >> ExtraBitsShift) & 0xF;

            /// <summary>Where the code at the start of <paramref name="bits"/> is in the subtable of a root entry.</summary>
            public static int SubtableIndex(int rootEntry, int bits, int rootBits) =>
                (rootEntry >> ValueShift) + ((bits >> rootBits) & ((1 << (rootEntry & CodeLengthMask)) - 1));

            /// <summary>
            /// Accepts what zlib accepts: a complete code, or with <paramref name="allowSingleCode"/> also a single
            /// one-bit code or none at all. <paramref name="symbolEntries"/> says what each symbol means.
            /// </summary>
            public void Build(ReadOnlySpan<byte> lengths, int[] symbolEntries, int rootBits, bool allowSingleCode)
            {
                int[] table = Entries;
                _rootBits = rootBits;

                Span<int> count = stackalloc int[MaxBits + 1];
                count.Clear();
                foreach (byte codeLength in lengths)
                    count[codeLength]++;

                int symbolCount = lengths.Length - count[0];
                Span<int> nextIndex = stackalloc int[MaxBits + 1];
                int free = 1;
                int index = 0;
                int longest = 0;
                for (int i = 1; i <= MaxBits; i++)
                {
                    free = (free << 1) - count[i];
                    if (free < 0)
                        throw new InvalidDataException("Over-subscribed DEFLATE code.");

                    nextIndex[i] = index;
                    index += count[i];
                    if (count[i] != 0)
                        longest = i;
                }

                if (free > 0 && !(allowSingleCode && symbolCount == count[1]))
                    throw new InvalidDataException("Incomplete DEFLATE code.");

                // Every symbol with a code, by code length and then by value: the order of the codes.
                Span<ushort> symbols = stackalloc ushort[MaxCodes];
                for (int symbol = 0; symbol < lengths.Length; symbol++)
                {
                    int codeLength = lengths[symbol];
                    if (codeLength != 0)
                        symbols[nextIndex[codeLength]++] = (ushort)symbol;
                }

                int rootSize = 1 << rootBits;
                if (free > 0)
                {
                    new Span<int>(table, 0, rootSize).Fill(NoCode);
                    if (symbolCount == 1)
                    {
                        int only = symbolEntries[symbols[0]] | 1;
                        for (int i = 0; i < rootSize; i += 2)
                            table[i] = only;
                    }

                    return;
                }

                // The code is complete, so it fills every entry. Codes of one length fill that many bits' worth of the
                // table; each further bit doubles it.
                int code = 0;
                index = 0;
                int rootLength = Math.Min(rootBits, longest);
                for (int length = 1; length <= rootBits; length++)
                {
                    int size = 1 << length;
                    if (length > 1)
                        Array.Copy(table, 0, table, size >> 1, size >> 1);
                    if (length > rootLength)
                        continue;

                    for (int left = count[length]; left > 0; left--)
                    {
                        table[code] = symbolEntries[symbols[index++]] | length;
                        code = NextCode(code, length);
                    }
                }

                int rootPrefix = -1;
                int start = 0;
                int end = rootSize;
                for (int length = rootBits + 1; length <= longest; length++)
                {
                    for (int left = count[length]; left > 0; left--)
                    {
                        if ((code & (rootSize - 1)) != rootPrefix)
                        {
                            rootPrefix = code & (rootSize - 1);
                            start = end;
                            int subtableBits = SubtableBits(count, length, left, rootBits);
                            end = start + (1 << subtableBits);
                            table[rootPrefix] = Entry(SubtableKind, start, extraBits: 0) | subtableBits;
                        }

                        int entry = symbolEntries[symbols[index++]] | length;
                        for (int i = start + (code >> rootBits); i < end; i += 1 << (length - rootBits))
                            table[i] = entry;
                        code = NextCode(code, length);
                    }
                }
            }

            /// <summary>
            /// The code after <paramref name="code"/>. Both are bit-reversed, because Huffman codes arrive most
            /// significant bit first (RFC 1951 section 3.1.1); a longer code goes on from the same value.
            /// </summary>
            private static int NextCode(int code, int length)
            {
                int bit = 1 << (length - 1);
                while ((code & bit) != 0)
                    bit >>= 1;
                return (code & (bit - 1)) | bit;
            }

            /// <summary>
            /// The bits that index a subtable whose first code is one of the <paramref name="left"/> last codes of
            /// <paramref name="length"/> bits: as many as the codes that fill it need. Ends because the code is complete.
            /// </summary>
            private static int SubtableBits(ReadOnlySpan<int> count, int length, int left, int rootBits)
            {
                int bits = length - rootBits;
                int open = (1 << bits) - left;
                while (open > 0)
                {
                    bits++;
                    open = (open << 1) - count[rootBits + bits];
                }

                return bits;
            }

            /// <summary>Reads one code and returns its symbol's entry.</summary>
            public int Decode(ref BitReader input)
            {
                int bits = input.Peek(MaxBits);
                int entry = Entries[bits & ((1 << _rootBits) - 1)];
                if ((entry & KindMask) == SubtableKind)
                    entry = Entries[SubtableIndex(entry, bits, _rootBits)];
                if (entry == NoCode)
                    throw new InvalidDataException("Invalid DEFLATE code.");

                input.Skip(entry & CodeLengthMask);
                return entry;
            }
        }

        /// <summary>Reads the payload, least significant bit first. Every read past its end throws.</summary>
        private ref struct BitReader
        {
            public BitReader(ReadOnlySpan<byte> payload)
            {
                Payload = payload;
                Position = 0;
                Bits = 0;
                BitCount = 0;
            }

            public ReadOnlySpan<byte> Payload { get; }

            // Written by DecodeFast, which works on copies of these three.

            /// <summary>The next byte to load into <see cref="Bits"/>.</summary>
            public int Position { get; set; }

            /// <summary>Loaded bits, the next one lowest; 0 above <see cref="BitCount"/>.</summary>
            public ulong Bits { get; set; }

            public int BitCount { get; set; }

            /// <summary>True when every bit was read.</summary>
            public bool AtEnd => BitCount == 0 && Position == Payload.Length;

            /// <summary>The next <paramref name="count"/> (at most 16) bits; those past the end are 0.</summary>
            public int Peek(int count)
            {
                if (BitCount < count)
                    Fill();
                return (int)Bits & ((1 << count) - 1);
            }

            /// <summary>Consumes bits <see cref="Peek"/> returned.</summary>
            public void Skip(int count)
            {
                if (count > BitCount)
                    ThrowTruncated();
                Bits >>= count;
                BitCount -= count;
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
                Position -= BitCount >> 3;
                Bits = 0;
                BitCount = 0;
            }

            /// <summary>Copies whole bytes; only after <see cref="AlignToByte"/>.</summary>
            public void CopyTo(PooledMessageStream output, int count)
            {
                if (count > Payload.Length - Position)
                    ThrowTruncated();

                output.Write(Payload.Slice(Position, count));
                Position += count;
            }

            private void Fill()
            {
                while (BitCount <= 56 && Position < Payload.Length)
                {
                    Bits |= (ulong)Payload[Position] << BitCount;
                    BitCount += 8;
                    Position++;
                }
            }

            private static void ThrowTruncated() =>
                throw new InvalidDataException("The compressed message ends inside a DEFLATE block.");
        }
    }
}
