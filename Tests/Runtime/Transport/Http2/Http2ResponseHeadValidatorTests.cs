using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// The HTTP/2 response field section rules without a connection (#713): the exact fault and reason, and
    /// which one wins. That a fault resets only its stream is in Http2ConnectionTests.ResponseValidation.
    /// </summary>
    [TestFixture]
    public sealed class Http2ResponseHeadValidatorTests
    {
        private const int MaxListSize = 1000;

        [Test]
        public void ReadFields_Header_CollectsRegularFieldsAndStatus()
        {
            var fault = Read(ResponseFieldSection.Header, out var fields, out int status, out var reason,
                ":status", "404", "x-a", "1", "x-a", "2", "content-length", "3");

            Assert.AreEqual(Http2ResponseFault.None, fault);
            Assert.IsNull(reason);
            Assert.AreEqual(404, status);
            CollectionAssert.AreEqual(new[] { "1", "2" }, fields.GetValues("x-a"));
            Assert.AreEqual("3", fields.Get("content-length"));
            Assert.IsNull(fields.Get(":status"));
        }

        [Test]
        public void ReadFields_Trailers_DropsProhibitedOnes()
        {
            var fault = Read(ResponseFieldSection.Trailer, out var fields, out int status, out var reason,
                "content-length", "3", "x-checksum", "abc");

            Assert.AreEqual(Http2ResponseFault.None, fault);
            Assert.IsNull(reason);
            Assert.AreEqual(0, status);
            Assert.IsNull(fields.Get("content-length"));
            Assert.AreEqual("abc", fields.Get("x-checksum"));
        }

        [TestCase("Missing :status pseudo-header in HTTP/2 response", "x-a", "1")]
        [TestCase("Missing :status pseudo-header in HTTP/2 response")]
        [TestCase("Pseudo-header :status after a regular header field", "x-a", "1", ":status", "200")]
        [TestCase("Repeated :status pseudo-header", ":status", "200", ":status", "bad")]
        [TestCase("Invalid :status value", ":status", "20x")]
        [TestCase("Unexpected pseudo-header in response headers: :path", ":status", "200", ":path", "/")]
        [TestCase("Unexpected pseudo-header in response headers: :x??", ":x\r\n", "1", ":status", "bad")]
        [TestCase("field 'connection' is connection-specific", ":status", "200", "connection", "close", ":path", "/")]
        public void ReadFields_Header_FirstFaultWins(string expected, params string[] pairs)
        {
            Assert.AreEqual(Http2ResponseFault.Malformed,
                Read(ResponseFieldSection.Header, out _, out _, out var reason, pairs));
            Assert.AreEqual(expected, reason);
        }

        [TestCase("Unexpected :status pseudo-header in trailing headers", "x-a", "1", ":status", "200")]
        [TestCase("Unexpected pseudo-header in trailing headers: :path", ":path", "/")]
        [TestCase("field 'upgrade' is connection-specific", "upgrade", "h2c")]
        public void ReadFields_Trailers_FirstFaultWins(string expected, params string[] pairs)
        {
            Assert.AreEqual(Http2ResponseFault.Malformed,
                Read(ResponseFieldSection.Trailer, out _, out _, out var reason, pairs));
            Assert.AreEqual(expected, reason);
        }

        [Test]
        public void ReadFields_ListSize_IsCheckedFirst()
        {
            // ":status" + "200" + 32 = 42 bytes, "x" + value + 32 = 958.
            Assert.AreEqual(Http2ResponseFault.None,
                Read(ResponseFieldSection.Header, out _, out _, out _, ":status", "200", "x", new string('a', 925)));

            Assert.AreEqual(Http2ResponseFault.OverLimit,
                Read(ResponseFieldSection.Header, out _, out _, out var reason, ":status", "bad", "x", new string('a', 926)));
            Assert.AreEqual("Response header list size 1001 exceeds limit 1000", reason);
        }

        [TestCase(true, -1L, 7L, null)]
        [TestCase(true, 7L, 7L, null)]
        [TestCase(true, 0L, 7L, "DATA total 7 does not match content-length 0")]
        [TestCase(false, 8L, 7L, "Trailing HEADERS frame received without END_STREAM flag (RFC 9113 §8.1)")]
        public void CheckTrailers_NeedsEndStreamAndTheAnnouncedLength(
            bool endStream, long expectedLength, long received, string expected)
        {
            AssertOutcome(expected, Http2ResponseHeadValidator.CheckTrailers(
                endStream, expectedLength, received, out var reason), reason);
        }

        [Test]
        public void CheckInterim_EndStreamIsMalformed_TheCountIsALimit()
        {
            const int max = Http11ResponseParser.Max1xxResponses;
            AssertOutcome(null, Http2ResponseHeadValidator.CheckInterim(103, false, max, out var reason), reason);
            AssertOutcome("interim 103 response carries END_STREAM",
                Http2ResponseHeadValidator.CheckInterim(103, true, max + 1, out reason), reason);

            Assert.AreEqual(Http2ResponseFault.OverLimit,
                Http2ResponseHeadValidator.CheckInterim(103, false, max + 1, out reason));
            Assert.AreEqual("Too many 1xx interim responses", reason);
        }

        [TestCase("GET", 200, true, "5", "content-length 5 but the response ended without DATA")]
        [TestCase("GET", 200, false, "5", null)]
        [TestCase("GET", 200, true, "0", null)]
        [TestCase("GET", 200, true, null, null)]
        [TestCase("HEAD", 200, true, "5", null)]
        [TestCase("GET", 204, true, "5", null)]
        [TestCase("GET", 304, true, "5", null)]
        [TestCase("HEAD", 200, true, "5, 6", "invalid or conflicting content-length")]
        public void CheckFinal_ComparesContentLengthWithEndStream(
            string method, int status, bool endStream, string contentLength, string expected)
        {
            var headers = new HttpHeaders();
            if (contentLength != null)
                headers.Add("content-length", contentLength);

            var fault = Http2ResponseHeadValidator.CheckFinal(
                method == "HEAD" ? HttpMethod.HEAD : HttpMethod.GET, status, headers, endStream,
                out long? length, out var reason);

            AssertOutcome(expected, fault, reason);
            if (expected == null)
                Assert.AreEqual(contentLength == null ? (long?)null : long.Parse(contentLength), length);
        }

        private static void AssertOutcome(string expectedReason, Http2ResponseFault fault, string reason)
        {
            Assert.AreEqual(expectedReason, reason);
            Assert.AreEqual(expectedReason == null ? Http2ResponseFault.None : Http2ResponseFault.Malformed, fault);
        }

        private static Http2ResponseFault Read(
            ResponseFieldSection section,
            out HttpHeaders fields,
            out int status,
            out string reason,
            params string[] pairs)
        {
            var decoded = new List<(string Name, string Value)>();
            for (int i = 0; i < pairs.Length; i += 2)
                decoded.Add((pairs[i], pairs[i + 1]));

            return Http2ResponseHeadValidator.ReadFields(
                decoded, section, MaxListSize, out fields, out status, out reason);
        }
    }
}
