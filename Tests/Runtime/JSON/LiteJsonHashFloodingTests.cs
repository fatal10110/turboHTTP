using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Hash-collision flooding in LiteJson objects (#1037): objects hash their names with a shared
    /// per-process randomized ordinal comparer, so names precomputed to collide do not collide in the
    /// returned dictionaries, while normal objects, duplicate names (last value wins) and member order
    /// parse exactly as before.
    /// </summary>
    public class LiteJsonHashFloodingTests
    {
        [Test]
        public void Reader_HundredThousandPrecomputedCollidingNames_HashToDistinctBuckets()
        {
            // The classic hash-flooding family: "Aa" and "BB" have the same 31-multiplier polynomial
            // hash, so every 17-block concatenation collides with every other (2^17 names).
            var names = BuildCollidingNames(100_000);
            var polynomial = new HashSet<int>();
            foreach (var n in names)
                polynomial.Add(PolynomialHash31(n));
            Assert.AreEqual(1, polynomial.Count, "the precomputed names all collide under the 31-polynomial hash");

            var json = BuildObject(names.Count, i => names[i]);
            var dict = (Dictionary<string, object>)new JsonReader(json).Parse();

            Assert.AreEqual(100_000, dict.Count);
            Assert.AreEqual(0L, dict[names[0]]);
            Assert.AreEqual(99_999L, dict[names[names.Count - 1]]);

            // A keyed 32-bit hash is expected to give about one colliding pair over 10^5 names, so
            // at least 99,900 distinct values means insertion stayed expected O(1) per member.
            var keyed = new HashSet<int>();
            foreach (var n in names)
                keyed.Add(dict.Comparer.GetHashCode(n));
            Assert.GreaterOrEqual(keyed.Count, 99_900);
        }

        [Test]
        public void Reader_DuplicateNames_LastValueWinsInInsertionOrder()
        {
            var last = (Dictionary<string, object>)new JsonReader("{\"a\":1,\"b\":2,\"a\":3}").Parse();

            Assert.AreEqual(2, last.Count);
            Assert.AreEqual(3L, last["a"]);
            CollectionAssert.AreEqual(new[] { "a", "b" }, new List<string>(last.Keys));
        }

        [Test]
        public void Reader_LargeObject_ParsesWithoutMemberCap()
        {
            // Members are bounded by MaxNodes (each value counts), not by a per-object cap.
            var json = BuildObject(70_000, i => "k" + i.ToString("D6"));

            var dict = LiteJsonSerializer.Instance.Deserialize<Dictionary<string, object>>(json);

            Assert.AreEqual(70_000, dict.Count);
            Assert.AreEqual(69_999L, dict["k069999"]);
        }

        [Test]
        public void Reader_Objects_UseSharedRandomizedOrdinalComparer()
        {
            var first = (Dictionary<string, object>)new JsonReader("{\"a\":{}}").Parse();
            var nested = (Dictionary<string, object>)first["a"];
            var other = (Dictionary<string, object>)new JsonReader("{}").Parse();

            // Not the runtime default (Mono and IL2CPP do not randomize string hashes); one instance per process.
            Assert.AreNotSame(EqualityComparer<string>.Default, first.Comparer);
            Assert.AreNotSame(StringComparer.Ordinal, first.Comparer);
            Assert.AreSame(first.Comparer, nested.Comparer);
            Assert.AreSame(first.Comparer, other.Comparer);

            var comparer = first.Comparer;
            var name = "na" + "me";
            Assert.AreEqual(comparer.GetHashCode("name"), comparer.GetHashCode(name));
            Assert.IsTrue(comparer.Equals("name", name));
            Assert.IsFalse(comparer.Equals("name", "Name"));
            Assert.IsFalse(comparer.Equals("\u00C5", "A\u030A"), "ordinal, not culture-aware equality");
            Assert.Throws<ArgumentNullException>(() => comparer.GetHashCode(null));
        }

        [Test]
        public void Reader_NormalObject_ParsesUnchanged()
        {
            const string json = "{\"Name\":\"x\",\"name\":1,\"\u00C5\":2,\"A\u030A\":3,\"\":null,\"long name with spaces\":[1,2]}";

            var dict = (Dictionary<string, object>)new JsonReader(json).Parse();

            CollectionAssert.AreEqual(
                new[] { "Name", "name", "\u00C5", "A\u030A", "", "long name with spaces" },
                new List<string>(dict.Keys));
            Assert.AreEqual("x", dict["Name"]);
            Assert.AreEqual(1L, dict["name"]);
            Assert.AreEqual(2L, dict["\u00C5"]);
            Assert.AreEqual(3L, dict["A\u030A"]);
            Assert.IsNull(dict[""]);
            Assert.IsTrue(dict.TryGetValue("long name with spaces", out var list));
            Assert.AreEqual(2, ((List<object>)list).Count);
            Assert.IsFalse(dict.ContainsKey("NAME"));
        }

        private static string BuildObject(int members, Func<int, string> name)
        {
            var sb = new StringBuilder(members * 16 + 2);
            sb.Append('{');
            for (int i = 0; i < members; i++)
            {
                if (i > 0)
                    sb.Append(',');
                sb.Append('"').Append(name(i)).Append("\":").Append(i);
            }

            sb.Append('}');
            return sb.ToString();
        }

        private static List<string> BuildCollidingNames(int count)
        {
            const int Blocks = 17;
            var names = new List<string>(count);
            var sb = new StringBuilder(Blocks * 2);
            for (int bits = 0; names.Count < count; bits++)
            {
                sb.Clear();
                for (int b = 0; b < Blocks; b++)
                    sb.Append(((bits >> b) & 1) == 0 ? "Aa" : "BB");
                names.Add(sb.ToString());
            }

            return names;
        }

        private static int PolynomialHash31(string s)
        {
            int h = 0;
            foreach (char c in s)
                h = unchecked(h * 31 + c);
            return h;
        }
    }
}
