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
    /// Node budget of the LiteJson reader (#1038): every value (container or scalar, object keys not
    /// counted) counts once, one past <see cref="JsonReader.MaxNodes"/> is a
    /// <see cref="JsonParseException"/>, and <see cref="LiteJsonSerializer.MaxNodes"/> sits next to
    /// <see cref="LiteJsonSerializer.MaxInputBytes"/>.
    /// </summary>
    public class LiteJsonNodeBudgetTests
    {
        [Test]
        public void Reader_DocumentAtBudget_Parses()
        {
            // One array plus two objects: three values.
            var result = new JsonReader("[{},{}]", maxNodes: 3).Parse();

            Assert.That(result, Is.InstanceOf<List<object>>());
            Assert.AreEqual(2, ((List<object>)result).Count);
        }

        [Test]
        public void Reader_OneContainerOverBudget_Throws()
        {
            var ex = Assert.Throws<JsonParseException>(() => new JsonReader("[{},{},{}]", maxNodes: 3).Parse());

            StringAssert.Contains("node count (3)", ex.Message);
        }

        [Test]
        public void Reader_ScalarsCount_KeysDoNot()
        {
            // Object + two values = 3; the keys "a" and "b" are not values.
            const string json = "{\"a\":1,\"b\":\"x\"}";

            Assert.DoesNotThrow(() => new JsonReader(json, maxNodes: 3).Parse());
            Assert.Throws<JsonParseException>(() => new JsonReader(json, maxNodes: 2).Parse());
        }

        [Test]
        public void Reader_LoneScalar_CountsOnce()
        {
            Assert.AreEqual(5L, new JsonReader("5", maxNodes: 1).Parse());
            Assert.IsNull(new JsonReader("null", maxNodes: 1).Parse());
        }

        [Test]
        public void Reader_DefaultBudget_RejectsOneValueMore()
        {
            Assert.AreEqual(1_000_000, JsonReader.DefaultMaxNodes);
            Assert.AreEqual(JsonReader.DefaultMaxNodes, new JsonReader("0").MaxNodes);

            // The array plus DefaultMaxNodes elements is one value over the default budget.
            var json = BuildZeroArray(JsonReader.DefaultMaxNodes);

            var ex = Assert.Throws<JsonParseException>(() => new JsonReader(json).Parse());
            StringAssert.Contains("node count (1000000)", ex.Message);
        }

        [Test]
        public void Reader_DefaultBudget_AcceptsDocumentAtBudget()
        {
            // The array plus DefaultMaxNodes - 1 elements is exactly the default budget.
            var json = BuildZeroArray(JsonReader.DefaultMaxNodes - 1);

            var result = (List<object>)new JsonReader(json).Parse();
            Assert.AreEqual(JsonReader.DefaultMaxNodes - 1, result.Count);
        }

        [Test]
        public void Reader_NonPositiveBudget_Throws()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new JsonReader("0", 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new JsonReader("0", -1));
        }

        [Test]
        public void Serializer_ExposesBudgetNextToMaxInputBytes()
        {
            Assert.AreEqual(JsonReader.DefaultMaxNodes, LiteJsonSerializer.DefaultMaxNodes);
            Assert.AreEqual(LiteJsonSerializer.DefaultMaxNodes, LiteJsonSerializer.Instance.MaxNodes);
            Assert.AreEqual(LiteJsonSerializer.DefaultMaxNodes, new LiteJsonSerializer().MaxNodes);
            Assert.AreEqual(LiteJsonSerializer.DefaultMaxNodes, new LiteJsonSerializer(1024).MaxNodes);

            var custom = new LiteJsonSerializer(1024, 10);
            Assert.AreEqual(1024, custom.MaxInputBytes);
            Assert.AreEqual(10, custom.MaxNodes);

            Assert.Throws<ArgumentOutOfRangeException>(() => new LiteJsonSerializer(1024, 0));
        }

        [Test]
        public void Serializer_OverBudget_ThrowsSerializationExceptionWrappingParseError()
        {
            var serializer = new LiteJsonSerializer(LiteJsonSerializer.DefaultMaxInputBytes, maxNodes: 3);

            Assert.AreEqual(2, serializer.Deserialize<List<object>>("[1,2]").Count);

            var ex = Assert.Throws<JsonSerializationException>(() => serializer.Deserialize<List<object>>("[1,2,3]"));
            Assert.That(ex.InnerException, Is.InstanceOf<JsonParseException>());
            StringAssert.Contains("node count (3)", ex.Message);
        }

        [Test]
        public void DomBridge_InputSizedBudget_LoadsHeldInputWhole()
        {
            // Record/replay hands the bridge input it already holds (#1084): its byte count also
            // raises the node budget, so a document over the default budget still loads.
            JsonModuleRegistration.EnsureRegistered();
            var dom = ProjectJsonBridge.GetRequiredDom("LiteJsonNodeBudgetTests");
            var json = BuildZeroArray(JsonReader.DefaultMaxNodes);

            var result = (List<object>)dom.ParseDom(json, json.Length);
            Assert.AreEqual(JsonReader.DefaultMaxNodes, result.Count);

            Assert.Throws<JsonSerializationException>(() => dom.ParseDom(json, 0));
        }

        private static string BuildZeroArray(int elements)
        {
            var sb = new StringBuilder(elements * 2 + 2);
            sb.Append('[');
            for (int i = 0; i < elements; i++)
            {
                if (i > 0)
                    sb.Append(',');
                sb.Append('0');
            }

            sb.Append(']');
            return sb.ToString();
        }
    }
}
