using System;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>#682: the HPACK tables are data and code, never built when the first header block arrives.</summary>
    [TestFixture]
    public class HpackTableDataTests
    {
        [TestCase(typeof(HpackHuffman))]
        [TestCase(typeof(HpackStaticTable))]
        public void Table_HasNoTypeInitializer(Type table)
        {
            Assert.IsNull(table.TypeInitializer);
        }

        [Test]
        public void StaticFindMatch_MatchesALinearScanOfAppendixA()
        {
            for (int i = 1; i <= HpackStaticTable.Length; i++)
            {
                string name = HpackStaticTable.Get(i).Name;
                AssertMatchesScan(name.ToUpperInvariant(), "");
                AssertMatchesScan(name + "x", "");
                AssertMatchesScan(name, "no such value");
                for (int j = 1; j <= HpackStaticTable.Length; j++)
                    AssertMatchesScan(name, HpackStaticTable.Get(j).Value);
            }
            AssertMatchesScan("", "");
        }

        // The first entry with this name and value, else the first with this name.
        private static void AssertMatchesScan(string name, string value)
        {
            var expected = (Index: 0, Match: HpackMatchType.None);
            for (int i = 1; i <= HpackStaticTable.Length; i++)
            {
                var entry = HpackStaticTable.Get(i);
                if (entry == (name, value))
                {
                    expected = (i, HpackMatchType.FullMatch);
                    break;
                }
                if (entry.Name == name && expected.Index == 0)
                    expected = (i, HpackMatchType.NameMatch);
            }
            Assert.AreEqual(expected, HpackStaticTable.FindMatch(name, value), "{0}: {1}", name, value);
        }
    }
}
