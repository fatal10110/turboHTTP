using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #682: the flat Huffman decoder against a bit-by-bit reference built from the Appendix B codes
    /// (<see cref="HpackHuffmanAppendixBTests"/> checks those against the RFC): same octets, same refusals.
    /// </summary>
    [TestFixture]
    public class HpackHuffmanStateMachineTests
    {
        private static readonly Dictionary<(uint Code, int BitLength), int> s_symbols = BuildSymbols();

        private static readonly byte[] s_lastBytes = { 0x00, 0x01, 0x1D, 0x1E, 0x1F, 0x7F, 0xF8, 0xFD, 0xFE, 0xFF };

        [Test]
        public void Decode_EverySymbolInEveryBitPhase_MatchesReference()
        {
            // The decoder steps four bits at a time: a first symbol of each length modulo 4 ('0' 5, ' ' 6,
            // ':' 7, '&' 8 bits) puts the second at every phase, and the third starts inside the same step.
            foreach (char phase in "0 :&")
            {
                for (int symbol = 0; symbol < 256; symbol++)
                {
                    foreach (char next in "01est%u:&XZ!?'+|#~^\u0000{\u00e9")
                        AssertMatchesReference(Encode((byte)phase, (byte)symbol, (byte)next, (byte)phase));
                }
            }
        }

        [Test]
        public void Decode_EveryTruncationAndPadding_MatchesReference()
        {
            for (int symbol = 0; symbol < 256; symbol++)
            {
                foreach (char phase in "0 :&")
                {
                    byte[] whole = Encode((byte)phase, (byte)symbol);
                    for (int length = 0; length <= whole.Length; length++)
                    {
                        AssertMatchesReference(Slice(whole, length));

                        // One more byte with its padding bits right, too many or wrong.
                        foreach (byte last in s_lastBytes)
                        {
                            var extended = Slice(whole, length + 1);
                            extended[length] = last;
                            AssertMatchesReference(extended);
                        }
                    }
                }
            }
        }

        [Test]
        public void Decode_EosAtEveryBitPhase_IsRefused()
        {
            foreach (string prefix in new[] { "", "0", " ", ":", "&", "00", "0 ", "0:" })
            {
                byte[] encoded = Encode(Encoding.ASCII.GetBytes(prefix));
                var data = new byte[encoded.Length + 4];
                for (int i = 0; i < data.Length; i++)
                    data[i] = i < encoded.Length ? encoded[i] : (byte)0xFF;

                var error = Assert.Throws<HpackDecodingException>(() => Http2TestConveniences.HuffmanDecode(data));
                StringAssert.Contains("EOS", error.Message);
                AssertMatchesReference(data);
            }
        }

        private static void AssertMatchesReference(byte[] encoded)
        {
            string expected = Describe(() => ReferenceDecode(encoded));
            string actual = Describe(() => Http2TestConveniences.HuffmanDecode(encoded));
            if (expected != actual)
                Assert.Fail("{0}: expected {1}, got {2}", BitConverter.ToString(encoded), expected, actual);
        }

        private static string Describe(Func<byte[]> decode)
        {
            try
            {
                return BitConverter.ToString(decode());
            }
            catch (HpackDecodingException e)
            {
                return e.Message;
            }
        }

        // RFC 7541 Section 5.2, one bit at a time.
        private static byte[] ReferenceDecode(byte[] encoded)
        {
            var output = new List<byte>();
            uint code = 0;
            int bits = 0;
            for (int i = 0; i < encoded.Length * 8; i++)
            {
                code = (code << 1) | (uint)((encoded[i / 8] >> (7 - i % 8)) & 1);
                bits++;
                if (!s_symbols.TryGetValue((code, bits), out int symbol))
                    continue;
                if (symbol == 256)
                    throw new HpackDecodingException("EOS symbol found in Huffman-encoded data");
                output.Add((byte)symbol);
                code = 0;
                bits = 0;
            }

            if (code != (1u << bits) - 1)
                throw new HpackDecodingException("Invalid Huffman padding (must be all 1-bits)");
            if (bits > 7)
                throw new HpackDecodingException("Invalid Huffman padding (more than 7 bits)");
            return output.ToArray();
        }

        private static Dictionary<(uint Code, int BitLength), int> BuildSymbols()
        {
            var symbols = new Dictionary<(uint Code, int BitLength), int>();
            for (int symbol = 0; symbol <= 256; symbol++)
            {
                var (code, bitLength) = HpackHuffman.GetCode(symbol);
                symbols.Add((code, bitLength), symbol);
            }
            return symbols;
        }

        private static byte[] Encode(params byte[] data) => Http2TestConveniences.HuffmanEncode(data);

        // The first length bytes, zero-extended.
        private static byte[] Slice(byte[] data, int length)
        {
            var slice = new byte[length];
            Array.Copy(data, slice, Math.Min(length, data.Length));
            return slice;
        }
    }
}
