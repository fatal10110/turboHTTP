using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Number range and error-message bounds of the LiteJson reader: integers outside the 64-bit
    /// range become <see cref="double"/> instead of rejecting the document (#1040), a magnitude beyond
    /// <see cref="double.MaxValue"/> is a targeted <see cref="JsonParseException"/>, and number errors
    /// quote at most 32 characters of the token (#1041).
    /// </summary>
    public class LiteJsonNumberTests
    {
        private static LiteJsonSerializer Lite => LiteJsonSerializer.Instance;

        private static object Parse(string json) => new JsonReader(json).Parse();

        [Test]
        public void Integers_InsideSigned64BitRange_StayExactLong()
        {
            Assert.That(Parse("9223372036854775807"), Is.TypeOf<long>().And.EqualTo(long.MaxValue));
            Assert.That(Parse("-9223372036854775808"), Is.TypeOf<long>().And.EqualTo(long.MinValue));
        }

        [Test]
        public void Integers_AboveLongMax_StayExactUlong()
        {
            Assert.That(Parse("9223372036854775808"), Is.TypeOf<ulong>().And.EqualTo(9223372036854775808UL));
            Assert.That(Parse("18446744073709551615"), Is.TypeOf<ulong>().And.EqualTo(ulong.MaxValue));
        }

        [TestCase("1000000000000000000000", 1e21)]
        [TestCase("18446744073709551616", 18446744073709551616.0)]
        [TestCase("-9223372036854775809", -9223372036854775809.0)]
        [TestCase("-1000000000000000000000", -1e21)]
        public void Integers_Outside64BitRange_ParseAsDouble(string json, double expected)
        {
            object value = Parse(json);
            Assert.That(value, Is.TypeOf<double>());
            Assert.That((double)value, Is.EqualTo(expected));
        }

        [Test]
        public void HugeInteger_DoesNotRejectUnrelatedMembers()
        {
            var result = Lite.Deserialize<Dictionary<string, object>>(
                "{\"id\":7,\"balanceWei\":1000000000000000000000}");

            Assert.That(result["id"], Is.EqualTo(7L));
            Assert.That(result["balanceWei"], Is.TypeOf<double>().And.EqualTo(1e21));
        }

        [Test]
        public void HugeInteger_IntoInt64Target_IsSerializationError()
        {
            Assert.That(() => Lite.Deserialize<long>("1000000000000000000000"),
                Throws.InstanceOf<JsonSerializationException>());
        }

        [TestCase("1e400")]
        [TestCase("-1e400")]
        [TestCase("1.5E+309")]
        public void ExponentBeyondDoubleRange_IsTargetedParseError(string json)
        {
            var ex = Assert.Throws<JsonParseException>(() => Parse("[1," + json + "]"));
            Assert.That(ex.Message, Does.Contain("out of double range"));
            Assert.That(ex.Message, Does.Contain("position 3"));
            Assert.That(ex.Message, Does.Contain("length " + json.Length));
            Assert.That(ex.Message, Does.Contain("'" + json + "'"));
        }

        [Test]
        public void IntegerBeyondDoubleRange_IsTargetedParseError()
        {
            string digits = "1" + new string('0', 400);
            var ex = Assert.Throws<JsonParseException>(() => Parse(digits));
            Assert.That(ex.Message, Does.Contain("out of double range"));
        }

        [Test]
        public void ExponentBelowDoubleRange_RoundsToZero()
        {
            Assert.That(Parse("1e-400"), Is.TypeOf<double>().And.EqualTo(0.0));
        }

        [Test]
        public void ExponentBeyondDoubleRange_ThroughSerializer_IsSerializationError()
        {
            var ex = Assert.Throws<JsonSerializationException>(
                () => Lite.Deserialize<Dictionary<string, object>>("{\"id\":7,\"x\":1e400}"));
            Assert.That(ex.InnerException, Is.TypeOf<JsonParseException>());
        }

        [Test]
        public void HugeNumberToken_ErrorMessage_QuotesBoundedPrefix()
        {
            const int tokenLength = 100000;
            string token = new string('9', tokenLength - 4) + "e999";
            string json = "{\"a\":" + token + "}";

            var parseError = Assert.Throws<JsonParseException>(() => Parse(json));
            Assert.That(parseError.Message, Does.Contain("position 5"));
            Assert.That(parseError.Message, Does.Contain("length " + tokenLength));
            Assert.That(parseError.Message, Does.Contain("'" + new string('9', 32) + "...'"));
            Assert.That(parseError.Message, Does.Not.Contain(new string('9', 33)));
            Assert.That(parseError.Message.Length, Is.LessThanOrEqualTo(128));

            var wrapped = Assert.Throws<JsonSerializationException>(
                () => Lite.Deserialize<Dictionary<string, object>>(json));
            Assert.That(wrapped.Message.Length, Is.LessThanOrEqualTo(160));
            Assert.That(wrapped.Message, Does.Not.Contain(new string('9', 33)));
        }

        [Test]
        public void HugeIntegerToken_ErrorMessage_QuotesBoundedPrefix()
        {
            string token = new string('7', 50000);
            var ex = Assert.Throws<JsonParseException>(() => Parse(token));
            Assert.That(ex.Message, Does.Contain("length 50000"));
            Assert.That(ex.Message.Length, Is.LessThanOrEqualTo(128));
        }
    }
}
