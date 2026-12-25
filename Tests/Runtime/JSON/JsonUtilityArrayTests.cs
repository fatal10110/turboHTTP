using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// How <see cref="JsonUtilitySerializer"/> reads a top-level array (#942): the whole document is held to
    /// LiteJson's grammar and limits before any element is read, with LiteJson's own errors, and each element
    /// is read from its own text. Custom element types appear only where the call throws before the engine's
    /// parser, so the file runs in the engine-free unit job as well.
    /// </summary>
    [TestFixture]
    public sealed class JsonUtilityArrayTests
    {
        private static JsonUtilitySerializer Serializer => JsonUtilitySerializer.Instance;

        private static LiteJsonSerializer Lite => LiteJsonSerializer.Instance;

        [Serializable]
        public class Node
        {
            public int value;
        }

        [Serializable]
        public struct Pair
        {
            public int x;
        }

        public enum Color
        {
            Red,
            Green
        }

        // Each one is wrong in a way LiteJson names; the position in its message is in the whole document.
        private static readonly string[] Malformed =
        {
            " ", "[", "]", "[1", "[1,", "[1,]", "[,1]", "[1 2]", "[1]]", "[1] x", "[1],", "[1}", "{\"a\":1",
            "[{]", "[{\"a\"}]", "[{\"a\":}]", "[{\"a\":1,}]", "[{\"a\":1 \"b\":2}]", "[{a:1}]", "[{'a':1}]", "[{1:1}]",
            "[{\"a\":1]", "[[1]", "[[1,],2]", "[{\"a\":[1,{\"b\":tru}]}]",
            "[tru]", "[truex]", "[True]", "[nul]", "[nulls]", "[fals]", "[NaN]", "[Infinity]", "[-Infinity]", "[undefined]",
            "[01]", "[-]", "[-01]", "[+1]", "[1.]", "[.5]", "[1.e1]", "[1e]", "[1e+]", "[0x1]", "[1_000]", "[1e400]",
            "[-1e400]", "[{\"a\":1e309}]", "[1,/*c*/2]", "[1]//c", "[\"a]", "[\"a\\\"]", "[\"\\", "[\"\\x\"]", "[\"\\u12\"]",
            "[\"\\u12G4\"]", "[\"\\u 123\"]", "[\"\\uD83D\"]", "[\"\\uD83Dx\"]", "[\"\\uD83D\\n\"]", "[\"\\uD83D\\u0041\"]",
            "[\"\\uDE00\"]", "[\"a\nb\"]", "[\"\t\"]", "[\"\0\"]", "[{\"a\nb\":1}]", "[\u00A01]", "[1\u000B]", "[1\u2028]",
            "\u00A0[1]", "[\uFEFF1]", "\uFEFF\uFEFF\uFEFF[1]", "nul", "tru", "\"a", "{", "-", "1 2", "[\uFF11]", "[1\u0661]"
        };

        [TestCaseSource(nameof(Malformed))]
        public void MalformedDocument_FailsWithLiteJsonsError_BeforeAnyElementIsRead(string json)
        {
            string expected = Assert.Throws<JsonSerializationException>(
                () => Lite.Deserialize<object>(JsonUtilitySerializer.StripByteOrderMark(json))).Message;

            foreach (Type type in new[] { typeof(Node[]), typeof(object[]), typeof(int[][]), typeof(Node[][]), typeof(List<Node>[]) })
            {
                var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize(json, type), type.Name);
                Assert.AreEqual(expected, ex.Message, type.Name);
            }
        }

        [Test]
        public void NumberTooLongForADouble_FailsLikeLiteJson()
        {
            foreach (string number in new[] { new string('9', 310), "1" + new string('0', 309) + ".5", "-" + new string('9', 400) })
            {
                string json = "[1," + number + "]";
                string expected = Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<object>(json)).Message;
                Assert.AreEqual(
                    expected, Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<Node[]>(json)).Message);
            }

            Assert.AreEqual(1e308, Serializer.Deserialize<double[]>("[1" + new string('0', 308) + "]")[0]);
            Assert.AreEqual(0.0, Serializer.Deserialize<double[]>("[1e-400]")[0]);
        }

        [Test]
        public void ErrorPosition_IsInTheWholeDocument()
        {
            var ex = Assert.Throws<JsonSerializationException>(
                () => Serializer.Deserialize<Node[]>("[{\"value\":1}, {\"value\":02}]"));
            StringAssert.Contains("Leading zero in number at position 23", ex.Message);
        }

        [Test]
        public void Depth_CountsTheOuterArray()
        {
            string Nested(int depth) => new string('[', depth) + new string(']', depth);
            string Objects(int depth) => string.Concat(Enumerable.Repeat("{\"a\":", depth)) + "1" + new string('}', depth);

            Assert.AreEqual(1, Serializer.Deserialize<object[]>(Nested(64)).Length);
            Assert.AreEqual(2, Serializer.Deserialize<object[]>("[" + Objects(63) + "," + Objects(63) + "]").Length);

            foreach (string json in new[] { Nested(65), Nested(5000), "[" + Objects(64) + "]", "[1," + Nested(64) + "]" })
            {
                foreach (Type type in new[] { typeof(object[]), typeof(Node[]), typeof(Node[][]) })
                {
                    var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize(json, type));
                    StringAssert.Contains("Maximum nesting depth (64) exceeded", ex.Message);
                }
            }
        }

        [Test]
        public void ValueBudget_CoversTheWholeDocument()
        {
            string Nulls(int count) => string.Join(",", Enumerable.Repeat("null", count));

            // The array itself is one value.
            Assert.AreEqual(
                LiteJsonSerializer.DefaultMaxNodes - 1,
                Serializer.Deserialize<Node[]>("[" + Nulls(LiteJsonSerializer.DefaultMaxNodes - 1) + "]").Length);

            string half = "[" + Nulls(LiteJsonSerializer.DefaultMaxNodes / 2) + "]";
            foreach (string json in new[]
                { "[" + Nulls(LiteJsonSerializer.DefaultMaxNodes) + "]", "[" + half + "," + half + "]" })
            {
                foreach (Type type in new[] { typeof(Node[]), typeof(Node[][]) })
                {
                    var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize(json, type));
                    StringAssert.Contains("Maximum node count (1000000) exceeded", ex.Message);
                }
            }
        }

        [TestCase('a', 1)]
        [TestCase('\u00E9', 2)]
        [TestCase('\u20AC', 3)]
        public void SizeLimit_CountsUtf8Bytes(char fill, int bytesPerChar)
        {
            const int Max = LiteJsonSerializer.DefaultMaxInputBytes;
            int chars = (Max - 4) / bytesPerChar;
            string body = new string(fill, chars);
            string atLimit = "[\"" + body + "\"]" + new string(' ', Max - 4 - (chars * bytesPerChar));

            Assert.AreEqual(chars, Serializer.Deserialize<string[]>(atLimit)[0].Length);

            foreach (Type type in new[] { typeof(string[]), typeof(Node[]) })
            {
                var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize(atLimit + " ", type));
                StringAssert.Contains("16777217 bytes exceeds MaxInputBytes", ex.Message);
            }
        }

        [TestCase("{\"a\":1}")]
        [TestCase("\"[1]\"")]
        [TestCase("12")]
        [TestCase("true")]
        public void OtherRootValues_AreRejected(string json)
        {
            var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<Node[]>(json));
            Assert.AreEqual("Expected a JSON array for 'Node[]' but got a JSON object.", ex.Message);

            ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<Node[][]>("[[], " + json + "]"));
            Assert.AreEqual("Expected a JSON array for 'Node[]' but got a JSON object.", ex.Message);
        }

        [Test]
        public void Null_AndEmpty()
        {
            Assert.IsNull(Serializer.Deserialize<Node[]>("null"));
            Assert.IsNull(Serializer.Deserialize<Node[]>(" \r\n\tnull "));
            Assert.IsNull(Serializer.Deserialize<Node[]>("\uFEFFnull"));
            Assert.IsEmpty(Serializer.Deserialize<Node[]>("[]"));
            Assert.IsEmpty(Serializer.Deserialize<Node[]>("\uFEFF [ \t\r\n] "));
            Assert.IsEmpty(Serializer.Deserialize<Node[]>("\uFEFF\uFEFF[]"), "LiteJson ignores one mark as well");
            Assert.AreEqual(new Node[] { null, null }, Serializer.Deserialize<Node[]>("[null , null]"));
            Assert.AreEqual(new Pair?[] { null }, Serializer.Deserialize<Pair?[]>("[null]"));
            Assert.AreEqual(new int?[] { 1, null }, Serializer.Deserialize<int?[]>("[1,null]"));

            var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<Pair[]>("[null]"));
            Assert.AreEqual("Cannot convert null to value type 'Pair'", ex.Message);
            ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<int[]>("[1,null]"));
            Assert.AreEqual("Cannot convert null to value type 'Int32'", ex.Message);
        }

        [Test]
        public void NestedArrays_KeepTheirShape()
        {
            Assert.AreEqual(
                new[] { new[] { 1, 2 }, new int[0], null, new[] { -3 } },
                Serializer.Deserialize<int[][]>(" [ [1 , 2], [ ], null, [-3] ] "));

            string[][][] cube = Serializer.Deserialize<string[][][]>("[[[\"a\",\"],[\"],[]],[],[null,[null,\"\\\"]\"]]]");
            Assert.AreEqual(3, cube.Length);
            Assert.AreEqual(new[] { new[] { "a", "],[" }, new string[0] }, cube[0]);
            Assert.IsEmpty(cube[1]);
            Assert.AreEqual(new[] { null, new[] { null, "\"]" } }, cube[2]);

            // Arrays below the array type belong to the element.
            object[][] mixed = Serializer.Deserialize<object[][]>("[[[1,[2]],{\"a\":[3]}],[4]]");
            Assert.AreEqual(2, mixed[0].Length);
            Assert.AreEqual(new List<object> { 1L, new List<object> { 2L } }, mixed[0][0]);
            Assert.AreEqual(new List<object> { 3L }, ((Dictionary<string, object>)mixed[0][1])["a"]);
            Assert.AreEqual(4L, mixed[1][0]);

            Assert.AreEqual(new[] { new Node[] { null }, null }, Serializer.Deserialize<Node[][]>("[[null],null]"));
        }

        [Test]
        public void Strings_AreUnescapedOnce_AndBracketsInThemAreText()
        {
            const string json = "[\"\\\"\\\\\\/\\b\\f\\n\\r\\t\",\"\\u0041\\u00e9\\u20AC\\uD83D\\uDE00\\u0000\",\"[{,}]\",\"\\\\\",\"\",\"\\\\u0041\"]";

            Assert.AreEqual(
                new[] { "\"\\/\b\f\n\r\t", "A\u00E9\u20AC\uD83D\uDE00\0", "[{,}]", "\\", "", "\\u0041" },
                Serializer.Deserialize<string[]>(json));
        }

        [Test]
        public void BuiltInElements_AreConverted()
        {
            Assert.AreEqual(new[] { true, false }, Serializer.Deserialize<bool[]>("[true,false]"));
            Assert.AreEqual(new[] { Color.Green, Color.Red }, Serializer.Deserialize<Color[]>("[1,0]"));
            Assert.AreEqual(new[] { ulong.MaxValue }, Serializer.Deserialize<ulong[]>("[18446744073709551615]"));
            Assert.AreEqual(new[] { long.MinValue }, Serializer.Deserialize<long[]>("[-9223372036854775808]"));
            Assert.AreEqual(new[] { 2, 100 }, Serializer.Deserialize<int[]>("[2.0,1e2]"));
            Assert.AreEqual(new[] { 0.1, -2.5e-3 }, Serializer.Deserialize<double[]>("[0.1,-2.5E-3]"));
            Assert.AreEqual(
                new[] { new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) },
                Serializer.Deserialize<DateTime[]>("[\"2026-01-02T03:04:05Z\"]"));

            var maps = Serializer.Deserialize<Dictionary<string, object>[]>("[{\"a\":1,\"b\":2,\"a\":3},{}]");
            Assert.AreEqual(3L, maps[0]["a"], "the last duplicate wins");
            Assert.AreEqual(new[] { "a", "b" }, maps[0].Keys);
            Assert.IsEmpty(maps[1]);

            StringAssert.Contains(
                "1.5 is not an integer",
                Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<int[]>("[1,1.5]")).Message);
            StringAssert.Contains(
                "Value 256 overflows target type 'Byte'",
                Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<byte[]>("[256]")).Message);
            Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<int[]>("[\"1\"]"));
        }

        [Test]
        public void NumberElements_AreReadFromTheirOwnText()
        {
            // Not from a double written back as text, which made 0.1 into 0.10000000000000001 and 1.0 into 1.
            Assert.AreEqual(
                new[] { 0.1m, 1234567890.123456789012m },
                Serializer.Deserialize<decimal[]>("[0.1,1234567890.123456789012]"));

            const string json = "[1.0,1,{\"a\":[2.0]}]";
            object[] items = Serializer.Deserialize<object[]>(json);
            Assert.IsInstanceOf<double>(items[0]);
            Assert.IsInstanceOf<long>(items[1]);
            Assert.AreEqual(Lite.Deserialize<List<object>>(json), items);
            Assert.IsInstanceOf<double>(((List<object>)((Dictionary<string, object>)items[2])["a"])[0]);
        }

        [Test]
        public void UnsupportedElementType_IsAConfigurationError()
        {
            var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<List<Node>[]>("[null,[]]"));
            Assert.IsInstanceOf<NotSupportedException>(ex.InnerException);
            Assert.AreEqual(new List<Node>[] { null }, Serializer.Deserialize<List<Node>[]>("[null]"));
        }

        [Test]
        public void GeneratedDocuments_AreAcceptedAndReadLikeLiteJson()
        {
            var random = new Random(942);
            int accepted = 0;
            int rejected = 0;
            for (int i = 0; i < 20000; i++)
            {
                var text = new StringBuilder();
                AppendArray(text, random, 0);
                if (i % 2 == 1)
                    Mutate(text, random);
                string json = text.ToString();

                object expected = null;
                string error = null;
                try
                {
                    expected = Lite.Deserialize<object>(JsonUtilitySerializer.StripByteOrderMark(json));
                }
                catch (JsonSerializationException ex)
                {
                    error = ex.Message;
                }

                if (error != null)
                {
                    rejected++;
                    var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<object[]>(json), json);
                    Assert.AreEqual(error, ex.Message, json);
                }
                else if (expected is List<object> items)
                {
                    accepted++;
                    AssertSame(items, Serializer.Deserialize<object[]>(json), json);
                }
            }

            Assert.Greater(accepted, 10000);
            Assert.Greater(rejected, 3000);
        }

        [Test]
        public void SplitInput_ReadsLikeOneSegment()
        {
            byte[] bytes = Encoding.UTF8.GetBytes("\uFEFF[\"\u20AC\",\"a\"]");
            Assert.AreEqual(new[] { "\u20AC", "a" }, Serializer.Deserialize<string[]>(new ReadOnlySequence<byte>(bytes)));
            for (int split = 0; split <= bytes.Length; split++)
            {
                var first = new Segment(bytes.AsMemory(0, split), 0);
                var last = new Segment(bytes.AsMemory(split), split);
                first.Link(last);
                var input = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
                Assert.AreEqual(new[] { "\u20AC", "a" }, Serializer.Deserialize<string[]>(input), $"split at {split}");
            }

            var slice = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("xx[1]yy"), 2, 3);
            Assert.AreEqual(new[] { 1 }, Serializer.Deserialize<int[]>(slice));

            var ex = Assert.Throws<JsonSerializationException>(
                () => Serializer.Deserialize<Node[]>(ReadOnlySequence<byte>.Empty));
            Assert.AreEqual("JSON string is null or empty", ex.Message);
        }

        private static readonly string[] Scalars =
        {
            "null", "true", "false", "0", "-0", "7", "-12", "1.5", "2.0", "1e3", "-2.5E-3", "9223372036854775808",
            "18446744073709551616", "1e308", "\"\"", "\"a\"", "\"[\"", "\"]}\"", "\"\\\"\"", "\"\\\\\"", "\"\\u0041\"",
            "\"\\uD83D\\uDE00\"", "\"\u20AC\"", "\" , \""
        };

        private static readonly string[] Spaces = { "", "", "", " ", "\t", "\r\n" };

        // The lone surrogate is built at run time: a string literal does not keep it in an IL2CPP player (#1906).
        private static readonly string MutationAlphabet =
            "[]{},:\"\\ueE+-.0123456789 \n\0ntfals\uFEFF\u00A0" + new string((char)0xD83D, 1);

        private static void AppendValue(StringBuilder text, Random random, int depth)
        {
            text.Append(Spaces[random.Next(Spaces.Length)]);
            int kind = depth < 4 ? random.Next(6) : 5;
            if (kind == 0)
                AppendArray(text, random, depth + 1);
            else if (kind == 1)
                AppendObject(text, random, depth + 1);
            else
                text.Append(Scalars[random.Next(Scalars.Length)]);
            text.Append(Spaces[random.Next(Spaces.Length)]);
        }

        private static void AppendArray(StringBuilder text, Random random, int depth)
        {
            text.Append('[');
            int count = random.Next(5);
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                    text.Append(',');
                AppendValue(text, random, depth);
            }

            text.Append(']');
        }

        private static void AppendObject(StringBuilder text, Random random, int depth)
        {
            text.Append('{');
            int count = random.Next(4);
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                    text.Append(',');
                text.Append("\"k").Append(random.Next(3)).Append("\":");
                AppendValue(text, random, depth);
            }

            text.Append('}');
        }

        private static void Mutate(StringBuilder text, Random random)
        {
            int at = random.Next(text.Length);
            char c = MutationAlphabet[random.Next(MutationAlphabet.Length)];
            switch (random.Next(3))
            {
                case 0: text.Remove(at, 1); break;
                case 1: text.Insert(at, c); break;
                default: text[at] = c; break;
            }
        }

        private static void AssertSame(object expected, object actual, string json)
        {
            switch (expected)
            {
                case List<object> list:
                    var items = (IList<object>)actual;
                    Assert.AreEqual(list.Count, items.Count, json);
                    for (int i = 0; i < list.Count; i++)
                        AssertSame(list[i], items[i], json);
                    break;
                case Dictionary<string, object> map:
                    var members = (Dictionary<string, object>)actual;
                    Assert.AreEqual(map.Keys, members.Keys, json);
                    foreach (KeyValuePair<string, object> member in map)
                        AssertSame(member.Value, members[member.Key], json);
                    break;
                case long _:
                case ulong _:
                case double _:
                    Assert.IsTrue(actual is long || actual is ulong || actual is double, json);
                    Assert.AreEqual(Convert.ToDouble(expected), Convert.ToDouble(actual), json);
                    break;
                default:
                    Assert.AreEqual(expected, actual, json);
                    break;
            }
        }

        private sealed class Segment : ReadOnlySequenceSegment<byte>
        {
            internal Segment(ReadOnlyMemory<byte> memory, long runningIndex)
            {
                Memory = memory;
                RunningIndex = runningIndex;
            }

            internal void Link(Segment next) => Next = next;
        }
    }
}
