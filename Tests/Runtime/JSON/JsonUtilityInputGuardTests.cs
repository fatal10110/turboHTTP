using System;
using System.Buffers;
using System.Text;
using NUnit.Framework;
using TurboHTTP.JSON;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// The checks <see cref="JsonUtilitySerializer"/> runs before and after the engine's JSON code (#941):
    /// one leading BOM is removed, input nested deeper than 64 levels is rejected before it reaches the
    /// engine parser, and written text with a bare word other than true/false/null (NaN, Infinity) is
    /// rejected. Every case here throws or returns before an engine call, so the file runs in the
    /// engine-free unit job as well.
    /// </summary>
    public class JsonUtilityInputGuardTests
    {
        private static JsonUtilitySerializer Serializer => JsonUtilitySerializer.Instance;

        [Serializable]
        public class Node
        {
            public int value;
        }

        private static string NestedObjects(int depth)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < depth; i++)
                sb.Append("{\"a\":");
            sb.Append('1');
            sb.Append('}', depth);
            return sb.ToString();
        }

        private static string NestedArrays(int depth)
        {
            return new string('[', depth) + new string(']', depth);
        }

        [Test]
        public void DeepObject_IsRejectedBeforeTheEngineParser()
        {
            var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<Node>(NestedObjects(65)));
            StringAssert.Contains("Maximum nesting depth (64) exceeded", ex.Message);

            ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize(NestedObjects(5000), typeof(Node)));
            StringAssert.Contains("Maximum nesting depth (64) exceeded", ex.Message);
        }

        [Test]
        public void DeepArrays_AndBomPrefixedBytes_AreRejected()
        {
            var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<Node>("{\"a\":" + NestedArrays(70) + "}"));
            StringAssert.Contains("Maximum nesting depth (64) exceeded", ex.Message);

            byte[] json = Encoding.UTF8.GetBytes("\uFEFF" + NestedObjects(65));
            ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<Node>(new ReadOnlySequence<byte>(json)));
            StringAssert.Contains("Maximum nesting depth (64) exceeded", ex.Message);
        }

        [Test]
        public void BomPrefixedNull_IsNull_AndBomOnly_IsEmpty()
        {
            Assert.IsNull(Serializer.Deserialize<Node>("\uFEFFnull"));
            Assert.IsNull(Serializer.Deserialize("\uFEFF null ", typeof(Node)));

            byte[] bytes = Encoding.UTF8.GetBytes("\uFEFFnull");
            Assert.IsNull(Serializer.Deserialize<Node>(new ReadOnlySequence<byte>(bytes)));

            var ex = Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<Node>("\uFEFF"));
            StringAssert.Contains("null or empty", ex.Message);
        }

        [Test]
        public void StripByteOrderMark_RemovesExactlyOne()
        {
            Assert.AreEqual("{}", JsonUtilitySerializer.StripByteOrderMark("\uFEFF{}"));
            Assert.AreEqual("\uFEFF{}", JsonUtilitySerializer.StripByteOrderMark("\uFEFF\uFEFF{}"));
            Assert.AreEqual("{}", JsonUtilitySerializer.StripByteOrderMark("{}"));
            Assert.AreEqual(string.Empty, JsonUtilitySerializer.StripByteOrderMark("\uFEFF"));
            Assert.IsNull(JsonUtilitySerializer.StripByteOrderMark(null));
        }

        [Test]
        public void Scan_AtTheLimit_AndBracketsInStrings_Pass()
        {
            Assert.DoesNotThrow(() => JsonUtilitySerializer.ScanJsonText(NestedObjects(64), false));
            Assert.DoesNotThrow(() => JsonUtilitySerializer.ScanJsonText(NestedArrays(64), true));

            string brackets = "{\"a\":\"" + new string('[', 100) + "\\\"" + new string('{', 100) + "\"}";
            Assert.DoesNotThrow(() => JsonUtilitySerializer.ScanJsonText(brackets, true));

            Assert.Throws<JsonSerializationException>(() => JsonUtilitySerializer.ScanJsonText(NestedArrays(65), false));
        }

        [Test]
        public void Scan_StrayClosers_DoNotRaiseTheLimit()
        {
            var ex = Assert.Throws<JsonSerializationException>(
                () => JsonUtilitySerializer.ScanJsonText(new string(']', 10) + NestedArrays(65), false));
            StringAssert.Contains("Maximum nesting depth (64) exceeded", ex.Message);

            ex = Assert.Throws<JsonSerializationException>(
                () => JsonUtilitySerializer.ScanJsonText(new string('}', 10) + NestedObjects(65), true));
            StringAssert.Contains("Maximum nesting depth (64) exceeded", ex.Message);
        }

        [TestCase("{\"x\":NaN}")]
        [TestCase("{\"x\":Infinity}")]
        [TestCase("{\"x\":-Infinity}")]
        [TestCase("{\"x\":nan}")]
        [TestCase("{\"x\":inf}")]
        [TestCase("{\"x\":-inf}")]
        [TestCase("[1.#INF]")]
        public void Scan_WriteMode_RejectsNonFiniteWords(string json)
        {
            var ex = Assert.Throws<JsonSerializationException>(() => JsonUtilitySerializer.ScanJsonText(json, true));
            StringAssert.Contains("not JSON", ex.Message);
            Assert.DoesNotThrow(() => JsonUtilitySerializer.ScanJsonText(json, false));
        }

        [Test]
        public void Scan_WriteMode_AcceptsJsonNumbersAndLiterals()
        {
            const string json = "{\"a\":1e5,\"b\":-2.5E-3,\"c\":true,\"d\":false,\"e\":null,\"f\":\"NaN Infinity\","
                + "\"g\":[0,-0.0,1E+2],\"h\":{\"i\":\"\\\"}\"}}";
            Assert.DoesNotThrow(() => JsonUtilitySerializer.ScanJsonText(json, true));
        }

        [Test]
        public void Scan_LongWord_IsQuotedBounded()
        {
            string json = "{\"x\":" + new string('N', 1000) + "}";
            var ex = Assert.Throws<JsonSerializationException>(() => JsonUtilitySerializer.ScanJsonText(json, true));
            Assert.Less(ex.Message.Length, 400);
        }
    }
}
