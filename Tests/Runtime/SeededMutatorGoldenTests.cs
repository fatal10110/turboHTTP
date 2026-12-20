using System;
using System.Text;
using NUnit.Framework;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// Pins the output of the shared fuzz mutator (SeededMutator.cs, compiled into these tests and into
    /// the Tools~/fuzz harness, #886) for fixed seeds, so a drift in the generator, the edit set or the
    /// token list is a visible change of every seeded regression input, not a silent one. The golden
    /// values were produced by the harness build of the same file.
    /// </summary>
    [TestFixture]
    public class SeededMutatorGoldenTests
    {
        [Test]
        public void Generator_FixedSeed_GivesGoldenSequence()
        {
            var mutator = new SeededMutator(112);
            Assert.AreEqual(0xDF026EC6E1ED483CUL, mutator.NextULong());
            Assert.AreEqual(0xD4D614F9DB87EB1FUL, mutator.NextULong());
            Assert.AreEqual(0xFAFD4CCF1F139DEBUL, mutator.NextULong());
            Assert.AreEqual(0x0414C1D682651CB0UL, mutator.NextULong());
        }

        [Test]
        public void Generator_SeedZero_UsesTheFixedNonZeroState()
        {
            Assert.AreEqual(0x0D83B3E29A21487AUL, new SeededMutator(0).NextULong());
        }

        [Test]
        public void Mutate_FixedSeedAndCorpus_GivesGoldenInputs()
        {
            var corpus = new[]
            {
                Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"),
                Encoding.ASCII.GetBytes("{\"a\":[1,2]}"),
            };
            var expected = new[]
            {
                "7B226171006F00007F312C32007D",
                "485454D02F312E312032313030204F4B0D0A436F6E74656E742D4C656E6774683A20320D2A0D0A0100000D0A",
                "7B2261223A5B313B325D7D",
                "485454502F0FDEB0E82C15312E0D0A436F6E7465202E3120323030204F4B0D0A436F6E74656E742D4C656E6774683A20320D0A0D0A6F6B",
                "4854654AEE31AA1B54502F312E3120323030204F225C224B0D0A436F6E74656E742D4C656E67746F6B683A20320D0A0D0A6F6B",
                "485454502F317B2E3120320030204F4B0D0A436FC074656E742D4C6D6EFF2D30FFFF3A20320D0A0D0A6F6B",
            };

            var mutator = new SeededMutator(886);
            for (int i = 0; i < expected.Length; i++)
            {
                var output = mutator.Mutate(corpus[mutator.Next(corpus.Length)], corpus, 64);
                Assert.AreEqual(expected[i], BitConverter.ToString(output).Replace("-", string.Empty), "mutation " + i);
            }
        }

        [Test]
        public void Mutate_EmptyInput_TakesTheInsertEdit()
        {
            var output = new SeededMutator(5).Mutate(Array.Empty<byte>(), Array.Empty<byte[]>(), 16);
            Assert.AreEqual("DBDF", BitConverter.ToString(output).Replace("-", string.Empty));
        }

        [Test]
        public void Mutate_EmptyCorpus_SkipsTheSplice()
        {
            // 200 rounds of 1..8 edits draw the splice edit (1 in 11) many times; with no corpus entry to splice
            // from it is skipped, as in the harness, instead of indexing an empty list.
            var mutator = new SeededMutator(901);
            var input = new byte[] { 0x61, 0x62 };
            for (int i = 0; i < 200; i++)
                input = mutator.Mutate(input, Array.Empty<byte[]>(), 32);

            Assert.AreEqual(
                "0A9AAFA30D0583300D550D0A6368756E6B656427112C6780693B008020630A9A",
                BitConverter.ToString(input).Replace("-", string.Empty));
        }
    }
}
