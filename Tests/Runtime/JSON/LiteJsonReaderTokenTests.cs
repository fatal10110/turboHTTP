using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Results of the string and number paths that read their token in place (#1039): the runs between
    /// escapes, the token's exact bounds inside a document, and the type of each number.
    /// </summary>
    public class LiteJsonReaderTokenTests
    {
        private static readonly string Plain = new string('p', 1000);

        [Test]
        public void String_EscapeAfterLongPlainPrefix_KeepsEveryRun()
        {
            Assert.AreEqual(Plain + "\n", Parse("\"" + Plain + "\\n\""));
            Assert.AreEqual(Plain + "\n" + Plain, Parse("\"" + Plain + "\\n" + Plain + "\""));
            Assert.AreEqual(Plain + "\u00E9" + Plain, Parse("\"" + Plain + "\\u00e9" + Plain + "\""));
            Assert.AreEqual(Plain + "\uD83D\uDE00" + Plain, Parse("\"" + Plain + "\\uD83D\\uDE00" + Plain + "\""));
        }

        [TestCase("\"\\n\"", "\n")]
        [TestCase("\"\\nab\"", "\nab")]
        [TestCase("\"ab\\n\"", "ab\n")]
        [TestCase("\"\\n\\t\\\\\\\"\"", "\n\t\\\"")]
        [TestCase("\"a\\nb\\tc\"", "a\nb\tc")]
        [TestCase("\"\\u0041b\\/\"", "Ab/")]
        public void String_EscapePositions_KeepEveryRun(string json, string expected)
        {
            Assert.AreEqual(expected, Parse(json));
        }

        [Test]
        public void String_AfterEscapedString_HoldsOnlyItsOwnText()
        {
            var result = (Dictionary<string, object>)Parse(
                "{\"k\\n1\":\"v\\t1\",\"plain\":\"text\",\"\":\"\",\"k\\n2\":\"\\r\"}");

            Assert.AreEqual(4, result.Count);
            Assert.AreEqual("v\t1", result["k\n1"]);
            Assert.AreEqual("text", result["plain"]);
            Assert.AreEqual("", result[""]);
            Assert.AreEqual("\r", result["k\n2"]);
        }

        [TestCase("\"ab\u0001\"", "Unescaped control character U+0001 in string at position 3")]
        [TestCase("\"a\\nb\u001F\"", "Unescaped control character U+001F in string at position 5")]
        [TestCase("\"abc", "Unterminated string")]
        [TestCase("\"a\\nbc", "Unterminated string")]
        [TestCase("\"abc\\", "Unterminated string escape")]
        [TestCase("\"abc\\x\"", "Invalid escape sequence '\\x'")]
        public void String_Malformed_ReportsTheSameError(string json, string message)
        {
            var error = Assert.Throws<JsonParseException>(() => Parse(json));
            Assert.AreEqual(message, error.Message);
        }

        [Test]
        public void Number_InsideDocument_ReadsOnlyItsOwnToken()
        {
            var expected = new object[]
            {
                1L, -2L, 0L, 0L, long.MaxValue, long.MinValue, 9223372036854775808UL, ulong.MaxValue,
                18446744073709551616d, -9223372036854775809d, 1.5d, 1200d, 0d
            };

            var actual = (List<object>)Parse(
                "[1,-2,0,-0 ,9223372036854775807,-9223372036854775808,9223372036854775808," +
                "18446744073709551615,18446744073709551616,-9223372036854775809,1.5\n,12E+2,1e-400]");

            Assert.AreEqual(expected.Length, actual.Count);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual(expected[i].GetType(), actual[i].GetType(), $"type of element {i}");
                Assert.AreEqual(expected[i], actual[i], $"element {i}");
            }
        }

        private static object Parse(string json) => new JsonReader(json).Parse();
    }
}
