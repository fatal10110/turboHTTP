using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// Lenient-but-bounded HTTP/1.1 response parsing (RFC 9112): empty lines before the status line
    /// (Section 2.2, #646), chunked framing in an HTTP/1.0 response (Sections 6.1 and 6.3, #649) and
    /// obs-fold in the header section (Section 5.2, #651).
    /// </summary>
    [TestFixture]
    public class Http11ResponseParseEdgeTests
    {
        private static async Task<ParsedResponse> ParseAsync(string response, HttpMethod method = HttpMethod.GET)
        {
            using var ms = new MemoryStream(Encoding.ASCII.GetBytes(response));
            var parsed = await Http11ResponseParser.ParseAsync(ms, method, CancellationToken.None);
            if (parsed.SegmentedBody != null || parsed.BodyFromPool)
            {
                var copy = parsed.SegmentedBody != null ? parsed.SegmentedBody.ToArray() : parsed.Body.ToArray();
                parsed.ReleaseBodyBuffers();
                parsed.Body = copy;
            }

            return parsed;
        }

        private static string Repeat(string value, int count)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < count; i++)
                sb.Append(value);
            return sb.ToString();
        }

        // ---- #646: empty lines before the status line (RFC 9112 Section 2.2) ----

        [Test]
        public void Parse_OneLeadingEmptyLine_IsSkipped()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync("\r\nHTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
                Assert.AreEqual(200, (int)parsed.StatusCode);
                Assert.AreEqual("ok", Encoding.ASCII.GetString(parsed.Body.Span));
                Assert.IsTrue(parsed.KeepAlive);
            });
        }

        [Test]
        public void Parse_LeadingEmptyLinesUpToTheCap_AreSkipped()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(
                    Repeat("\r\n", Http11ResponseParser.MaxLeadingEmptyLines) + "HTTP/1.1 204 No Content\r\n\r\n");
                Assert.AreEqual(204, (int)parsed.StatusCode);
            });
        }

        [Test]
        public void Parse_LeadingEmptyLinesOverTheCap_AreMalformed()
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(
                Repeat("\r\n", Http11ResponseParser.MaxLeadingEmptyLines + 1) + "HTTP/1.1 204 No Content\r\n\r\n"));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
            Assert.IsFalse(Http11Failure.IsConnectionFailure(ex));
        }

        [Test]
        public void Parse_EmptyLineAfterInterimResponse_IsSkipped()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(
                    "HTTP/1.1 100 Continue\r\n\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\nx");
                Assert.AreEqual(200, (int)parsed.StatusCode);
                Assert.AreEqual("x", Encoding.ASCII.GetString(parsed.Body.Span));
            });
        }

        [TestCase("")]
        [TestCase("\r\n")]
        [TestCase("\r\n\r\n")]
        public void Parse_CloseWithoutAResponse_IsAConnectionClosedError(string received)
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(received));
            Assert.AreEqual(Http11FailureKind.ClosedBeforeStatusLine, ex.Kind);
            Assert.IsTrue(Http11Failure.IsConnectionFailure(ex));

            var mapped = Http11Failure.TryMap(ex);
            Assert.AreEqual(UHttpErrorType.NetworkError, mapped.HttpError.Type);
            Assert.AreEqual(Http11ResponseParser.ClosedBeforeStatusLineMessage, mapped.HttpError.Message);
            StringAssert.DoesNotStartWith("Malformed HTTP response", mapped.HttpError.Message);
        }

        // ---- #649: Transfer-Encoding in an HTTP/1.0 response (RFC 9112 Sections 6.1, 6.3) ----

        [Test]
        public void Parse_Http10ChunkedResponse_IsDecodedAndNotReused()
        {
            AssertAsync.Run(async () =>
            {
                // Bytes after the last chunk prove the body is chunk-framed, not read to close.
                var parsed = await ParseAsync(
                    "HTTP/1.0 200 OK\r\nConnection: keep-alive\r\nTransfer-Encoding: chunked\r\n\r\n" +
                    "3\r\nabc\r\n2\r\nde\r\n0\r\n\r\nNOT-BODY");
                Assert.AreEqual("abcde", Encoding.ASCII.GetString(parsed.Body.Span));
                Assert.IsFalse(parsed.KeepAlive);
            });
        }

        [Test]
        public void Parse_Http10ChunkedWithContentLength_IgnoresContentLength()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(
                    "HTTP/1.0 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Length: 1\r\n\r\n3\r\nabc\r\n0\r\n\r\n");
                Assert.AreEqual("abc", Encoding.ASCII.GetString(parsed.Body.Span));
                Assert.IsNull(parsed.Headers.Get("Content-Length"));
                Assert.IsFalse(parsed.KeepAlive);
            });
        }

        [Test]
        public void Parse_Http10IdentityWithContentLength_ReadsToClose()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(
                    "HTTP/1.0 200 OK\r\nTransfer-Encoding: identity\r\nContent-Length: 1\r\n\r\nabc");
                Assert.AreEqual("abc", Encoding.ASCII.GetString(parsed.Body.Span));
                Assert.IsNull(parsed.Headers.Get("Content-Length"));
                Assert.IsFalse(parsed.KeepAlive);
            });
        }

        [TestCase("gzip")]
        [TestCase("gzip, chunked")]
        public void Parse_Http10UndecodedCoding_IsUnsupportedFraming(string coding)
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(
                "HTTP/1.0 200 OK\r\nTransfer-Encoding: " + coding + "\r\n\r\nabc"));
            Assert.AreEqual(Http11FailureKind.UnsupportedFraming, ex.Kind);
        }

        // ---- #651: obs-fold in the response header section (RFC 9112 Section 5.2) ----

        [Test]
        public void Parse_FoldedTransferEncoding_IsUnfoldedBeforeFraming()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(
                    "HTTP/1.1 200 OK\r\nTransfer-Encoding: identity,\r\n chunked\r\n\r\n3\r\nabc\r\n0\r\n\r\n");
                Assert.AreEqual("identity, chunked", parsed.Headers.Get("Transfer-Encoding"));
                Assert.AreEqual("abc", Encoding.ASCII.GetString(parsed.Body.Span));
            });
        }

        [Test]
        public void Parse_FoldedContentLength_IsUnfoldedBeforeFraming()
        {
            // "3" folded with "0" is "3 0": framing sees the joined value and rejects it.
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(
                "HTTP/1.1 200 OK\r\nContent-Length: 3\r\n 0\r\n\r\nabc"));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
            Assert.AreEqual("Invalid Content-Length value", ex.Message);
        }

        [Test]
        public void Parse_SeveralContinuationLines_JoinWithSingleSpaces()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(
                    "HTTP/1.1 200 OK\r\nX-A:\r\n one\r\n \t \r\n\t two \r\nX-B: b\r\n  c\r\nContent-Length: 0\r\n\r\n");
                Assert.AreEqual("one two", parsed.Headers.Get("X-A"));
                Assert.AreEqual("b c", parsed.Headers.Get("X-B"));
            });
        }

        [Test]
        public void Parse_WhitespaceLineDirectlyAfterStatusLine_IsStillRejected()
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(
                "HTTP/1.1 200 OK\r\n\tX-A: 1\r\nContent-Length: 0\r\n\r\n"));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
        }

        [Test]
        public void Parse_FoldedValueWithControlCharacter_IsRejected()
        {
            // The continuation text is validated as part of the joined value.
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(
                "HTTP/1.1 200 OK\r\nX-A: one\r\n t\u0001wo\r\nContent-Length: 0\r\n\r\n"));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
        }

        [Test]
        public void Parse_ContinuationLines_DoNotCountAsFields()
        {
            AssertAsync.Run(async () =>
            {
                var sb = new StringBuilder("HTTP/1.1 200 OK\r\n");
                for (int i = 0; i < Http11ResponseParser.MaxHeaderFieldCount - 1; i++)
                    sb.Append("X-").Append(i).Append(": v\r\n").Append(" w\r\n");
                sb.Append("Content-Length: 0\r\n\r\n");

                var parsed = await ParseAsync(sb.ToString());
                Assert.AreEqual("v w", parsed.Headers.Get("X-0"));
            });
        }

        [Test]
        public void Parse_ContinuationLines_AreChargedToTheHeadByteBudget()
        {
            var sb = new StringBuilder("HTTP/1.1 200 OK\r\nX-A: a\r\n");
            var continuation = " " + new string('b', 7999) + "\r\n";
            for (int i = 0; i < 13; i++)
                sb.Append(continuation);
            sb.Append("Content-Length: 0\r\n\r\n");

            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(sb.ToString()));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
            Assert.AreEqual("Response headers exceed maximum size", ex.Message);
        }

        [Test]
        public void Parse_ObsFoldInTrailerSection_IsStillRejected()
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\nX-T: one\r\n two\r\n\r\n"));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);

            // The same fold in the header section is unfolded, so only the trailer side stays strict.
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(
                    "HTTP/1.1 200 OK\r\nX-T: one\r\n two\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\n\r\n");
                Assert.AreEqual("one two", parsed.Headers.Get("X-T"));
            });
        }
    }
}
