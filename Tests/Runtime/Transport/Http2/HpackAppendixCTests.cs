using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// The block sequences of RFC 7541 Appendix C.3 to C.6, each on one decoder. C.5 and C.6 use a 256-octet
    /// table: later blocks index entries that are right only if every eviction and size matches Section 4.
    /// </summary>
    [TestFixture]
    public class HpackAppendixCTests
    {
        private static readonly (string Name, string Value)[][] s_requests =
        {
            new[]
            {
                (":method", "GET"), (":scheme", "http"), (":path", "/"), (":authority", "www.example.com"),
            },
            new[]
            {
                (":method", "GET"), (":scheme", "http"), (":path", "/"), (":authority", "www.example.com"),
                ("cache-control", "no-cache"),
            },
            new[]
            {
                (":method", "GET"), (":scheme", "https"), (":path", "/index.html"),
                (":authority", "www.example.com"), ("custom-key", "custom-value"),
            },
        };

        private static readonly (string Name, string Value)[][] s_responses =
        {
            new[]
            {
                (":status", "302"), ("cache-control", "private"), ("date", "Mon, 21 Oct 2013 20:13:21 GMT"),
                ("location", "https://www.example.com"),
            },
            new[]
            {
                (":status", "307"), ("cache-control", "private"), ("date", "Mon, 21 Oct 2013 20:13:21 GMT"),
                ("location", "https://www.example.com"),
            },
            new[]
            {
                (":status", "200"), ("cache-control", "private"), ("date", "Mon, 21 Oct 2013 20:13:22 GMT"),
                ("location", "https://www.example.com"), ("content-encoding", "gzip"),
                ("set-cookie", "foo=ASDJKHQKBZXOQWEOPIUAXQWEOIU; max-age=3600; version=1"),
            },
        };

        private static readonly string[] s_c3 =
        {
            "828684410f7777772e6578616d706c652e636f6d",
            "828684be58086e6f2d6361636865",
            "828785bf400a637573746f6d2d6b65790c637573746f6d2d76616c7565",
        };

        private static readonly string[] s_c4 =
        {
            "828684418cf1e3c2e5f23a6ba0ab90f4ff",
            "828684be5886a8eb10649cbf",
            "828785bf408825a849e95ba97d7f8925a849e95bb8e8b4bf",
        };

        private static readonly string[] s_c5 =
        {
            "4803333032580770726976617465611d4d6f6e2c203231204f637420323031332032303a31333a323120474d546e1768" +
            "747470733a2f2f7777772e6578616d706c652e636f6d",
            "4803333037c1c0bf",
            "88c1611d4d6f6e2c203231204f637420323031332032303a31333a323220474d54c05a04677a69707738666f6f3d4153" +
            "444a4b48514b425a584f5157454f50495541585157454f49553b206d61782d6167653d333630303b2076657273696f6e" +
            "3d31",
        };

        private static readonly string[] s_c6 =
        {
            "488264025885aec3771a4b6196d07abe941054d444a8200595040b8166e082a62d1bff6e919d29ad171863c78f0b97c8" +
            "e9ae82ae43d3",
            "4883640effc1c0bf",
            "88c16196d07abe941054d444a8200595040b8166e084a62d1bffc05a839bd9ab77ad94e7821dd7f2e6c7b335dfdfcd5b" +
            "3960d5af27087f3672c1ab270fb5291f9587316065c003ed4ee5b1063d5007",
        };

        [Test]
        public void C3_RequestsWithoutHuffman_Decode() => AssertDecodes(s_c3, s_requests, 4096);

        [Test]
        public void C4_RequestsWithHuffman_Decode() => AssertDecodes(s_c4, s_requests, 4096);

        [Test]
        public void C5_ResponsesWithoutHuffman_DecodeThroughEvictions() => AssertDecodes(s_c5, s_responses, 256);

        [Test]
        public void C6_ResponsesWithHuffman_DecodeThroughEvictions() => AssertDecodes(s_c6, s_responses, 256);

        [Test]
        public void C4_Requests_EncodeToTheSameBytes() => AssertEncodes(s_requests, s_c4, 3, 4096);

        // The later responses differ from Appendix C by choice, both legal: "307" is as long in Huffman form, so
        // this encoder sends it raw, and set-cookie is never indexed (Section 7.1.3).
        [Test]
        public void C6_FirstResponse_EncodesToTheSameBytes() => AssertEncodes(s_responses, s_c6, 1, 256);

        private static void AssertDecodes(string[] blocks, (string Name, string Value)[][] expected, int tableSize)
        {
            var decoder = new HpackDecoder(tableSize);
            var headers = new List<(string Name, string Value)>();
            for (int i = 0; i < blocks.Length; i++)
            {
                byte[] block = SeededMutator.Hex(blocks[i]);
                decoder.Decode(block, 0, block.Length, headers);
                CollectionAssert.AreEqual(expected[i], headers, "block {0}", i + 1);
            }
        }

        private static void AssertEncodes((string Name, string Value)[][] headers, string[] blocks, int count,
            int tableSize)
        {
            using (var encoder = new HpackEncoder(tableSize, tableSize))
            {
                for (int i = 0; i < count; i++)
                {
                    string encoded = BitConverter.ToString(encoder.Encode(headers[i]).ToArray())
                        .Replace("-", "").ToLowerInvariant();
                    Assert.AreEqual(blocks[i], encoded, "block {0}", i + 1);
                }
            }
        }
    }
}
