using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// The inbound decoder's code tables (#2027) for dynamic blocks no usual encoder writes: the codes that fill the
    /// tables to their fixed size, and the incomplete ones zlib allows (RFC 1951 section 3.2.7).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketDeflateCodeTableTests
    {
        private const int LiteralCodes = 286;
        private const int DistanceCodes = 30;
        private const int EndOfBlock = 256;
        private const int WindowSize = 32768;

        private static readonly byte[] CodeLengthOrder =
        {
            16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
        };

        // Codes per length, from 1 bit on, that need the largest tables: 852 entries with 9 root bits for the literals,
        // 400 with 8 for the distances (zlib's examples/enough.c, "enough 286 9 15" and "enough 30 8 15").
        private static readonly int[] LargestLiteralTable = { 1, 1, 0, 0, 0, 0, 0, 0, 0, 233, 45, 1, 1, 0, 4 };
        private static readonly int[] LargestDistanceTable = { 1, 1, 1, 1, 1, 0, 0, 0, 13, 5, 1, 1, 1, 0, 4 };

        /// <summary>Every code of the largest tables decodes, whichever symbol has it, to what the runtime decodes.</summary>
        [Test]
        public void LargestTables_DecodeEverySymbol([Values(0, 1, 100, 255, 256, 285)] int firstSymbol)
        {
            byte[] literals = Lengths(LargestLiteralTable, LiteralCodes, firstSymbol);
            byte[] distances = Lengths(LargestDistanceTable, DistanceCodes, firstSymbol % DistanceCodes);

            var block = new DynamicBlock(literals, distances);
            for (int i = 0; i < WindowSize; i++)
                block.Literal(i % EndOfBlock);
            for (int code = EndOfBlock + 1; code < LiteralCodes; code++)
                block.Match(code, (code - EndOfBlock - 1) % DistanceCodes);
            for (int code = DistanceCodes - 1; code >= 0; code--)
                block.Match(EndOfBlock + 1 + code % 20, code);
            byte[] message = block.End();

            byte[] expected = DecodedByRuntime(message);
            Assert.Greater(expected.Length, WindowSize);
            CollectionAssert.AreEqual(expected, Inflate(message));
        }

        [Test]
        public void SingleDistanceCode_DecodesAndItsUnusedHalfFails()
        {
            byte[] message = SingleDistanceCode(before: null, match: true).End();
            CollectionAssert.AreEqual(Encoding.ASCII.GetBytes("ababa"), Inflate(message));

            AssertFails(() => SingleDistanceCode(before: null, match: false));
            AssertFails(() => NoDistanceCode(before: null));
        }

        /// <summary>The tables are built in place: a block must not see the codes of the one before it.</summary>
        [Test]
        public void BlockAfterTheLargestTables_UsesOnlyItsOwnCodes()
        {
            byte[] message = SingleDistanceCode(LargestTables(), match: true).End();
            CollectionAssert.AreEqual(DecodedByRuntime(message), Inflate(message));

            AssertFails(() => SingleDistanceCode(LargestTables(), match: false));
            AssertFails(() => NoDistanceCode(LargestTables()));
        }

        private static DynamicBlock LargestTables()
        {
            var block = new DynamicBlock(
                Lengths(LargestLiteralTable, LiteralCodes, firstSymbol: 0),
                Lengths(LargestDistanceTable, DistanceCodes, firstSymbol: 0));
            block.Literal('x');
            return block;
        }

        /// <summary>"ab" and a match with the only distance code, or with the bit that is no code.</summary>
        private static DynamicBlock SingleDistanceCode(DynamicBlock before, bool match)
        {
            var block = new DynamicBlock(FourCodes(), new byte[] { 0, 1 }, before);
            block.Literal('a');
            block.Literal('b');
            block.LengthOnly(EndOfBlock + 1);
            block.Bits(match ? 0 : 1, 1);
            return block;
        }

        /// <summary>"a" and a match in a block that says it has only literals.</summary>
        private static DynamicBlock NoDistanceCode(DynamicBlock before)
        {
            var block = new DynamicBlock(FourCodes(), new byte[] { 0 }, before);
            block.Literal('a');
            block.LengthOnly(EndOfBlock + 1);
            block.Bits(0, 1);
            return block;
        }

        private static byte[] FourCodes()
        {
            var lengths = new byte[LiteralCodes];
            lengths['a'] = 2;
            lengths['b'] = 2;
            lengths[EndOfBlock] = 2;
            lengths[EndOfBlock + 1] = 2;
            return lengths;
        }

        /// <summary>
        /// Fails near the end of the message, where symbols are decoded one by one, and in front of more data, where the
        /// fast loop runs: it needs up to 8 more bytes, and a literal here has 2 bits.
        /// </summary>
        private static void AssertFails(Func<DynamicBlock> create)
        {
            DynamicBlock block = create();
            Assert.Throws<InvalidDataException>(() => Inflate(block.End()), "near the end");

            for (int i = 0; i < 64; i++)
                block.Literal('a');
            Assert.Throws<InvalidDataException>(() => Inflate(block.End()), "in front of more data");
        }

        /// <summary>A code length per symbol, shortest first from <paramref name="firstSymbol"/> on.</summary>
        private static byte[] Lengths(int[] codesPerLength, int symbolCount, int firstSymbol)
        {
            var lengths = new byte[symbolCount];
            int symbol = firstSymbol;
            for (int length = 1; length <= codesPerLength.Length; length++)
            {
                for (int i = 0; i < codesPerLength[length - 1]; i++)
                    lengths[symbol++ % symbolCount] = (byte)length;
            }

            Assert.AreEqual(firstSymbol + symbolCount, symbol, "every symbol has a code");
            return lengths;
        }

        private static byte[] Inflate(byte[] message)
        {
            var output = new PooledMessageStream();
            try
            {
                output.Begin(initialCapacity: 256, maxLength: 1024 * 1024);
                new MessageInflater(keepWindow: false).Inflate(message, output);
                return output.WrittenSpan.ToArray();
            }
            finally
            {
                output.Release();
            }
        }

        private static byte[] DecodedByRuntime(byte[] message)
        {
            using var inflate = new DeflateStream(new MemoryStream(message), CompressionMode.Decompress);
            using var output = new MemoryStream();
            inflate.CopyTo(output);
            return output.ToArray();
        }

        /// <summary>Writes a final dynamic block with the given code lengths, behind another block if one is given.</summary>
        private sealed class DynamicBlock
        {
            private readonly List<byte> _bytes = new List<byte>();
            private readonly byte[] _literalLengths;
            private readonly byte[] _distanceLengths;
            private readonly int[] _literalCodes;
            private readonly int[] _distanceCodes;
            private int _bitCount;

            public DynamicBlock(byte[] literalLengths, byte[] distanceLengths, DynamicBlock before = null)
            {
                if (before != null)
                {
                    _bytes.AddRange(before.End());
                    _bytes[0] &= 0xFE; // no longer the final block
                    _bitCount = before._bitCount + before._literalLengths[EndOfBlock];
                }

                _literalLengths = literalLengths;
                _distanceLengths = distanceLengths;
                _literalCodes = Codes(literalLengths);
                _distanceCodes = Codes(distanceLengths);

                Bits(1, 1);
                Bits(2, 2);
                Bits(literalLengths.Length - 257, 5);
                Bits(distanceLengths.Length - 1, 5);

                // The lengths 0 to 15 as plain 4-bit codes, without the repeat codes.
                Bits(CodeLengthOrder.Length - 4, 4);
                foreach (byte symbol in CodeLengthOrder)
                    Bits(symbol < 16 ? 4 : 0, 3);
                foreach (byte length in literalLengths)
                    Code(length, 4);
                foreach (byte length in distanceLengths)
                    Code(length, 4);
            }

            public void Literal(int value) => Code(_literalCodes[value], _literalLengths[value]);

            /// <summary>A match with the largest extra bits of its length and the smallest of its distance.</summary>
            public void Match(int lengthCode, int distanceCode)
            {
                LengthOnly(lengthCode);
                Code(_distanceCodes[distanceCode], _distanceLengths[distanceCode]);
                Bits(0, distanceCode < 2 ? 0 : (distanceCode >> 1) - 1);
            }

            public void LengthOnly(int lengthCode)
            {
                Code(_literalCodes[lengthCode], _literalLengths[lengthCode]);
                int extraBits = lengthCode < 265 || lengthCode == 285 ? 0 : (lengthCode - 261) >> 2;
                Bits((1 << extraBits) - 1, extraBits);
            }

            /// <summary>The message so far, ended here.</summary>
            public byte[] End()
            {
                byte[] before = _bytes.ToArray();
                int bitCount = _bitCount;
                Literal(EndOfBlock);
                byte[] message = _bytes.ToArray();
                _bytes.Clear();
                _bytes.AddRange(before);
                _bitCount = bitCount;
                return message;
            }

            public void Bits(int value, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    if (_bitCount % 8 == 0)
                        _bytes.Add(0);
                    _bytes[_bytes.Count - 1] |= (byte)(((value >> i) & 1) << (_bitCount++ % 8));
                }
            }

            /// <summary>A Huffman code: most significant bit first (RFC 1951 section 3.1.1).</summary>
            private void Code(int code, int length)
            {
                Assert.Greater(length, 0, "the symbol has a code");
                for (int i = length - 1; i >= 0; i--)
                    Bits((code >> i) & 1, 1);
            }

            /// <summary>RFC 1951 section 3.2.2.</summary>
            private static int[] Codes(byte[] lengths)
            {
                var codes = new int[lengths.Length];
                int code = 0;
                for (int length = 1; length <= 15; length++)
                {
                    code <<= 1;
                    for (int symbol = 0; symbol < lengths.Length; symbol++)
                    {
                        if (lengths[symbol] == length)
                            codes[symbol] = code++;
                    }
                }

                return codes;
            }
        }
    }
}
