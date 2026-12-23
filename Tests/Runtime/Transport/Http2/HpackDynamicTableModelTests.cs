using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #683: the ring-buffer dynamic table against a plain newest-first list that follows RFC 7541 Sections
    /// 4.1 to 4.4 literally, through growth, wrap-around, eviction and size changes.
    /// </summary>
    [TestFixture]
    public class HpackDynamicTableModelTests
    {
        [TestCase(0)]
        [TestCase(34)]
        [TestCase(300)]
        [TestCase(4096)]
        [TestCase(20000)]
        public void AnySequence_MatchesTheListModel(int maxSize)
        {
            var table = new HpackDynamicTable(maxSize);
            var model = new List<(string Name, string Value)>();
            int modelMax = maxSize;
            uint state = (uint)maxSize + 7541;

            for (int step = 0; step < 3000; step++)
            {
                int action = Next(ref state, 100);
                if (action == 0)
                {
                    modelMax = Next(ref state, maxSize + 1);
                    table.SetMaxSize(modelMax);
                    Evict(model, modelMax);
                }
                else if (action == 1)
                {
                    modelMax = maxSize;
                    table.SetMaxSize(modelMax);
                }
                else
                {
                    string name = "n" + Next(ref state, 20).ToString();
                    var value = new string((char)('a' + Next(ref state, 4)), Next(ref state, 100) == 0 ? 400 : Next(ref state, 5));
                    table.Add(name, value);

                    // Section 4.4: evict until the new entry fits, or until the table is empty.
                    int size = Size(name, value);
                    Evict(model, modelMax - size);
                    if (size <= modelMax)
                        model.Insert(0, (name, value));
                }

                AssertSame(model, modelMax, table, step);
            }
        }

        private static void AssertSame(List<(string Name, string Value)> model, int modelMax, HpackDynamicTable table,
            int step)
        {
            int size = 0;
            foreach (var (name, value) in model)
                size += Size(name, value);

            Assert.AreEqual(model.Count, table.Count, "count at step {0}", step);
            Assert.AreEqual(size, table.CurrentSize, "size at step {0}", step);
            Assert.AreEqual(modelMax, table.MaxSize, "maximum size at step {0}", step);
            for (int i = 0; i < model.Count; i++)
            {
                if (model[i] != table.Get(62 + i))
                    Assert.Fail("entry {0} at step {1}: expected {2}, got {3}", i, step, model[i], table.Get(62 + i));
            }
            Assert.Throws<HpackDecodingException>(() => table.Get(62 + model.Count));

            for (int n = 0; n < 20; n++)
            {
                int newestName = model.FindIndex(e => e.Name == "n" + n.ToString());
                int newestFull = model.FindIndex(e => e.Name == "n" + n.ToString() && e.Value == "aa");
                var expected = newestFull >= 0 ? (62 + newestFull, HpackMatchType.FullMatch)
                    : newestName >= 0 ? (62 + newestName, HpackMatchType.NameMatch)
                    : (0, HpackMatchType.None);
                Assert.AreEqual(expected, table.FindMatch("n" + n.ToString(), "aa"), "match of n{0} at step {1}", n, step);
            }
        }

        private static void Evict(List<(string Name, string Value)> model, int limit)
        {
            int size = 0;
            foreach (var (name, value) in model)
                size += Size(name, value);
            while (size > limit && model.Count > 0)
            {
                var oldest = model[model.Count - 1];
                size -= Size(oldest.Name, oldest.Value);
                model.RemoveAt(model.Count - 1);
            }
        }

        private static int Size(string name, string value) => name.Length + value.Length + 32;

        private static int Next(ref uint state, int bound)
        {
            state = unchecked(state * 1664525u + 1013904223u);
            return (int)((state >> 8) % (uint)bound);
        }
    }
}
