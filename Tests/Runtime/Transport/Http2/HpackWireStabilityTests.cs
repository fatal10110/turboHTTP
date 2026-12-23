using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #682, #683: the encoder's bytes for a fixed corpus of header blocks, recorded before its tables and
    /// string path were rewritten. Any legal encoding would interoperate; a changed hash means the choice of
    /// representation, index or eviction changed.
    /// </summary>
    [TestFixture]
    public class HpackWireStabilityTests
    {
        private static readonly string[] s_customNames = { "x-a", "x-request-id", "x-b3-traceid", "te", "priority" };

        [TestCase(4096, "321DEEA4ACC9B95ED4D80DE42540EBDDEB0038DC67FB79A79C68BAB3A6A2CAE7")]
        [TestCase(200, "74AC8FF9642222AB8A3261A1EB5E5E00A0D1B8CED2A94700280EE08CBA865A36")]
        [TestCase(0, "8759419F11520FB6CBFD50BB7A5985E215E4A0A58887E798DC7700829B37DE3B")]
        public void Encode_FixedCorpus_ProducesTheRecordedBytes(int tableSize, string expectedSha256)
        {
            uint state = 0x7541;
            var wire = new List<byte>();
            var decoded = new List<(string Name, string Value)>();
            var decoder = new HpackDecoder(4096);

            using (var encoder = new HpackEncoder(4096, tableSize))
            {
                for (int block = 0; block < 400; block++)
                {
                    if (block % 50 == 49)
                        encoder.SetMaxDynamicTableSize(Next(ref state, 4097));

                    var headers = NextHeaders(ref state);
                    byte[] encoded = encoder.Encode(headers).ToArray();
                    wire.AddRange(encoded);

                    decoder.Decode(encoded, 0, encoded.Length, decoded);
                    CollectionAssert.AreEqual(headers, decoded, "block {0}", block);
                }
            }

            using (var sha = SHA256.Create())
            {
                string actual = BitConverter.ToString(sha.ComputeHash(wire.ToArray())).Replace("-", "");
                Assert.AreEqual(expectedSha256, actual, "{0} bytes", wire.Count);
            }
        }

        [Test]
        public void Encode_CharactersAboveLatin1_UsesTheSharedEncodersReplacement()
        {
            const string value = "caf\u00e9 \u0100\u20ac \ud83d\ude00 end";
            string replaced;
            try
            {
                replaced = EncodingHelper.Latin1.GetString(EncodingHelper.Latin1.GetBytes(value));
            }
            catch (ArgumentException)
            {
                // The IL2CPP fallback encoding refuses them, and so must the encoder.
                using (var strict = new HpackEncoder())
                    Assert.Throws<ArgumentException>(() => strict.Encode(new[] { ("x-a", value) }));
                return;
            }

            using (var encoder = new HpackEncoder())
            {
                byte[] block = encoder.Encode(new[] { ("x-a", value) }).ToArray();
                var headers = new List<(string Name, string Value)>();
                new HpackDecoder().Decode(block, 0, block.Length, headers);
                CollectionAssert.AreEqual(new[] { ("x-a", replaced) }, headers);
                Assert.AreEqual("x-a".Length + replaced.Length + 32, encoder.DynamicTableSize,
                    "entry size counts the octets sent, as the peer's decoder does (RFC 7541 Section 4.1)");
            }
        }

        private static List<(string Name, string Value)> NextHeaders(ref uint state)
        {
            var headers = new List<(string Name, string Value)>();
            int count = 1 + Next(ref state, 12);
            for (int i = 0; i < count; i++)
            {
                string name = Next(ref state, 4) == 0
                    ? s_customNames[Next(ref state, s_customNames.Length)]
                    : HpackStaticTable.Get(1 + Next(ref state, HpackStaticTable.Length)).Name;
                headers.Add((name, NextValue(ref state)));
            }
            return headers;
        }

        private static string NextValue(ref uint state)
        {
            switch (Next(ref state, 4))
            {
                case 0:
                    return HpackStaticTable.Get(1 + Next(ref state, HpackStaticTable.Length)).Value;
                case 1:
                    return "value-" + Next(ref state, 6).ToString();
                default:
                    // Printable ASCII or the whole Latin-1 range, so that both string forms occur.
                    int range = Next(ref state, 2) == 0 ? 95 : 224;
                    var text = new StringBuilder();
                    for (int length = Next(ref state, 60); length > 0; length--)
                        text.Append((char)(32 + Next(ref state, range)));
                    return text.ToString();
            }
        }

        // Numerical Recipes LCG: the corpus must not depend on a runtime's System.Random.
        private static int Next(ref uint state, int bound)
        {
            state = unchecked(state * 1664525u + 1013904223u);
            return (int)((state >> 8) % (uint)bound);
        }
    }
}
