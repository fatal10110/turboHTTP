using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #580/#581: a charset the runtime cannot decode is reported (GetCharsetEncoding returns null, TryGetCharsetEncoding
    /// returns false, one diagnostic) instead of silently decoding as UTF-8, the answer is cached per response, and the
    /// Latin-1 family resolves without Encoding.GetEncoding. UTF-8 stays the answer only when no charset is named.
    /// </summary>
    [TestFixture]
    public sealed class UnsupportedCharsetTests
    {
        private List<string> _messages;

        [SetUp]
        public void SetUp()
        {
            TurboDiagnostics.Reset();
            _messages = new List<string>();
            TurboDiagnostics.SetSink(message => _messages.Add(message));
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.Reset();
        }

        private static UHttpResponse Create(string contentType, byte[] body = null)
        {
            var headers = new HttpHeaders();
            if (contentType != null)
                headers.Set("Content-Type", contentType);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/charset"));
            return new UHttpResponse(HttpStatusCode.OK, headers, body ?? Array.Empty<byte>(), TimeSpan.Zero, request);
        }

        [Test]
        public void UnsupportedCharset_IsDistinguishableFromUtf8()
        {
            using var unsupported = Create("text/plain; charset=no-such-charset");
            using var utf8 = Create("text/plain; charset=utf-8");
            using var none = Create("text/plain");

            Assert.IsFalse(unsupported.TryGetCharsetEncoding(out var missing));
            Assert.IsNull(missing);
            Assert.IsNull(unsupported.GetCharsetEncoding());

            Assert.IsTrue(utf8.TryGetCharsetEncoding(out var named));
            Assert.AreEqual(65001, named.CodePage);
            Assert.IsTrue(none.TryGetCharsetEncoding(out var fallback));
            Assert.AreEqual(65001, fallback.CodePage);
            Assert.AreEqual(65001, none.GetCharsetEncoding().CodePage);
        }

        [Test]
        public void UnsupportedCharset_IsResolvedOnce_AndReportedOnce()
        {
            using var response = Create("text/plain; charset=no-such-charset");

            Assert.IsNull(response.GetCharsetEncoding());
            // The answer is cached: a header changed afterwards is not resolved again, so the failing
            // Encoding.GetEncoding lookup (and its exception) is not repeated on later calls.
            response.Headers.Set("Content-Type", "text/plain; charset=utf-8");
            for (var i = 0; i < 3; i++)
            {
                Assert.IsFalse(response.TryGetCharsetEncoding(out _));
                Assert.IsNull(response.GetCharsetEncoding());
            }

            using (var second = Create("text/plain; charset=other-missing-charset"))
                Assert.IsNull(second.GetCharsetEncoding());

            Assert.AreEqual(1, _messages.Count, string.Join(" | ", _messages));
            StringAssert.Contains("charset", _messages[0]);
            // The charset name is peer-controlled header text and stays out of the diagnostic.
            StringAssert.DoesNotContain("no-such-charset", _messages[0]);
        }

        [Test]
        public void ObsoleteGetContentEncoding_KeepsUtf8Fallback_ButReports()
        {
            using var response = Create("text/plain; charset=no-such-charset");

#pragma warning disable CS0618
            Assert.AreEqual(65001, response.GetContentEncoding().CodePage);
            Assert.AreEqual(65001, response.GetContentEncoding().CodePage);
#pragma warning restore CS0618
            Assert.AreEqual(1, _messages.Count);
        }

        [TestCase("text/plain; charset=iso-8859-1", 28591)]
        [TestCase("text/plain; charset=ISO_8859-1:1987", 28591)]
        [TestCase("text/plain; charset=latin1", 28591)]
        [TestCase("text/plain; charset=\"l1\"", 28591)]
        [TestCase("text/plain; charset=csISOLatin1", 28591)]
        [TestCase("text/plain; charset=windows-1252", 1252)]
        [TestCase("text/plain; charset=CP1252", 1252)]
        public void Latin1Family_ResolvesWithoutEncodingGetEncoding(string contentType, int codePage)
        {
            using var response = Create(contentType);

            Assert.IsTrue(response.TryGetCharsetEncoding(out var encoding));
            Assert.AreEqual(codePage, encoding.CodePage);
            // TurboHTTP's own decoder, not a framework code page a stripped player may lack.
            Assert.AreSame(typeof(UHttpResponse).Assembly, encoding.GetType().Assembly);
            Assert.IsTrue(encoding.IsSingleByte);
            Assert.AreEqual(0, _messages.Count);
        }

        [Test]
        public void Latin1_DecodesEveryByteToTheSameCodePoint()
        {
            var bytes = new byte[256];
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)i;
            using var response = Create("text/plain; charset=iso-8859-1", bytes);

            var text = response.GetBodyAsString(response.GetCharsetEncoding());

            Assert.AreEqual(256, text.Length);
            for (var i = 0; i < text.Length; i++)
                Assert.AreEqual(i, text[i], "byte " + i);
            Assert.AreEqual(new byte[] { 0x63, 0xE9, 0x3F }, response.GetCharsetEncoding().GetBytes("c\u00E9\u20AC"));
        }

        [Test]
        public void Windows1252_DecodesTheHighControlRange()
        {
            var bytes = new byte[] { 0x80, 0x81, 0x93, 0x94, 0x9F, 0xE9, 0x41 };
            using var response = Create("text/html; charset=windows-1252", bytes);

            var text = response.GetBodyAsString(response.GetCharsetEncoding());

            Assert.AreEqual("\u20AC\u0081\u201C\u201D\u0178\u00E9A", text);
            Assert.AreEqual(
                new byte[] { 0x80, 0x93, 0xE9, 0x41, 0x3F },
                response.GetCharsetEncoding().GetBytes("\u20AC\u201C\u00E9A\u0100"));
        }

        [Test]
        public void Windows1252_MapsEveryByteToItsWhatwgCodePoint_AndBack()
        {
            // The WHATWG index for bytes 0x80-0x9F, as numbers: a player that damages string constants (#1645) cannot
            // damage the expectation the same way.
            var high = new[]
            {
                0x20AC, 0x0081, 0x201A, 0x0192, 0x201E, 0x2026, 0x2020, 0x2021,
                0x02C6, 0x2030, 0x0160, 0x2039, 0x0152, 0x008D, 0x017D, 0x008F,
                0x0090, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2013, 0x2014,
                0x02DC, 0x2122, 0x0161, 0x203A, 0x0153, 0x009D, 0x017E, 0x0178
            };
            var bytes = new byte[256];
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)i;
            using var response = Create("text/plain; charset=windows-1252", bytes);
            var encoding = response.GetCharsetEncoding();

            var text = response.GetBodyAsString(encoding);

            Assert.AreEqual(256, text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                var expected = i >= 0x80 && i < 0xA0 ? high[i - 0x80] : i;
                Assert.AreEqual(expected, (int)text[i], "byte " + i);
            }

            Assert.AreEqual(bytes, encoding.GetBytes(text));
        }

        [Test]
        public void Windows1252_EncodesACharacterOutsideTheCodePageAsQuestionMark()
        {
            using var response = Create("text/plain; charset=windows-1252");
            var encoding = response.GetCharsetEncoding();

            // U+0080 and U+0093 are C1 controls whose byte values belong to other characters. U+01AC and U+211C share a
            // low byte with U+20AC and U+201C, which have a byte; U+00AC is itself Latin-1.
            var chars = new[] { (char)0x80, (char)0x93, (char)0x01AC, (char)0x211C, (char)0xFFFF, (char)0xAC };

            Assert.AreEqual(new byte[] { 0x3F, 0x3F, 0x3F, 0x3F, 0x3F, 0xAC }, encoding.GetBytes(chars));
        }
    }
}
