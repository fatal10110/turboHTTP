using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Decimal reading (#394): a <see cref="decimal"/> target reads its number exactly instead of through
    /// <see cref="double"/>, and <see cref="LiteJsonSerializer.ReadFractionsAsDecimal"/> makes untyped results
    /// carry fractions as <see cref="decimal"/>. The default keeps fractions as <see cref="double"/>.
    /// </summary>
    public class LiteJsonDecimalTests
    {
        private static LiteJsonSerializer Lite => LiteJsonSerializer.Instance;

        private static readonly LiteJsonSerializer DecimalLite = new LiteJsonSerializer(
            LiteJsonSerializer.DefaultMaxInputBytes, LiteJsonSerializer.DefaultMaxNodes, readFractionsAsDecimal: true);

        private enum Color
        {
            Red,
            Green
        }

        [Test]
        public void DecimalTarget_ReadsFractionExactly()
        {
            Assert.AreEqual(12345678901234567.89m, Lite.Deserialize<decimal>("12345678901234567.89"));
            Assert.AreEqual(12345678901234567.89m, Lite.Deserialize<decimal?>("12345678901234567.89"));
            Assert.AreEqual(12345678901234567.89m, Lite.Deserialize("12345678901234567.89", typeof(decimal)));
            Assert.AreEqual(12345678901234567.89m, DecimalLite.Deserialize<decimal>("12345678901234567.89"));

            var bytes = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("12345678901234567.89"));
            Assert.AreEqual(12345678901234567.89m, Lite.Deserialize<decimal>(bytes));
        }

        [Test]
        public void DecimalTarget_RoundTripsWriterOutputExactly()
        {
            decimal[] values =
            {
                12345678901234567.89m,
                0.1m,
                -0.0000000000000000000000000001m,
                1234567890.1234567890123456789m,
                decimal.MaxValue,
                decimal.MinValue,
                0m
            };

            foreach (decimal value in values)
            {
                string json = Lite.Serialize(value);
                Assert.AreEqual(value, Lite.Deserialize<decimal>(json), json);
                Assert.AreEqual(value, DecimalLite.Deserialize<decimal>(json), json);
            }
        }

        [Test]
        public void DecimalTarget_ExponentIntegerAndOverflow()
        {
            Assert.AreEqual(1500m, Lite.Deserialize<decimal>("1.5e3"));
            Assert.AreEqual(2m, Lite.Deserialize<decimal>("2"));
            Assert.AreEqual(-0.25m, Lite.Deserialize<decimal>("-25E-2"));
            Assert.IsNull(Lite.Deserialize<decimal?>("null"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<decimal>("1e29"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<decimal>("\"1.5\""));
        }

        [Test]
        public void Default_UntypedFractions_StayDouble()
        {
            Assert.IsFalse(Lite.ReadFractionsAsDecimal);
            Assert.IsInstanceOf<double>(Lite.Deserialize<object>("12345678901234567.89"));
            Assert.IsInstanceOf<double>(Lite.Deserialize<object>("1.5e3"));

            var dict = Lite.Deserialize<Dictionary<string, object>>("{\"a\":0.1,\"b\":[2.5],\"c\":3}");
            Assert.IsInstanceOf<double>(dict["a"]);
            Assert.IsInstanceOf<double>(((List<object>)dict["b"])[0]);
            Assert.IsInstanceOf<long>(dict["c"]);
            Assert.IsInstanceOf<double>(new LiteJsonSerializer(1024, 16).Deserialize<object>("0.5"));
        }

        [Test]
        public void Option_UntypedFractions_AreDecimal()
        {
            Assert.IsTrue(DecimalLite.ReadFractionsAsDecimal);
            Assert.IsInstanceOf<decimal>(DecimalLite.Deserialize<object>("1.5e3"));
            Assert.IsInstanceOf<decimal>(DecimalLite.Deserialize<List<object>>("[0.5]")[0]);
            Assert.AreEqual(12345678901234567.89m, DecimalLite.Deserialize<object>("12345678901234567.89"));
            Assert.AreEqual(1500m, DecimalLite.Deserialize<object>("1.5e3"));

            var dict = DecimalLite.Deserialize<Dictionary<string, object>>(
                "{\"a\":0.1,\"b\":[2.5],\"c\":3,\"d\":18446744073709551615,\"e\":123456789012345678901234567}");
            Assert.AreEqual(0.1m, dict["a"]);
            Assert.AreEqual(2.5m, ((List<object>)dict["b"])[0]);
            Assert.IsInstanceOf<long>(dict["c"]);
            Assert.IsInstanceOf<ulong>(dict["d"]);
            Assert.AreEqual(123456789012345678901234567m, dict["e"]);
        }

        [Test]
        public void Option_NumbersDecimalCannotHold_FallBackToDouble()
        {
            Assert.AreEqual(1e300, DecimalLite.Deserialize<object>("1e300"));
            Assert.IsInstanceOf<double>(DecimalLite.Deserialize<object>("1e300"));
            Assert.AreEqual(1e-30, DecimalLite.Deserialize<object>("1e-30"));
            Assert.IsInstanceOf<double>(DecimalLite.Deserialize<object>("1e-30"));
            Assert.IsInstanceOf<decimal>(DecimalLite.Deserialize<object>("0.0"));
            Assert.AreEqual(0m, DecimalLite.Deserialize<object>("-0e5"));
        }

        [Test]
        public void Option_TypedTargets_ConvertFromDecimal()
        {
            Assert.AreEqual(1.5, DecimalLite.Deserialize<double>("1.5"));
            Assert.AreEqual(1.5f, DecimalLite.Deserialize<float>("1.5"));
            Assert.AreEqual(2, DecimalLite.Deserialize<int>("2.0"));
            Assert.AreEqual(100L, DecimalLite.Deserialize<long>("1e2"));
            Assert.AreEqual(ulong.MaxValue, DecimalLite.Deserialize<ulong>("18446744073709551615.0"));
            Assert.AreEqual(Color.Green, DecimalLite.Deserialize<Color>("1.0"));
            Assert.AreEqual(3, DecimalLite.Deserialize<int?>("3.00"));

            Assert.Throws<JsonSerializationException>(() => DecimalLite.Deserialize<int>("2.5"));
            Assert.Throws<JsonSerializationException>(() => DecimalLite.Deserialize<byte>("256.0"));
            Assert.Throws<JsonSerializationException>(() => DecimalLite.Deserialize<ulong>("-1.0"));
            Assert.Throws<JsonSerializationException>(() => DecimalLite.Deserialize<long>("9223372036854775808.0"));
            Assert.Throws<JsonSerializationException>(() => DecimalLite.Deserialize<Color>("1.5"));
            Assert.Throws<JsonSerializationException>(() => DecimalLite.Deserialize<string>("1.5"));
        }

        [Test]
        public void Option_DictionaryWithDecimal_RoundTrips()
        {
            var source = new Dictionary<string, object> { ["price"] = 19.99m, ["big"] = 12345678901234567.89m };

            var back = DecimalLite.Deserialize<Dictionary<string, object>>(DecimalLite.Serialize(source));

            Assert.AreEqual(19.99m, back["price"]);
            Assert.AreEqual(12345678901234567.89m, back["big"]);
        }

        [Test]
        public void Constructor_ValidatesLimits()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new LiteJsonSerializer(0, 1, true));
            Assert.Throws<ArgumentOutOfRangeException>(() => new LiteJsonSerializer(1, 0, true));
            var serializer = new LiteJsonSerializer(64, 8, true);
            Assert.AreEqual(64, serializer.MaxInputBytes);
            Assert.AreEqual(8, serializer.MaxNodes);
        }
    }
}
