using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Type-support symmetry of <see cref="LiteJsonSerializer"/> (#1045): enums read from the number
    /// the writer emits, char from a one-character string, Uri is written as its original string, and a
    /// fractional number never truncates into an integer target.
    /// </summary>
    public class LiteJsonTypeSupportTests
    {
        private static LiteJsonSerializer Lite => LiteJsonSerializer.Instance;

        private enum Color
        {
            Red,
            Green,
            Blue
        }

        private enum Small : byte
        {
            Zero,
            One
        }

        private enum Huge : ulong
        {
            Max = ulong.MaxValue
        }

        private enum Negative : long
        {
            Min = long.MinValue
        }

        [Test]
        public void Enum_ReadFromNumber()
        {
            Assert.AreEqual(Color.Blue, Lite.Deserialize<Color>("2"));
            Assert.AreEqual(Small.One, Lite.Deserialize<Small>("1"));
            Assert.AreEqual(Color.Green, Lite.Deserialize<Color>("1.0"));
        }

        [Test]
        public void Enum_RoundTrips_IncludingFullUnderlyingRange()
        {
            Assert.AreEqual(Color.Green, Lite.Deserialize<Color>(Lite.Serialize(Color.Green)));
            Assert.AreEqual(Huge.Max, Lite.Deserialize<Huge>(Lite.Serialize(Huge.Max)));
            Assert.AreEqual(Negative.Min, Lite.Deserialize<Negative>(Lite.Serialize(Negative.Min)));
        }

        [Test]
        public void Enum_UndefinedValueOfUnderlyingType_IsKept()
        {
            Assert.AreEqual((Color)42, Lite.Deserialize<Color>("42"));
        }

        [Test]
        public void Enum_Nullable()
        {
            Assert.AreEqual(Color.Blue, Lite.Deserialize<Color?>("2"));
            Assert.IsNull(Lite.Deserialize<Color?>("null"));
        }

        [Test]
        public void Enum_OutOfUnderlyingRange_Fraction_OrName_Throws()
        {
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Small>("256"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Small>("-1"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Color>("1.5"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Color>("\"Blue\""));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Color>("true"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Color>("null"));
        }

        [Test]
        public void Char_ReadFromOneCharacterString_AndRoundTrips()
        {
            Assert.AreEqual('x', Lite.Deserialize<char>("\"x\""));
            Assert.AreEqual('"', Lite.Deserialize<char>("\"\\\"\""));
            Assert.AreEqual('\u00e9', Lite.Deserialize<char>(Lite.Serialize('\u00e9')));
            Assert.AreEqual('q', Lite.Deserialize<char?>("\"q\""));
        }

        [Test]
        public void Char_WrongLengthOrNumber_Throws()
        {
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<char>("\"\""));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<char>("\"ab\""));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<char>("65"));
        }

        [Test]
        public void Uri_WrittenAsOriginalString_AndRoundTrips()
        {
            var uri = new Uri("https://example.test/path?q=1");

            var json = Lite.Serialize(uri);

            Assert.AreEqual("\"https://example.test/path?q=1\"", json);
            Assert.AreEqual(uri, Lite.Deserialize<Uri>(json));
        }

        [Test]
        public void Uri_RelativeAndNested_AreWritten()
        {
            Assert.AreEqual("\"/relative/path\"", Lite.Serialize(new Uri("/relative/path", UriKind.Relative)));

            var json = Lite.Serialize(new Dictionary<string, object> { ["u"] = new Uri("https://example.test/") });
            Assert.AreEqual("{\"u\":\"https://example.test/\"}", json);
        }

        [TestCase("1.9")]
        [TestCase("-0.5")]
        [TestCase("1e-1")]
        [TestCase("2.5e0")]
        public void FractionalNumber_ForIntegerTarget_Throws(string json)
        {
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<int>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<long>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<short>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<sbyte>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<int?>(json));
        }

        [TestCase("1.9")]
        [TestCase("0.5")]
        public void FractionalNumber_ForUnsignedIntegerTarget_Throws(string json)
        {
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<byte>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<ushort>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<uint>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<ulong>(json));
        }

        [Test]
        public void IntegralNumberWithFractionOrExponent_ForIntegerTarget_IsAccepted()
        {
            Assert.AreEqual(2, Lite.Deserialize<int>("2.0"));
            Assert.AreEqual(100L, Lite.Deserialize<long>("1e2"));
            Assert.AreEqual((byte)7, Lite.Deserialize<byte>("7.000"));
            Assert.AreEqual(0, Lite.Deserialize<int>("-0.0"));
        }

        [Test]
        public void FractionalNumber_ForFloatingTargets_IsUnchanged()
        {
            Assert.AreEqual(1.9d, Lite.Deserialize<double>("1.9"));
            Assert.AreEqual(1.9f, Lite.Deserialize<float>("1.9"));
            Assert.AreEqual(1.9m, Lite.Deserialize<decimal>("1.9"));
        }
    }
}
