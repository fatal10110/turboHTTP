using System;
using System.Buffers;
using System.Text;
using NUnit.Framework;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// <see cref="JsonUtilitySerializer"/> with the engine's UnityEngine.JsonUtility doing the parsing and
    /// writing (#941): a body that starts with a UTF-8 BOM parses like the same body without one, and a
    /// non-finite float never leaves as text that is not JSON. Engine code: host-editor runs only (the
    /// engine-free unit job skips files that name the engine).
    /// </summary>
    public class JsonUtilitySerializerHardeningTests
    {
        private static JsonUtilitySerializer Serializer => JsonUtilitySerializer.Instance;

        [Serializable]
        public class Reading
        {
            public float value;
            public string name;
        }

        [Serializable]
        public class Precise
        {
            public double value;
        }

        [Test]
        public void BomPrefixedString_ParsesLikeTheBodyWithout()
        {
            var reading = Serializer.Deserialize<Reading>("\uFEFF{\"value\":1.5,\"name\":\"a\"}");

            Assert.AreEqual(1.5f, reading.value);
            Assert.AreEqual("a", reading.name);
        }

        [Test]
        public void BomPrefixedBytes_ParseLikeTheBodyWithout()
        {
            byte[] bytes = Encoding.UTF8.GetBytes("\uFEFF{\"value\":2.5,\"name\":\"b\"}");

            var reading = Serializer.Deserialize<Reading>(new ReadOnlySequence<byte>(bytes));

            Assert.AreEqual(2.5f, reading.value);
            Assert.AreEqual("b", reading.name);
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [TestCase(float.NegativeInfinity)]
        public void NonFiniteFloat_IsRejectedOrWrittenAsJson(float value)
        {
            AssertRejectedOrJson(() => Serializer.Serialize(new Reading { value = value, name = "x" }));
        }

        [TestCase(double.NaN)]
        [TestCase(double.PositiveInfinity)]
        public void NonFiniteDouble_IsRejectedOrWrittenAsJson(double value)
        {
            AssertRejectedOrJson(() => Serializer.Serialize(new Precise { value = value }));
        }

        [Test]
        public void FiniteValues_WithWordsInStrings_StillSerialize()
        {
            string json = Serializer.Serialize(new Reading { value = 1.5e-3f, name = "NaN Infinity" });

            Assert.DoesNotThrow(() => LiteJsonSerializer.Instance.Deserialize<object>(json), json);
            Assert.AreEqual("NaN Infinity", Serializer.Deserialize<Reading>(json).name);
        }

        private static void AssertRejectedOrJson(Func<string> serialize)
        {
            string json;
            try
            {
                json = serialize();
            }
            catch (JsonSerializationException)
            {
                return;
            }

            Assert.DoesNotThrow(() => LiteJsonSerializer.Instance.Deserialize<object>(json), json);
        }
    }
}
