#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #682, #683: exact managed allocations of HPACK header blocks on .NET. A decoded block allocates the
    /// strings of its literals, an encoded block nothing, and the first block of a process builds no table.
    /// </summary>
    [TestFixture]
    public sealed class HpackAllocationTests
    {
        private static readonly (string Name, string Value)[] s_headers =
        {
            (":status", "200"),
            ("content-type", "application/json; charset=utf-8"),
            ("date", "Mon, 21 Oct 2013 20:13:21 GMT"),
            ("x-request-id", "7f3c1a52-9be4-4d0c-8a7e-2f61c0d9b8e3"),
            ("cache-control", "private, max-age=0, no-store"),
        };

        [TestCase((byte)0x00, TestName = "DecodeBlock_HuffmanLiteralsWithoutIndexing_AllocatesOnlyTheStrings")]
        [TestCase((byte)0x10, TestName = "DecodeBlock_HuffmanLiteralsNeverIndexed_AllocatesOnlyTheStrings")]
        [TestCase((byte)0x40, TestName = "DecodeBlock_HuffmanLiteralsWithIndexing_AllocatesOnlyTheStrings")]
        public void DecodeBlock_AllocatesOnlyTheStrings(byte representation)
        {
            byte[] block = HuffmanLiteralBlock(representation, s_headers);
            var decoder = new HpackDecoder();
            var decoded = new List<(string Name, string Value)>();

            long allocated = ThreadAllocations.PerRun(() => decoder.Decode(block, 0, block.Length, decoded));

            CollectionAssert.AreEqual(s_headers, decoded);
            AssertBytes("decode of " + s_headers.Length + " literals, representation 0x" + representation.ToString("X2"),
                StringBytes(s_headers), allocated);
        }

        [Test]
        public void DecodeBlock_LongHuffmanValue_AllocatesOnlyTheStrings()
        {
            var headers = new[] { ("x-long", new string('a', 5000)) };
            byte[] block = HuffmanLiteralBlock(0x00, headers);
            var decoder = new HpackDecoder();
            var decoded = new List<(string Name, string Value)>();

            long allocated = ThreadAllocations.PerRun(() => decoder.Decode(block, 0, block.Length, decoded));

            CollectionAssert.AreEqual(headers, decoded);
            AssertBytes("decode of a 5000-character value", StringBytes(headers), allocated);
        }

        [Test]
        public void EncodeBlock_NewDynamicEntriesEachTime_AllocatesNothing()
        {
            // A table that holds two of these entries evicts on every Add, so each block indexes new entries.
            using var encoder = new HpackEncoder(200, 200);
            var headers = new List<(string Name, string Value)>(s_headers) { ("cookie", "session=abc") };

            int length = 0;
            long allocated = ThreadAllocations.PerRun(() => length = encoder.Encode(headers).Length);

            Assert.Greater(length, 60, "every block carries its literals");
            AssertBytes("encode of " + headers.Count + " headers", 0, allocated);
        }

        [Test]
        public void FirstBlock_BuildsNoTable()
        {
            byte[] raw = { 0x00, 0x01, (byte)'x', 0x01, (byte)'y' };
            byte[] block = HuffmanLiteralBlock(0x40, s_headers);
            var decoded = new List<(string, string)>(16);

            // Everything but the tables is used once: the raw literal reaches the decoder's string path, the
            // empty list the encoder's output buffer. The encoder gets its own copy, so its tables are new too.
            var decoding = new FreshCodecs();
            decoding.NewDecoder()(raw, 0, raw.Length, decoded);
            long decodeTables = FirstRun(decoding, block, decoded) - FirstRun(decoding, block, decoded);

            var encoding = new FreshCodecs();
            encoding.NewDecoder()(raw, 0, raw.Length, new List<(string, string)>());
            encoding.NewEncoder()(Array.Empty<(string, string)>());
            long encodeTables = FirstRun(encoding, s_headers) - FirstRun(encoding, s_headers);

            CollectionAssert.AreEqual(s_headers, decoded);
            string reading = "tables built by the first block: decoder " + decodeTables + " bytes, encoder " +
                encodeTables + " bytes (target 0)";
            TestContext.WriteLine("[HPACK][Allocation] " + reading);
            Assert.IsTrue(decodeTables == 0 && encodeTables == 0, reading);
        }

        // The first block of a new connection's decoder.
        private static long FirstRun(FreshCodecs codecs, byte[] block, List<(string, string)> output)
        {
            var decode = codecs.NewDecoder();
            long start = GC.GetAllocatedBytesForCurrentThread();
            decode(block, 0, block.Length, output);
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }

        // The first block of a new connection's encoder.
        private static long FirstRun(FreshCodecs codecs, (string, string)[] headers)
        {
            var encode = codecs.NewEncoder();
            long start = GC.GetAllocatedBytesForCurrentThread();
            encode(headers);
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }

        private static void AssertBytes(string what, long expected, long actual)
        {
            TestContext.WriteLine("[HPACK][Allocation] " + what + ": " + actual + " bytes (target " + expected + ")");
            Assert.AreEqual(expected, actual, what);
        }

        // Static names come from the table; every other literal is a new string.
        private static long StringBytes((string Name, string Value)[] headers)
        {
            return ThreadAllocations.PerRun(() =>
            {
                foreach (var (name, value) in headers)
                {
                    if (HpackStaticTable.FindMatch(name, "").Match == HpackMatchType.None)
                        GC.KeepAlive(new string('n', name.Length));
                    GC.KeepAlive(new string('v', value.Length));
                }
            });
        }

        private static byte[] HuffmanLiteralBlock(byte representation, (string Name, string Value)[] headers)
        {
            int prefixBits = representation == 0x40 ? 6 : 4;
            var block = new List<byte>();
            foreach (var (name, value) in headers)
            {
                int nameIndex = HpackStaticTable.FindMatch(name, "").Index;
                Http2TestConveniences.EncodeInteger(nameIndex, prefixBits, representation, block);
                if (nameIndex == 0)
                    AppendHuffman(block, name);
                AppendHuffman(block, value);
            }
            return block.ToArray();
        }

        private static void AppendHuffman(List<byte> block, string text)
        {
            byte[] encoded = Http2TestConveniences.HuffmanEncode(Encoding.ASCII.GetBytes(text));
            Http2TestConveniences.EncodeInteger(encoded.Length, 7, 0x80, block);
            block.AddRange(encoded);
        }

        /// <summary>
        /// The codecs of a second copy of the Transport assembly, whose types no test has initialised yet: the
        /// type initialisers of the copy under test ran long before this fixture.
        /// </summary>
        private sealed class FreshCodecs : AssemblyLoadContext
        {
            private readonly string _directory = Path.GetDirectoryName(typeof(HpackDecoder).Assembly.Location);
            private readonly Assembly _transport;

            internal FreshCodecs()
                : base("HpackAllocationTests")
            {
                _transport = LoadFromAssemblyPath(typeof(HpackDecoder).Assembly.Location);
                Assert.AreNotSame(typeof(HpackDecoder).Assembly, _transport);
            }

            internal Action<byte[], int, int, List<(string, string)>> NewDecoder()
            {
                return (Action<byte[], int, int, List<(string, string)>>)Delegate.CreateDelegate(
                    typeof(Action<byte[], int, int, List<(string, string)>>),
                    New(typeof(HpackDecoder), 4096, 256 * 1024),
                    nameof(HpackDecoder.Decode));
            }

            internal Func<IReadOnlyList<(string, string)>, ReadOnlyMemory<byte>> NewEncoder()
            {
                return (Func<IReadOnlyList<(string, string)>, ReadOnlyMemory<byte>>)Delegate.CreateDelegate(
                    typeof(Func<IReadOnlyList<(string, string)>, ReadOnlyMemory<byte>>),
                    New(typeof(HpackEncoder), 4096, 4096),
                    nameof(HpackEncoder.Encode));
            }

            protected override Assembly Load(AssemblyName name)
            {
                string path = Path.Combine(_directory, name.Name + ".dll");
                return name.Name.StartsWith("TurboHTTP.", StringComparison.Ordinal) && File.Exists(path)
                    ? LoadFromAssemblyPath(path)
                    : null;
            }

            private object New(Type type, params object[] arguments)
            {
                return Activator.CreateInstance(_transport.GetType(type.FullName, throwOnError: true), arguments);
            }
        }
    }
}
#endif
