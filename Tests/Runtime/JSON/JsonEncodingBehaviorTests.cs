using System;
using System.Buffers;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// The UTF-8 results the JSON helpers must keep however they encode and decode (#1043, #1044): invalid
    /// UTF-8 and lone surrogates become U+FFFD, a byte order mark is neither added nor removed.
    /// </summary>
    [TestFixture]
    public sealed class JsonEncodingBehaviorTests
    {
        private static LiteJsonSerializer Lite => LiteJsonSerializer.Instance;

        [TestCase("", "")]
        [TestCase("{\"a\":1}", "7B-22-61-22-3A-31-7D")]
        [TestCase("\"\u00E9\u20AC\uD83D\uDE00\"", "22-C3-A9-E2-82-AC-F0-9F-98-80-22")]
        [TestCase("\uFEFF{}", "EF-BB-BF-7B-7D")]
        public void WithJsonBody_String_SendsUtf8(string json, string expectedHex)
        {
            Assert.AreEqual(expectedHex, BitConverter.ToString(BodyOf(r => r.WithJsonBody(json))));
        }

        // Built from code units: a lone surrogate does not survive in a test-case name or attribute blob.
        [TestCase(new[] { 0x22, 0xD83D, 0x22 }, "22-EF-BF-BD-22")]
        [TestCase(new[] { 0x22, 0xDE00, 0x22 }, "22-EF-BF-BD-22")]
        [TestCase(new[] { 0x22, 0xDE00, 0xD83D, 0x22 }, "22-EF-BF-BD-EF-BF-BD-22")]
        [TestCase(new[] { 0x61, 0xD83D }, "61-EF-BF-BD")]
        public void LoneSurrogates_AreSentAsReplacementCharacters(int[] codeUnits, string expectedHex)
        {
            var text = new string(Array.ConvertAll(codeUnits, unit => (char)unit));

            Assert.AreEqual(expectedHex, BitConverter.ToString(BodyOf(r => r.WithJsonBody(text))));

            // The serializers send exactly what the string path produces, encoded as UTF-8.
            var expected = Encoding.UTF8.GetBytes(Lite.Serialize(text));
            Assert.AreEqual(expected, BodyOf(r => r.WithJsonBody(text, Lite)));
            Assert.AreEqual(expected, BodyOf(r => r.WithJsonBody(text, JsonUtilitySerializer.Instance)));
        }

        [TestCase(new byte[] { 0xFF }, Description = "never valid")]
        [TestCase(new byte[] { 0x80 }, Description = "stray continuation byte")]
        [TestCase(new byte[] { 0xC0, 0x80 }, Description = "overlong NUL")]
        [TestCase(new byte[] { 0xE2, 0x82 }, Description = "truncated sequence")]
        [TestCase(new byte[] { 0xED, 0xA0, 0x80 }, Description = "encoded surrogate")]
        [TestCase(new byte[] { 0xF4, 0x90, 0x80, 0x80 }, Description = "above U+10FFFF")]
        public void Deserialize_InvalidUtf8_IsReplacedLikeTheArrayOverload(byte[] invalid)
        {
            var json = new byte[invalid.Length + 4];
            json[0] = (byte)'"';
            json[1] = (byte)'a';
            Array.Copy(invalid, 0, json, 2, invalid.Length);
            json[json.Length - 2] = (byte)'b';
            json[json.Length - 1] = (byte)'"';

            // The number of U+FFFD per sequence depends on the runtime, so the array overload is the oracle.
            var expected = Encoding.UTF8.GetString(json, 1, json.Length - 2);
            StringAssert.Contains("\uFFFD", expected);

            Assert.AreEqual(expected, Lite.Deserialize<string>(new ReadOnlySequence<byte>(json)));
            for (var split = 1; split < json.Length; split++)
                Assert.AreEqual(expected, Lite.Deserialize<string>(TwoSegments(json, split)), $"split at {split}");
        }

        [Test]
        public void Deserialize_SliceOfALargerArray_ReadsOnlyTheSlice()
        {
            var bytes = Encoding.UTF8.GetBytes("xx\"\u20AC\"yy");
            Assert.AreEqual("\u20AC", Lite.Deserialize<string>(new ReadOnlySequence<byte>(bytes, 2, bytes.Length - 4)));
        }

        [Test]
        public void Deserialize_ByteOrderMark_IsIgnoredOnceAndIsNotAnEmptyBody()
        {
            Assert.AreEqual("a", Lite.Deserialize<string>(Bytes(0xEF, 0xBB, 0xBF, 0x22, 0x61, 0x22)));
            Assert.Throws<JsonSerializationException>(
                () => Lite.Deserialize<string>(Bytes(0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, 0x22, 0x61, 0x22)));

            var bomOnly = Assert.Throws<JsonSerializationException>(
                () => Lite.Deserialize<string>(Bytes(0xEF, 0xBB, 0xBF)));
            StringAssert.StartsWith("JSON parse error", bomOnly.Message);

            var empty = Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<string>(Bytes()));
            StringAssert.Contains("null or empty", empty.Message);
        }

        private static ReadOnlySequence<byte> Bytes(params byte[] bytes) => new ReadOnlySequence<byte>(bytes);

        private static byte[] BodyOf(Func<UHttpRequest, UHttpRequest> withBody)
        {
            using var request = withBody(new UHttpRequest(HttpMethod.POST, new Uri("https://a.test/json")));
            Assert.IsTrue(request.TryGetBufferedContent(out var body));
            return body.ToArray();
        }

        private static ReadOnlySequence<byte> TwoSegments(byte[] bytes, int split)
        {
            var first = new Segment(bytes.AsMemory(0, split));
            var last = first.Append(bytes.AsMemory(split));
            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        private sealed class Segment : ReadOnlySequenceSegment<byte>
        {
            internal Segment(ReadOnlyMemory<byte> memory)
            {
                Memory = memory;
            }

            internal Segment Append(ReadOnlyMemory<byte> memory)
            {
                var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
                Next = next;
                return next;
            }
        }
    }
}
