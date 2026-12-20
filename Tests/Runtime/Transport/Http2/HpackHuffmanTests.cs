using System;
using System.Linq;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    [TestFixture]
    public class HpackHuffmanTests
    {
        [Test]
        public void RoundTrip_CommonStrings()
        {
            AssertRoundTrip("www.example.com");
            AssertRoundTrip("no-cache");
            AssertRoundTrip("custom-key");
            AssertRoundTrip("custom-value");
            AssertRoundTrip("/index.html");
            AssertRoundTrip("text/html");
        }

        [Test]
        public void RoundTrip_EmptyString()
        {
            var data = Encoding.ASCII.GetBytes("");
            var encoded = Http2TestConveniences.HuffmanEncode(data);
            Assert.AreEqual(0, encoded.Length);
            var decoded = HpackHuffman.Decode(encoded, 0, encoded.Length);
            Assert.AreEqual(0, decoded.Length);
        }

        [Test]
        public void RoundTrip_PrintableAsciiValues()
        {
            var data = Enumerable.Range(32, 95).Select(i => (byte)i).ToArray();

            var encoded = Http2TestConveniences.HuffmanEncode(data);
            var decoded = HpackHuffman.Decode(encoded, 0, encoded.Length);
            Assert.AreEqual(data, decoded);
        }

        [Test]
        public void Encode_WwwExampleCom_MatchesRfcVector()
        {
            // RFC 7541 C.4.1: "www.example.com" → f1e3c2e5f23a6ba0ab90f4ff
            var data = Encoding.ASCII.GetBytes("www.example.com");
            var encoded = Http2TestConveniences.HuffmanEncode(data);
            var expected = HexToBytes("f1e3c2e5f23a6ba0ab90f4ff");
            Assert.AreEqual(expected, encoded);
        }

        [Test]
        public void Encode_NoCache_MatchesRfcVector()
        {
            // RFC 7541 C.4.2: "no-cache" → a8eb10649cbf
            var data = Encoding.ASCII.GetBytes("no-cache");
            var encoded = Http2TestConveniences.HuffmanEncode(data);
            var expected = HexToBytes("a8eb10649cbf");
            Assert.AreEqual(expected, encoded);
        }

        [Test]
        public void Encode_CustomKey_MatchesRfcVector()
        {
            // RFC 7541 C.4.3: "custom-key" → 25a849e95ba97d7f
            var data = Encoding.ASCII.GetBytes("custom-key");
            var encoded = Http2TestConveniences.HuffmanEncode(data);
            var expected = HexToBytes("25a849e95ba97d7f");
            Assert.AreEqual(expected, encoded);
        }

        [Test]
        public void Encode_CustomValue_MatchesRfcVector()
        {
            // RFC 7541 C.4.3: "custom-value" → 25a849e95bb8e8b4bf
            var data = Encoding.ASCII.GetBytes("custom-value");
            var encoded = Http2TestConveniences.HuffmanEncode(data);
            var expected = HexToBytes("25a849e95bb8e8b4bf");
            Assert.AreEqual(expected, encoded);
        }

        [Test]
        public void Encode_PaddingIsAll1Bits()
        {
            // Encode a string whose total bits isn't a multiple of 8.
            // The last byte should be padded with 1-bits.
            var data = Encoding.ASCII.GetBytes("a"); // 'a' = 5 bits (code 0x3)
            var encoded = Http2TestConveniences.HuffmanEncode(data);
            // 5 bits + 3 padding bits → 1 byte
            // Binary: 00011_111 = 0x1F
            Assert.AreEqual(1, encoded.Length);
            Assert.AreEqual(0x1F, encoded[0]);
        }

        [Test]
        public void GetEncodedLength_MatchesActualOutput()
        {
            var data = Encoding.ASCII.GetBytes("www.example.com");
            int predicted = HpackHuffman.GetEncodedLength(data, 0, data.Length);
            var encoded = Http2TestConveniences.HuffmanEncode(data, 0, data.Length);
            Assert.AreEqual(predicted, encoded.Length);
        }

        [Test]
        public void Decode_TruncatedInput_Throws()
        {
            // Symbol 0x00 has the 13-bit code 11111111|11000 (RFC 7541 Appendix B), so it encodes as
            // 0xFF 0xC7 (code + 3 padding bits). Cut after the first byte, the string ends in eight 1 bits
            // of an unfinished code: padding strictly longer than 7 bits, a decoding error (Section 5.2).
            var encoded = Http2TestConveniences.HuffmanEncode(new byte[] { 0x00 });
            Assert.AreEqual(new byte[] { 0xFF, 0xC7 }, encoded);
            Assert.AreEqual(new byte[] { 0x00 }, HpackHuffman.Decode(encoded, 0, encoded.Length));

            Assert.Throws<HpackDecodingException>(() => HpackHuffman.Decode(encoded, 0, 1));
        }

        private static void AssertRoundTrip(string s)
        {
            var data = Encoding.ASCII.GetBytes(s);
            var encoded = Http2TestConveniences.HuffmanEncode(data);
            var decoded = HpackHuffman.Decode(encoded, 0, encoded.Length);
            Assert.AreEqual(data, decoded, $"Round-trip failed for '{s}'");
        }

        private static byte[] HexToBytes(string hex)
        {
            return Enumerable.Range(0, hex.Length / 2)
                .Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16))
                .ToArray();
        }
    }
}
