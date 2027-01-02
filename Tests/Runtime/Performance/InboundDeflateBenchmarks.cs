using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// Decode time of one inbound permessage-deflate message (#2027): <see cref="MessageInflater"/> against the
    /// runtime's <see cref="DeflateStream"/>, which decoded these messages before #2021, on the same DEFLATE data.
    /// Report only: the tests fail on wrong output, never on a time.
    /// </summary>
    /// <remarks>
    /// Each message is what the runtime's own <see cref="DeflateStream"/> writes, one final block sequence and the
    /// 0x00 octet of RFC 7692 section 7.2.3.4, because not every runtime can end its data at a sync flush. So the
    /// compressed bytes may differ between runtimes; the ratio compares both decoders on the same ones. Both write
    /// into the product's pooled output, as <c>PerMessageDeflateExtension</c> does.
    /// <para>
    /// Every message of a round is a different one. A processor learns the branches of one message that is decoded over
    /// and over, which no connection sends, and the native decoder gains more from that: with one 10 KB message repeated,
    /// the ratio was up to 1.5 times as high as with different ones.
    /// </para>
    /// <para>
    /// On .NET, compare only rows with <c>jit=full</c> (<c>DOTNET_TieredCompilation=0</c>): a tiered JIT replaces its
    /// first, slow code at a time no warm-up can rely on, which has shown the inflater several times too slow.
    /// Unity's Mono and IL2CPP have no tiers.
    /// </para>
    /// <para>
    /// The Editor compiles the package with optimizations, so its rows can be used as they are. A Test Runner player
    /// does not (<c>package=debug</c>, or <c>unknown</c> where the attribute was stripped; #438). That slows
    /// <see cref="MessageInflater"/> but not the native code behind <see cref="DeflateStream"/>, so a player's ratio is
    /// worse than a release's: an acceptable one settles the question, a bad one must be repeated in an optimized
    /// player before anyone acts on it.
    /// </para>
    /// </remarks>
    [TestFixture]
    [Category("Benchmark")]
    public sealed class InboundDeflateBenchmarks
    {
        private const int Rounds = 20;
        private const int MinInitialCapacity = 256;
        private const int MaxMessageBytes = 1024 * 1024;

        private static readonly long WarmUpTicks = Stopwatch.Frequency / 10;

        [TestCase(1, 500)]
        [TestCase(10, 100)]
        [TestCase(100, 10)]
        public void Json_DecodeTimePerMessage(int kilobytes, int messagesPerRound)
        {
            Measure("json", kilobytes, messagesPerRound, message => JsonLike(kilobytes * 1024, message));
        }

        /// <summary>Many rare byte values, whose Huffman codes are long: the slowest data on Mono 6.8 (PR #2026).</summary>
        [TestCase(1, 500)]
        [TestCase(10, 100)]
        [TestCase(100, 10)]
        public void LongCodes_DecodeTimePerMessage(int kilobytes, int messagesPerRound)
        {
            Measure("long-codes", kilobytes, messagesPerRound, message => Skewed(kilobytes * 1024, seed: message));
        }

        private static void Measure(string data, int kilobytes, int messagesPerRound, Func<int, byte[]> plainOf)
        {
            var plain = new byte[messagesPerRound][];
            var messages = new byte[messagesPerRound][];
            var wireBytes = 0L;
            for (var i = 0; i < messagesPerRound; i++)
            {
                plain[i] = plainOf(i);
                messages[i] = DeflatedByRuntime(plain[i]);
                wireBytes += messages[i].Length;
            }

            var product = new ProductDecoder();
            using var reference = new DeflateStreamDecoder();

            AssertDecodes(product, messages, plain);
            AssertDecodes(reference, messages, plain);
            WarmUp(product, messages);
            WarmUp(reference, messages);

            var productTicks = new long[Rounds];
            var referenceTicks = new long[Rounds];
            for (var round = 0; round < Rounds; round++)
            {
                // Alternating order, so drift on the host weighs on both alike.
                if (round % 2 == 0)
                {
                    productTicks[round] = TimeRound(product, messages, kilobytes * 1024);
                    referenceTicks[round] = TimeRound(reference, messages, kilobytes * 1024);
                }
                else
                {
                    referenceTicks[round] = TimeRound(reference, messages, kilobytes * 1024);
                    productTicks[round] = TimeRound(product, messages, kilobytes * 1024);
                }
            }

            Array.Sort(productTicks);
            Array.Sort(referenceTicks);
            TestContext.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "[Bench][#2027] ws-inflate data={0} size={1}KB {2} wire_bytes={3} messages={4} inflater_us={5:F2} "
                + "deflatestream_us={6:F2} ratio={7:F2} inflater_median_us={8:F2} deflatestream_median_us={9:F2}",
                data,
                kilobytes,
                BenchRuntime.Describe(typeof(MessageInflater)),
                wireBytes / messagesPerRound,
                Rounds * messagesPerRound,
                MicrosecondsPerMessage(productTicks[0], messagesPerRound),
                MicrosecondsPerMessage(referenceTicks[0], messagesPerRound),
                (double)productTicks[0] / referenceTicks[0],
                MicrosecondsPerMessage(productTicks[Rounds / 2], messagesPerRound),
                MicrosecondsPerMessage(referenceTicks[Rounds / 2], messagesPerRound)));
        }

        private static long TimeRound(Decoder decoder, byte[][] messages, int expectedLength)
        {
            var decoded = 0L;
            var start = Stopwatch.GetTimestamp();
            foreach (var message in messages)
                decoded += decoder.Decode(message);
            var elapsed = Stopwatch.GetTimestamp() - start;

            Assert.AreEqual((long)messages.Length * expectedLength, decoded, "decoded bytes");
            return Math.Max(1, elapsed);
        }

        private static void WarmUp(Decoder decoder, byte[][] messages)
        {
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; Stopwatch.GetTimestamp() - start < WarmUpTicks; i++)
                decoder.Decode(messages[i % messages.Length]);
        }

        private static void AssertDecodes(Decoder decoder, byte[][] messages, byte[][] plain)
        {
            for (var i = 0; i < messages.Length; i++)
            {
                using var owner = decoder.DecodeToOwner(messages[i]);
                Assert.IsTrue(plain[i].AsSpan().SequenceEqual(owner.Memory.Span), decoder.GetType().Name + " output");
            }
        }

        private static double MicrosecondsPerMessage(long ticks, int messages) =>
            ticks * 1_000_000.0 / Stopwatch.Frequency / messages;

        private static byte[] DeflatedByRuntime(byte[] plain)
        {
            using var output = new MemoryStream();
            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(plain, 0, plain.Length);
            output.WriteByte(0x00);
            return output.ToArray();
        }

        private static byte[] JsonLike(int length, int message)
        {
            var text = new StringBuilder(length + 64);
            for (var i = message * 1000; text.Length < length; i++)
                text.Append("{\"id\":").Append(i).Append(",\"price\":").Append((i * 7919) % 10007).Append("},");
            return Encoding.ASCII.GetBytes(text.ToString(0, length));
        }

        private static byte[] Skewed(int length, int seed)
        {
            var bytes = new byte[length];
            var random = new Random(seed);
            for (var i = 0; i < length; i++)
                bytes[i] = (byte)(256 * Math.Pow(random.NextDouble(), 12));
            return bytes;
        }

        private abstract class Decoder
        {
            protected readonly PooledMessageStream Output = new PooledMessageStream();

            /// <summary>Decodes the message and returns its length.</summary>
            internal int Decode(byte[] message)
            {
                using var owner = DecodeToOwner(message);
                return owner.Memory.Length;
            }

            /// <summary>Decodes the message into a pooled array the caller disposes.</summary>
            internal System.Buffers.IMemoryOwner<byte> DecodeToOwner(byte[] message)
            {
                try
                {
                    Output.Begin(Math.Max(message.Length, MinInitialCapacity), MaxMessageBytes);
                    Fill(message);
                    return Output.DetachAsOwner();
                }
                finally
                {
                    Output.Release();
                }
            }

            protected abstract void Fill(byte[] message);
        }

        /// <summary>The decoder of a connection that negotiated server_no_context_takeover, kept between messages.</summary>
        private sealed class ProductDecoder : Decoder
        {
            private readonly MessageInflater _inflater = new MessageInflater(keepWindow: false);

            protected override void Fill(byte[] message) => _inflater.Inflate(message, Output);
        }

        /// <summary>The decoding loop the product had before #2021: a new DeflateStream per message.</summary>
        private sealed class DeflateStreamDecoder : Decoder, IDisposable
        {
            private readonly MemoryStream _input = new MemoryStream();
            private readonly byte[] _nextByte = new byte[1];

            protected override void Fill(byte[] message)
            {
                // Without the octet behind the final block, which is not part of the DEFLATE data.
                _input.SetLength(0);
                _input.Write(message, 0, message.Length - 1);
                _input.Position = 0;
                using var inflate = new DeflateStream(_input, CompressionMode.Decompress, leaveOpen: true);
                while (true)
                {
                    var free = Output.FreeSpace;
                    if (free.Count > 0)
                    {
                        var read = inflate.Read(free.Array, free.Offset, free.Count);
                        if (read <= 0)
                            return;
                        Output.Advance(read);
                        continue;
                    }

                    // Full: one more byte tells a message that ends here from one that needs a larger array.
                    if (inflate.Read(_nextByte, 0, 1) <= 0)
                        return;
                    Output.Write(_nextByte, 0, 1);
                }
            }

            public void Dispose() => _input.Dispose();
        }
    }
}
