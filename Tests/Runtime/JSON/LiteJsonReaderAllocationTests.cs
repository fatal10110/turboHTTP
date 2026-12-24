#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NUnit.Framework;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Allocation gates for #1039: the reader turns an unescaped string into one string and a number into
    /// its boxed value, without a builder copy or a string per number token.
    /// </summary>
    [TestFixture]
    public sealed class LiteJsonReaderAllocationTests
    {
        private const int NumberCount = 10_000;
        private const int StringChars = 100_000;

        // The reader object and the serializer's bookkeeping. A builder created before the first escape would
        // add more than 512 B, one string per number at least 24 B * 10,000, a builder copy of the string at
        // least 200,000 B.
        private const long MaxOverheadBytes = 512;

        private static readonly LiteJsonSerializer DecimalLite = new LiteJsonSerializer(
            LiteJsonSerializer.DefaultMaxInputBytes, LiteJsonSerializer.DefaultMaxNodes, readFractionsAsDecimal: true);

        [Test]
        public void Parse_LongArray_AllocatesNoStringPerNumber()
        {
            AssertOnlyValuesAllocated(i => -1_000_000L - i, json => new JsonReader(json).Parse());
        }

        [Test]
        public void Parse_UlongArray_AllocatesNoStringPerNumber()
        {
            AssertOnlyValuesAllocated(i => ulong.MaxValue - (ulong)i, json => new JsonReader(json).Parse());
        }

        [Test]
        public void Parse_DoubleArray_AllocatesNoStringPerNumber()
        {
            AssertOnlyValuesAllocated(i => i + 0.25d, json => new JsonReader(json).Parse());
        }

        [Test]
        public void Parse_DecimalArray_AllocatesNoStringPerNumber()
        {
            AssertOnlyValuesAllocated(i => i + 0.25m, json => DecimalLite.Deserialize<object>(json));
        }

        [Test]
        public void Parse_LongUnescapedString_AllocatesOneString()
        {
            string value = new string('a', StringChars);
            string json = "\"" + value + "\"";
            Assert.AreEqual(value, new JsonReader(json).Parse());

            long resultOnly = ThreadAllocations.PerRun(() => GC.KeepAlive(new string('a', StringChars)));
            long perParse = ThreadAllocations.PerRun(() => GC.KeepAlive(new JsonReader(json).Parse()));

            TestContext.WriteLine(
                $"{StringChars} char unescaped string: {perParse} B per parse; the result string alone: {resultOnly} B");
            Assert.Less(perParse - resultOnly, MaxOverheadBytes);
        }

        private static void AssertOnlyValuesAllocated<T>(Func<int, T> valueAt, Func<string, object> parse)
            where T : struct, IFormattable
        {
            T[] values = Enumerable.Range(0, NumberCount).Select(valueAt).ToArray();
            string json = "[" + string.Join(
                ",", values.Select(value => value.ToString(null, CultureInfo.InvariantCulture))) + "]";
            CollectionAssert.AreEqual(values.Cast<object>().ToList(), (List<object>)parse(json));

            // What the result itself costs: one box per number and the growing list.
            long resultOnly = ThreadAllocations.PerRun(() =>
            {
                var list = new List<object>();
                foreach (T value in values)
                    list.Add(value);
                GC.KeepAlive(list);
            });
            long perParse = ThreadAllocations.PerRun(() => GC.KeepAlive(parse(json)));

            TestContext.WriteLine(
                $"{NumberCount} {typeof(T).Name} values: {perParse} B per parse; the boxed values and their list alone: {resultOnly} B");
            Assert.Less(perParse - resultOnly, MaxOverheadBytes);
        }
    }
}
#endif
