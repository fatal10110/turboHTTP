using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #578: <c>GetBodyAsString</c> on a body held in several segments returns the text, or throws the exception,
    /// that decoding the same bytes in one piece gives, wherever the segments are cut.
    /// </summary>
    [TestFixture]
    public class UHttpResponseSegmentedBodyStringTests
    {
        private const string MixedText = "a\u00E9\u20AC\U0001F600z";

        private static IEnumerable<TestCaseData> Encodings()
        {
            yield return Case("utf-8", Encoding.UTF8);
            yield return Case("utf-8 no BOM", new UTF8Encoding(false));
            yield return Case("utf-8 strict", new UTF8Encoding(false, true));
            yield return Case("utf-8 '?' replacement", WithReplacement("?"));
            yield return Case("utf-8 empty replacement", WithReplacement(string.Empty));
            yield return Case("utf-8 long replacement", WithReplacement(new string('#', 5000)));
            yield return Case("utf-16", Encoding.Unicode);
            yield return Case("utf-16BE", Encoding.BigEndianUnicode);
            yield return Case("utf-16 strict", new UnicodeEncoding(false, false, true));
            yield return Case("utf-32", Encoding.UTF32);
            yield return Case("us-ascii", Encoding.ASCII);
#pragma warning disable SYSLIB0001 // UTF-7 is obsolete, but a caller can still pass it
            yield return Case("utf-7", new UTF7Encoding());
#pragma warning restore SYSLIB0001
            yield return Case("runtime iso-8859-1", Encoding.GetEncoding(28591));
            yield return Case("iso-8859-1", FromCharset("iso-8859-1"));
            yield return Case("windows-1252", FromCharset("windows-1252"));
            yield return Case("caller encoding without a decoder", new PairEncoding());
        }

        [TestCaseSource(nameof(Encodings))]
        public void EveryPairOfCuts_MatchesDecodingInOnePiece(Encoding encoding)
        {
            foreach (var bytes in Payloads(encoding))
            {
                for (var first = 0; first <= bytes.Length; first++)
                {
                    for (var second = first; second <= bytes.Length; second++)
                        AssertSameAsOnePiece(encoding, bytes, first, second);
                }
            }
        }

        [TestCaseSource(nameof(Encodings))]
        public void RandomBytesAndCuts_MatchDecodingInOnePiece(Encoding encoding)
        {
            // Lead and continuation bytes, surrogate halves and BOM bytes come up far more often than in uniform noise.
            var alphabet = new byte[]
            {
                0x00, 0x2B, 0x2D, 0x41, 0x7F, 0x80, 0x82, 0x9F, 0xA0, 0xAC, 0xBB, 0xBF, 0xC0, 0xC3, 0xD8, 0xDC, 0xDF, 0xE0, 0xE2,
                0xED, 0xEF, 0xF0, 0xF4, 0xF5, 0xFE, 0xFF
            };
            var random = new Random(578);
            for (var round = 0; round < 500; round++)
            {
                var bytes = new byte[random.Next(2, 40)];
                for (var i = 0; i < bytes.Length; i++)
                    bytes[i] = alphabet[random.Next(alphabet.Length)];

                var cuts = new int[random.Next(1, 8)];
                for (var i = 0; i < cuts.Length; i++)
                    cuts[i] = random.Next(bytes.Length + 1);
                Array.Sort(cuts);
                AssertSameAsOnePiece(encoding, bytes, cuts);
            }
        }

        [TestCaseSource(nameof(Encodings))]
        public void BodyOfSeveralPooledSegments_MatchesDecodingInOnePiece(Encoding encoding)
        {
            var text = new StringBuilder();
            while (text.Length < 40000)
                text.Append(MixedText);
            // One byte more than whole characters: the odd length moves every cut off the character boundaries.
            var characters = encoding.GetBytes(text.ToString());
            var bytes = new byte[characters.Length + 1];
            characters.CopyTo(bytes, 1);

            AssertSameAsOnePiece(encoding, bytes, 16384, 32768, 32769, 40001);
        }

        [Test]
        public void Utf8CharacterSplitAcrossThreeSegments_IsOneCharacter()
        {
            // U+20AC is E2 82 AC: one byte in each segment.
            using var response = Create(Encoding.UTF8.GetBytes("a\u20ACz"), 2, 3);

            Assert.IsFalse(response.Body.IsSingleSegment);
            Assert.AreEqual("a\u20ACz", response.GetBodyAsString());
            Assert.AreEqual("a\u20ACz", response.GetBodyAsString(Encoding.UTF8));
        }

        [Test]
        public void ByteOrderMark_StaysInTheText()
        {
            using var split = Create(new byte[] { 0xEF, 0xBB, 0xBF, 0x61 }, 1, 2);
            using var markOnly = Create(new byte[] { 0xEF, 0xBB, 0xBF }, 1);
            using var utf16 = Create(new byte[] { 0xFF, 0xFE, 0x61, 0x00 }, 1, 3);

            Assert.AreEqual("\uFEFFa", split.GetBodyAsString());
            Assert.AreEqual("\uFEFFa", split.GetBodyAsString(Encoding.UTF8));
            Assert.AreEqual("\uFEFF", markOnly.GetBodyAsString());
            Assert.AreEqual("\uFEFFa", utf16.GetBodyAsString(Encoding.Unicode));
        }

        [Test]
        public void InvalidBytes_BecomeReplacementCharacters()
        {
            using var inside = Create(new byte[] { 0x61, 0xFF, 0x62 }, 1, 2);
            using var truncated = Create(new byte[] { 0x61, 0x62, 0xC3 }, 1, 2);

            Assert.AreEqual("a\uFFFDb", inside.GetBodyAsString());
            Assert.AreEqual("ab\uFFFD", truncated.GetBodyAsString());
        }

        [Test]
        public void ThrowingFallback_ReportsTheIndexInTheBody()
        {
            var strict = new UTF8Encoding(false, true);
            var bytes = new byte[] { 0x61, 0x62, 0x63, 0xFF, 0x64 };
            var held = RentedNotReturned();
            using var response = Create(bytes, 2, 4);

            var expected = Assert.Throws<DecoderFallbackException>(() => strict.GetString(bytes));
            var actual = Assert.Throws<DecoderFallbackException>(() => response.GetBodyAsString(strict));

            Assert.AreEqual(expected.Index, actual.Index);
            Assert.AreEqual(expected.Message, actual.Message);
            CollectionAssert.AreEqual(expected.BytesUnknown, actual.BytesUnknown);
            Assert.AreEqual(held, RentedNotReturned(), "pooled buffer returned on failure");
        }

        [Test]
        public void BufferAbandonedElsewhereDuringADecode_DoesNotFailTheDecode()
        {
            // What the finalizer of a dropped response does, at a point where the test can rely on it (#1910).
            var encoding = new AbandoningEncoding(ByteArrayPool.Rent(16));

            AssertSameAsOnePiece(encoding, Encoding.UTF8.GetBytes(MixedText), 2);

            Assert.IsTrue(encoding.Abandoned);
        }

        private static void AssertSameAsOnePiece(Encoding encoding, byte[] bytes, params int[] cuts)
        {
            var held = RentedNotReturned();
            using var response = Create(bytes, cuts);

            var expected = Outcome(() => encoding.GetString(bytes, 0, bytes.Length));
            var actual = Outcome(() => response.GetBodyAsString(encoding));
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                Assert.AreEqual(
                    expected,
                    actual,
                    BitConverter.ToString(bytes, 0, Math.Min(bytes.Length, 64)) + " cut at " + string.Join(",", cuts));
            }

            if (encoding == Encoding.UTF8)
                Assert.IsTrue(string.Equals(expected, response.GetBodyAsString(), StringComparison.Ordinal), "parameterless overload");
            Assert.AreEqual(held, RentedNotReturned(), "pooled buffers returned");
        }

        // The pool is shared. Its ActiveCount also subtracts abandoned arrays, and a finalizer abandons those of a
        // response an earlier test dropped (#582) whenever the GC gets to it, during a decode here too (#1910). A decode
        // only rents and returns, so those two counts are the ones it can change.
        private static long RentedNotReturned()
        {
            var pool = ByteArrayPool.GetDiagnostics();
            return pool.RentCount - pool.ReturnCount;
        }

        private static string Outcome(Func<string> decode)
        {
            try
            {
                return decode();
            }
            catch (DecoderFallbackException ex)
            {
                return "threw at " + ex.Index + ": " + ex.Message;
            }
        }

        private static IEnumerable<byte[]> Payloads(Encoding encoding)
        {
            var text = encoding.GetBytes(MixedText);
            yield return text;

            var truncated = new byte[text.Length - 1];
            Array.Copy(text, truncated, truncated.Length);
            yield return truncated;

            // UTF-8 BOM, then an overlong form, a lone continuation, a surrogate, a cut-off and an out-of-range lead byte.
            yield return new byte[]
            {
                0xEF, 0xBB, 0xBF, 0x61, 0xC0, 0xAF, 0x80, 0xED, 0xA0, 0x80, 0xF0, 0x9F, 0x98, 0x62, 0xF5, 0x80, 0xE2, 0x82
            };

            // UTF-16LE BOM, a lone low surrogate, a lone high surrogate before a letter, and a high surrogate at the end.
            yield return new byte[] { 0xFF, 0xFE, 0x00, 0xDC, 0x3D, 0xD8, 0x61, 0x00, 0x3D, 0xD8 };
        }

        private static TestCaseData Case(string name, Encoding encoding) =>
            new TestCaseData(encoding).SetName("{m}(" + name + ")");

        private static Encoding WithReplacement(string replacement) =>
            Encoding.GetEncoding("utf-8", EncoderFallback.ReplacementFallback, new DecoderReplacementFallback(replacement));

        private static Encoding FromCharset(string charset)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "text/plain; charset=" + charset);
            using var response = new UHttpResponse(
                HttpStatusCode.OK,
                headers,
                ReadOnlyMemory<byte>.Empty,
                TimeSpan.Zero,
                new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/")));
            return response.GetCharsetEncoding();
        }

        private static UHttpResponse Create(byte[] body, params int[] cuts) =>
            new UHttpResponse(
                HttpStatusCode.OK,
                new HttpHeaders(),
                SegmentedBody.Cut(body, cuts),
                null,
                TimeSpan.Zero,
                new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/")));

        /// <summary>Abandons <c>other</c>, an array the decode never held, on the first whole-array decode.</summary>
        private sealed class AbandoningEncoding : UTF8Encoding
        {
            private byte[] _other;

            internal AbandoningEncoding(byte[] other) => _other = other;

            internal bool Abandoned => _other == null;

            public override string GetString(byte[] bytes, int index, int count)
            {
                ByteArrayPool.Abandon(_other);
                _other = null;
                return base.GetString(bytes, index, count);
            }
        }

        /// <summary>
        /// Two bytes per character and no <c>GetDecoder</c> override, so the base decoder drops the half character at
        /// the end of a chunk.
        /// </summary>
        private sealed class PairEncoding : Encoding
        {
            public override int GetByteCount(char[] chars, int index, int count) => count * 2;

            public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
            {
                for (var i = 0; i < charCount; i++)
                {
                    bytes[byteIndex + 2 * i] = (byte)(chars[charIndex + i] >> 8);
                    bytes[byteIndex + 2 * i + 1] = (byte)chars[charIndex + i];
                }

                return charCount * 2;
            }

            public override int GetCharCount(byte[] bytes, int index, int count) => count / 2;

            public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
            {
                for (var i = 0; i < byteCount / 2; i++)
                    chars[charIndex + i] = (char)((bytes[byteIndex + 2 * i] << 8) | bytes[byteIndex + 2 * i + 1]);
                return byteCount / 2;
            }

            public override int GetMaxByteCount(int charCount) => charCount * 2;
            public override int GetMaxCharCount(int byteCount) => byteCount / 2;
        }
    }

    /// <summary>Builds a body sequence with chosen segment boundaries.</summary>
    internal sealed class SegmentedBody : ReadOnlySequenceSegment<byte>
    {
        private SegmentedBody(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        /// <summary>Splits <paramref name="body"/> at ascending offsets; two equal offsets give an empty segment.</summary>
        internal static ReadOnlySequence<byte> Cut(byte[] body, params int[] cuts)
        {
            SegmentedBody first = null;
            SegmentedBody last = null;
            var start = 0;
            for (var i = 0; i <= cuts.Length; i++)
            {
                var end = i == cuts.Length ? body.Length : cuts[i];
                var segment = new SegmentedBody(body.AsMemory(start, end - start), start);
                if (last == null)
                    first = segment;
                else
                    last.Next = segment;
                last = segment;
                start = end;
            }

            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        /// <summary>Splits <paramref name="body"/> into segments of <paramref name="segmentSize"/> bytes.</summary>
        internal static ReadOnlySequence<byte> CutEvery(byte[] body, int segmentSize)
        {
            var cuts = new int[(body.Length - 1) / segmentSize];
            for (var i = 0; i < cuts.Length; i++)
                cuts[i] = (i + 1) * segmentSize;
            return Cut(body, cuts);
        }
    }
}
