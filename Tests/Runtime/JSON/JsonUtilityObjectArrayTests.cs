using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;
using TurboHTTP.JSON;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Top-level arrays of <c>[Serializable]</c> types read by the engine's UnityEngine.JsonUtility: every
    /// element equals the same text read on its own (#942). Engine code: host-editor runs only (the
    /// engine-free unit job skips files that name the engine; JsonUtilityArrayTests covers the rest there).
    /// </summary>
    [TestFixture]
    public class JsonUtilityObjectArrayTests
    {
        private static JsonUtilitySerializer Serializer => JsonUtilitySerializer.Instance;

        [Serializable]
        public class Owner
        {
            public string email;
        }

        [Serializable]
        public class Item
        {
            public int id;
            public long big;
            public float ratio;
            public double price;
            public bool active;
            public string name;
            public int[] scores;
            public List<string> tags;
            public Owner owner;
        }

        [Serializable]
        public struct Point
        {
            public int x;
            public int y;
        }

        private static readonly string[] Elements =
        {
            "{\"id\":1,\"big\":9223372036854775807,\"ratio\":0.1,\"price\":12.5,\"active\":true,\"name\":\"a\","
                + "\"scores\":[1,2,3],\"tags\":[\"x\",\"y\"],\"owner\":{\"email\":\"a@example.test\"}}",
            "{ \"id\" : 2 ,\r\n\t\"price\" : -2.5E-3 , \"scores\" : [ ] , \"tags\" : [ \"[\" , \"]}\" ] }",
            "{\"name\":\"\\\"\\\\\\/\\b\\f\\n\\r\\t\\u0041\\u20AC\\uD83D\\uDE00\",\"owner\":{\"email\":\"},{\"}}",
            "{\"name\":\"\u00E9\u20AC\uD83D\uDE00\",\"unknown\":{\"a\":[{\"b\":[]}]}}",
            "{}"
        };

        [Test]
        public void EveryElement_EqualsTheSameTextReadAlone()
        {
            string json = " [ " + string.Join(" , ", Elements) + ", null ] ";

            Item[] items = Serializer.Deserialize<Item[]>(json);
            Item[] fromBytes = Serializer.Deserialize<Item[]>(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)));

            Assert.AreEqual(Elements.Length + 1, items.Length);
            Assert.IsNull(items[Elements.Length]);
            for (int i = 0; i < Elements.Length; i++)
            {
                string alone = Serializer.Serialize(Serializer.Deserialize<Item>(Elements[i]));
                Assert.AreEqual(alone, Serializer.Serialize(items[i]), Elements[i]);
                Assert.AreEqual(alone, Serializer.Serialize(fromBytes[i]), Elements[i]);
            }
        }

        [Test]
        public void Fields_HaveTheValuesOfTheDocument()
        {
            Item[] items = Serializer.Deserialize<Item[]>("[" + string.Join(",", Elements) + "]");

            Assert.AreEqual(long.MaxValue, items[0].big);
            Assert.AreEqual(0.1f, items[0].ratio);
            Assert.AreEqual(12.5, items[0].price);
            Assert.IsTrue(items[0].active);
            Assert.AreEqual(new[] { 1, 2, 3 }, items[0].scores);
            Assert.AreEqual("a@example.test", items[0].owner.email);
            Assert.AreEqual(-2.5e-3, items[1].price);
            Assert.AreEqual(new[] { "[", "]}" }, items[1].tags);
            Assert.AreEqual("\"\\/\b\f\n\r\tA\u20AC\uD83D\uDE00", items[2].name);
            Assert.AreEqual("},{", items[2].owner.email);
            Assert.AreEqual("\u00E9\u20AC\uD83D\uDE00", items[3].name);
        }

        // The engine used to get each element rewritten by LiteJson (2 for 2.0, 1000 for 1e3) and now gets the
        // original text. This test holds the results of the rewritten text; a failure means that the engine
        // reads the original differently, so callers see a change (#942).
        [Test]
        public void IntegerFields_ReadFractionAndExponentForms()
        {
            Item[] items = Serializer.Deserialize<Item[]>(
                "[{\"id\":2.0,\"big\":1e3,\"scores\":[3.0,2E1,1.5e1]},{\"id\":1e3,\"big\":2.0}]");

            Assert.AreEqual(2, items[0].id);
            Assert.AreEqual(1000L, items[0].big);
            Assert.AreEqual(new[] { 3, 20, 15 }, items[0].scores);
            Assert.AreEqual(1000, items[1].id);
            Assert.AreEqual(2L, items[1].big);
        }

        // JsonUtility decides which value of a repeated name is kept (RFC 8259 section 4 leaves it open), and an
        // array element must not differ from the same object read alone (#1904). The one literal is the value
        // that the host run of 2026-12-25 recorded on every target; the rewritten text of 1.1.1 gave 2.
        [Test]
        public void RepeatedNames_ReadLikeTheSameObjectAlone()
        {
            const string repeated =
                "{\"id\":1,\"name\":\"first\",\"scores\":[1,2],\"owner\":{\"email\":\"first\"},"
                + "\"id\":2,\"name\":\"last\",\"scores\":[3],\"owner\":{\"email\":\"last\"}}";
            string json = "[" + repeated + "]";

            Item alone = Serializer.Deserialize<Item>(repeated);
            Item element = Serializer.Deserialize<Item[]>(json)[0];
            Item fromBytes = Serializer.Deserialize<Item[]>(
                new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)))[0];

            string expected = Serializer.Serialize(alone);
            Assert.AreEqual(expected, Serializer.Serialize(element));
            Assert.AreEqual(expected, Serializer.Serialize(fromBytes));
            Assert.AreEqual(1, element.id);
        }

        [Test]
        public void Structs_NullableStructs_AndJaggedArrays()
        {
            Point[] points = Serializer.Deserialize<Point[]>("[{\"x\":1,\"y\":2},{\"x\":3}]");
            Assert.AreEqual(new[] { 1, 3 }, points.Select(p => p.x));

            Point?[] optional = Serializer.Deserialize<Point?[]>("[null,{\"y\":4}]");
            Assert.IsNull(optional[0]);
            Assert.AreEqual(4, optional[1].Value.y);

            Point[][] jagged = Serializer.Deserialize<Point[][]>("[[{\"x\":1},{\"x\":2}],null,[],[{\"x\":3}]]");
            Assert.AreEqual(new[] { 1, 2 }, jagged[0].Select(p => p.x));
            Assert.IsNull(jagged[1]);
            Assert.IsEmpty(jagged[2]);
            Assert.AreEqual(3, jagged[3][0].x);
        }

        [Test]
        public void ElementThatIsNotAnObject_Throws()
        {
            Assert.Throws<JsonSerializationException>(() => Serializer.Deserialize<Item[]>("[{\"id\":1},[2]]"));
        }
    }
}
