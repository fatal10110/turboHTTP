using System;
using System.Linq;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// The response-head semantics HTTP/1.1 and HTTP/2 share (#713), and the differences that are deliberate.
    /// </summary>
    [TestFixture]
    public sealed class ResponseHeadValidatorTests
    {
        [Test]
        public void StatusBelow100_FailsOnBoth_AndTheStatusLineStillNamesIt()
        {
            Assert.IsFalse(ResponseHeadValidator.TryParseStatusCode("099", out int status));
            Assert.AreEqual(0, status);
            Assert.IsFalse(ResponseHeadValidator.TryParseStatusCode(null, out _));

            // A failed WebSocket handshake reports the status it could not accept.
            Assert.IsFalse(HttpResponseHeadReader.TryParseStatusLine(
                "HTTP/1.1 099 Low".AsSpan(), out _, out status, out _, out var error));
            Assert.AreEqual(99, status);
            Assert.AreEqual("Invalid HTTP status code", error);
        }

        [TestCase(100, true, true)]
        [TestCase(103, true, true)]
        [TestCase(199, true, true)]
        [TestCase(101, false, true)]
        [TestCase(200, false, false)]
        [TestCase(999, false, false)]
        public void IsInterim_DiffersOnlyFor101(int status, bool http11, bool http2)
        {
            Assert.AreEqual(http11, ResponseHeadValidator.IsInterim(status, ResponseFieldProtocol.Http11));
            Assert.AreEqual(http2, ResponseHeadValidator.IsInterim(status, ResponseFieldProtocol.Http2));
        }

        [TestCase(100, true)]
        [TestCase(101, true)]
        [TestCase(204, true)]
        [TestCase(304, true)]
        [TestCase(200, false)]
        [TestCase(205, false)]
        [TestCase(404, false)]
        public void HasNoContent_ByStatusOrHead(int status, bool expected)
        {
            Assert.AreEqual(expected, ResponseHeadValidator.HasNoContent(HttpMethod.GET, status));
            Assert.IsTrue(ResponseHeadValidator.HasNoContent(HttpMethod.HEAD, status));
        }

        [Test]
        public void InterimCount_AcceptsTheLimit()
        {
            Assert.IsTrue(ResponseHeadValidator.IsInterimCountAccepted(3, 3, out var overLimit));
            Assert.IsNull(overLimit);
            Assert.IsFalse(ResponseHeadValidator.IsInterimCountAccepted(4, 3, out overLimit));
            Assert.AreEqual("Too many 1xx interim responses", overLimit);
        }

        // Both protocols accept and refuse the same values; the messages are each protocol's own.
        [TestCase("Invalid Content-Length value", "abc")]
        [TestCase("Invalid Content-Length value", "")]
        [TestCase("Invalid Content-Length value", "5,")]
        [TestCase("Invalid Content-Length value", "5", "")]
        [TestCase("Invalid Content-Length value", "-5")]
        [TestCase("Invalid Content-Length value", "\"5\"")]
        [TestCase("Invalid Content-Length value", "\"5,5\"")]
        [TestCase("Invalid Content-Length value", "5;5")]
        [TestCase("Invalid Content-Length value", "9223372036854775808")]
        [TestCase("Invalid Content-Length value", "5, 6, x")]
        [TestCase("Conflicting Content-Length values", "5, 6")]
        [TestCase("Conflicting Content-Length values", "5", "6")]
        public void ContentLength_Refused_WithTheProtocolsOwnMessage(string http11Reason, params string[] lines)
        {
            Assert.IsFalse(Read(ResponseFieldProtocol.Http11, lines, out _, out var length, out var reason));
            Assert.IsNull(length);
            Assert.AreEqual(http11Reason, reason);

            Assert.IsFalse(Read(ResponseFieldProtocol.Http2, lines, out _, out length, out reason));
            Assert.IsNull(length);
            Assert.AreEqual("invalid or conflicting content-length", reason);
        }

        // A repeated length is one length on both; only HTTP/2 rewrites it, and only when it is repeated.
        [TestCase(5L, "5", "5")]
        [TestCase(5L, "005", "005")]
        [TestCase(5L, "5", "5, 005")]
        [TestCase(5L, "5", "5\t,\t5")]
        [TestCase(5L, "5", "05", "5")]
        [TestCase(long.MaxValue, "9223372036854775807", "9223372036854775807", "9223372036854775807")]
        public void ContentLength_Accepted_CollapsedOnHttp2Only(long expected, string http2Line, params string[] lines)
        {
            Assert.IsTrue(Read(ResponseFieldProtocol.Http11, lines, out var headers, out var length, out var reason));
            Assert.IsNull(reason);
            Assert.AreEqual(expected, length);
            CollectionAssert.AreEqual(lines, headers.GetValues("Content-Length").ToArray());

            Assert.IsTrue(Read(ResponseFieldProtocol.Http2, lines, out headers, out length, out reason));
            Assert.IsNull(reason);
            Assert.AreEqual(expected, length);
            CollectionAssert.AreEqual(new[] { http2Line }, headers.GetValues("Content-Length").ToArray());
        }

        [Test]
        public void ContentLength_Absent_IsAccepted([Values] bool http2)
        {
            var protocol = http2 ? ResponseFieldProtocol.Http2 : ResponseFieldProtocol.Http11;
            Assert.IsTrue(Read(protocol, new string[0], out var headers, out var length, out var reason));
            Assert.IsNull(length);
            Assert.IsNull(reason);
            Assert.AreEqual(0, headers.Count);
        }

        private static bool Read(
            ResponseFieldProtocol protocol,
            string[] lines,
            out HttpHeaders headers,
            out long? length,
            out string reason)
        {
            headers = new HttpHeaders();
            foreach (var line in lines)
                headers.Add("content-length", line);

            return ResponseHeadValidator.TryGetContentLength(headers, protocol, out length, out reason);
        }
    }
}
