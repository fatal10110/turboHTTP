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
    /// Hash-collision flooding in LiteJson objects (#1037): an object holds at most 65,536 members
    /// (one more is a <see cref="JsonParseException"/> naming the limit, never the member name), and
    /// objects hash their names with a per-process randomized ordinal comparer, while normal objects,
    /// duplicate names (last value wins) and member order parse exactly as before.
    /// </summary>
    public class LiteJsonMemberLimitTests
    {
        // JsonReader's documented per-object member limit.
        private const int MaxObjectMembers = 65_536;

        [Test]
        public void Reader_ObjectAtMemberLimit_Parses()
        {
            var json = BuildObject(MaxObjectMembers, i => "k" + i.ToString("D6"));

            var dict = (Dictionary<string, object>)new JsonReader(json).Parse();

            Assert.AreEqual(MaxObjectMembers, dict.Count);
            Assert.AreEqual(0L, dict["k000000"]);
            Assert.AreEqual((long)(MaxObjectMembers - 1), dict["k" + (MaxObjectMembers - 1).ToString("D6")]);
        }

        [Test]
        public void Reader_OneMemberOverLimit_ThrowsWithoutMemberName()
        {
            var json = BuildObject(MaxObjectMembers + 1, i => "secret-name-" + i.ToString("D6"));

            var ex = Assert.Throws<JsonParseException>(() => new JsonReader(json).Parse());

            StringAssert.Contains("object member count (65536)", ex.Message);
            StringAssert.Contains("position", ex.Message);
            StringAssert.DoesNotContain("secret-name", ex.Message);
        }

        [Test]
        public void Reader_HundredThousandPrecomputedCollidingNames_Rejected()
        {
            // The classic hash-flooding family: "Aa" and "BB" have the same 31-multiplier polynomial
            // hash, so every 17-block concatenation collides with every other (2^17 names). 10^5 of
            // them are past the member limit and rejected before the dictionary grows further.
            var names = BuildCollidingNames(100_000);
            Assert.AreEqual(PolynomialHash31(names[0]), PolynomialHash31(names[names.Count - 1]));

            var json = BuildObject(names.Count, i => names[i]);

            var ex = Assert.Throws<JsonParseException>(() => new JsonReader(json).Parse());
            StringAssert.Contains("object member count (65536)", ex.Message);
            StringAssert.DoesNotContain("AaAa", ex.Message);
            StringAssert.DoesNotContain("BBBB", ex.Message);
        }

        [Test]
        public void Reader_DuplicateNamesCountTowardLimit_LastValueWins()
        {
            var last = (Dictionary<string, object>)new JsonReader("{\"a\":1,\"b\":2,\"a\":3}").Parse();
            Assert.AreEqual(2, last.Count);
            Assert.AreEqual(3L, last["a"]);
            CollectionAssert.AreEqual(new[] { "a", "b" }, new List<string>(last.Keys));

            // Members are counted as written: repeating one name past the limit is rejected too.
            var json = BuildObject(MaxObjectMembers + 1, _ => "dup");
            var ex = Assert.Throws<JsonParseException>(() => new JsonReader(json).Parse());
            StringAssert.Contains("object member count (65536)", ex.Message);
        }

        [Test]
        public void Reader_LimitIsPerObject_NestedMembersDoNotAddUp()
        {
            var inner = BuildObject(MaxObjectMembers, i => "k" + i.ToString("D6"));
            var json = "{\"inner\":" + inner + ",\"second\":" + inner + ",\"tail\":true}";

            var dict = (Dictionary<string, object>)new JsonReader(json).Parse();

            Assert.AreEqual(3, dict.Count);
            Assert.AreEqual(MaxObjectMembers, ((Dictionary<string, object>)dict["inner"]).Count);
            Assert.AreEqual(MaxObjectMembers, ((Dictionary<string, object>)dict["second"]).Count);
            Assert.AreEqual(true, dict["tail"]);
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

        [Test]
        public void Serializer_OverMemberLimit_ThrowsSerializationExceptionWrappingParseError()
        {
            var json = BuildObject(MaxObjectMembers + 1, i => "k" + i.ToString("D6"));

            var ex = Assert.Throws<JsonSerializationException>(
                () => LiteJsonSerializer.Instance.Deserialize<Dictionary<string, object>>(json));

            Assert.That(ex.InnerException, Is.InstanceOf<JsonParseException>());
            StringAssert.Contains("object member count (65536)", ex.Message);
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
