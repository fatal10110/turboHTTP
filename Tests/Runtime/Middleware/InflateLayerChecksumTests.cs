using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #792: the sliced CRC-32 (RFC 1952 section 8) and the blocked Adler-32 (RFC 1950 section 8.2) of
    /// <see cref="InflateLayerStream"/> equal a reference that takes one byte (and one bit) at a time, whatever the
    /// length, the alignment and the split of the data.
    /// </summary>
    [TestFixture]
    public sealed class InflateLayerChecksumTests
    {
        // Two Adler-32 blocks of 5552 bytes and a rest, all 0xFF: the largest sums a block can reach.
        private const int LargestSumsLength = (2 * 5552) + 37;

        [TestCase("", 0x00000000u)]
        [TestCase("a", 0xE8B7BE43u)]
        [TestCase("abc", 0x352441C2u)]
        [TestCase("123456789", 0xCBF43926u)]
        [TestCase("The quick brown fox jumps over the lazy dog", 0x414FA339u)]
        public void Crc32_KnownVectors(string text, uint expected)
        {
            var data = Encoding.ASCII.GetBytes(text);

            Assert.AreEqual(expected, ReferenceCrc32(data), "reference");
            Assert.AreEqual(expected, ~InflateLayerStream.UpdateCrc32(uint.MaxValue, data));
        }

        [Test]
        public void Crc32_EveryShortLengthAndOffset_EqualsTheReference()
        {
            var data = RandomBytes(new Random(792), 96);
            for (var offset = 0; offset < 9; offset++)
            {
                for (var length = 0; length <= data.Length - offset; length++)
                {
                    var slice = data.AsSpan(offset, length);
                    Assert.AreEqual(
                        ReferenceCrc32(slice),
                        ~InflateLayerStream.UpdateCrc32(uint.MaxValue, slice),
                        $"offset {offset}, length {length}");
                }
            }
        }

        [Test]
        public void Crc32_RandomInputsAndSplits_EqualTheReference()
        {
            var random = new Random(1952);
            for (var round = 0; round < 200; round++)
            {
                var data = RandomBytes(random, random.Next(0, 5000));
                var maxChunk = random.Next(1, 600);
                var crc = uint.MaxValue;
                for (var offset = 0; offset < data.Length;)
                {
                    // Empty chunks included: they must not change the running value.
                    var count = Math.Min(random.Next(0, maxChunk + 1), data.Length - offset);
                    crc = InflateLayerStream.UpdateCrc32(crc, data.AsSpan(offset, count));
                    offset += count;
                }

                Assert.AreEqual(ReferenceCrc32(data), ~crc, $"round {round}, {data.Length} bytes, chunks <= {maxChunk}");
            }
        }

        /// <summary>The layer checks its own running value against the trailer the reference wrote.</summary>
        [TestCase(true)]
        [TestCase(false)]
        public void Decode_RandomReadSizes_AcceptsTheReferenceTrailer(bool gzip)
        {
            var random = new Random(1950);
            for (var round = 0; round < 40; round++)
            {
                var payload = RandomBytes(random, random.Next(1, 40000));
                AssertDecodes(gzip, payload, random, random.Next(1, 9000));
            }

            var largest = new byte[LargestSumsLength];
            Array.Fill(largest, (byte)0xFF);
            AssertDecodes(gzip, largest, random, largest.Length);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Decode_OneWrongTrailerBit_Fails(bool gzip)
        {
            var payload = RandomBytes(new Random(7), 3001);
            var wire = CreateWire(gzip, payload);
            wire[wire.Length - (gzip ? 8 : 4)] ^= 1;
            using var layer = new InflateLayerStream(new MemoryStream(wire), leaveOpen: false, gzip: gzip);

            Assert.Throws<InvalidDataException>(() => layer.CopyTo(Stream.Null));
        }

        /// <summary>
        /// Prints the CRC-32 throughput next to the loop it replaced (one 256-entry table, one byte per step). The
        /// factor is a measurement of the machine that runs it, so only the equal result is asserted. The harness builds
        /// the package without optimization; for a comparable factor run it with <c>Optimize=true</c> and
        /// <c>DOTNET_TieredCompilation=0</c> in the environment.
        /// </summary>
        [Test]
        public void Crc32_Throughput_IsReportedAgainstTheBytewiseTable()
        {
            const int chunkBytes = 4096;
            var data = RandomBytes(new Random(32), 2 * 1024 * 1024);
            var table = BytewiseTable();
            double bytewiseSeconds = double.MaxValue;
            double slicedSeconds = double.MaxValue;
            uint bytewise = 0;
            uint sliced = 0;
            for (var run = 0; run < 8; run++)
            {
                var start = Stopwatch.GetTimestamp();
                bytewise = uint.MaxValue;
                for (var offset = 0; offset < data.Length; offset += chunkBytes)
                    bytewise = UpdateBytewise(table, bytewise, data.AsSpan(offset, chunkBytes));
                var middle = Stopwatch.GetTimestamp();
                sliced = uint.MaxValue;
                for (var offset = 0; offset < data.Length; offset += chunkBytes)
                    sliced = InflateLayerStream.UpdateCrc32(sliced, data.AsSpan(offset, chunkBytes));
                var end = Stopwatch.GetTimestamp();

                bytewiseSeconds = Math.Min(bytewiseSeconds, (middle - start) / (double)Stopwatch.Frequency);
                slicedSeconds = Math.Min(slicedSeconds, (end - middle) / (double)Stopwatch.Frequency);
            }

            var megabytes = data.Length / (1024.0 * 1024.0);
            TestContext.WriteLine(
                $"CRC-32 over {chunkBytes}-byte chunks: bytewise table {megabytes / bytewiseSeconds:F0} MB/s, " +
                $"sliced {megabytes / slicedSeconds:F0} MB/s, factor {bytewiseSeconds / slicedSeconds:F2}");
            Assert.AreEqual(bytewise, sliced);
        }

        private static void AssertDecodes(bool gzip, byte[] payload, Random random, int maxRead)
        {
            var name = $"{payload.Length} bytes, reads <= {maxRead}";
            using var layer = new InflateLayerStream(
                new MemoryStream(CreateWire(gzip, payload)), leaveOpen: false, gzip: gzip);
            var decoded = new byte[payload.Length + 1];
            var filled = 0;
            while (true)
            {
                var read = layer.Read(decoded, filled, Math.Min(random.Next(1, maxRead + 1), decoded.Length - filled));
                if (read == 0)
                    break;

                filled += read;
                Assert.LessOrEqual(filled, payload.Length, name);
            }

            Assert.AreEqual(payload.Length, filled, name);
            Assert.IsTrue(decoded.AsSpan(0, filled).SequenceEqual(payload), name + ": decoded bytes differ.");
        }

        private static byte[] RandomBytes(Random random, int length)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            return bytes;
        }

        private static byte[] CreateWire(bool gzip, byte[] payload)
        {
            using var stream = new MemoryStream();
            if (gzip)
                stream.Write(new byte[] { 0x1F, 0x8B, 0x08, 0, 0, 0, 0, 0, 0, 0xFF }, 0, 10);
            else
                stream.Write(new byte[] { 0x78, 0x01 }, 0, 2);

            using (var deflate = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true))
                deflate.Write(payload, 0, payload.Length);

            if (gzip)
            {
                WriteLittleEndian(stream, ReferenceCrc32(payload));
                WriteLittleEndian(stream, (uint)payload.Length);
            }
            else
            {
                var adler = ReferenceAdler32(payload);
                for (var shift = 24; shift >= 0; shift -= 8)
                    stream.WriteByte((byte)(adler >> shift));
            }

            return stream.ToArray();
        }

        private static void WriteLittleEndian(Stream stream, uint value)
        {
            for (var shift = 0; shift < 32; shift += 8)
                stream.WriteByte((byte)(value >> shift));
        }

        private static uint ReferenceCrc32(ReadOnlySpan<byte> data)
        {
            var crc = uint.MaxValue;
            foreach (var value in data)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++)
                    crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }

            return ~crc;
        }

        private static uint ReferenceAdler32(ReadOnlySpan<byte> data)
        {
            uint a = 1;
            uint b = 0;
            foreach (var value in data)
            {
                a = (a + value) % 65521;
                b = (b + a) % 65521;
            }

            return (b << 16) | a;
        }

        private static uint[] BytewiseTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                var value = i;
                for (var bit = 0; bit < 8; bit++)
                    value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
                table[i] = value;
            }

            return table;
        }

        private static uint UpdateBytewise(uint[] table, uint crc, ReadOnlySpan<byte> data)
        {
            for (var i = 0; i < data.Length; i++)
                crc = table[(int)((crc ^ data[i]) & 0xFF)] ^ (crc >> 8);

            return crc;
        }
    }
}
