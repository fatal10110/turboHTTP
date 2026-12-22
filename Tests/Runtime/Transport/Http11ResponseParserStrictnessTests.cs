using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// RFC 9112 strictness of the HTTP/1.1 response parser: EOF inside the head or trailers
    /// (§8), Transfer-Encoding framing rules (§6.1, §6.3), field-line syntax (§5.1, §5.2) and
    /// the status-line HTTP-version (§2.3).
    /// </summary>
    [TestFixture]
    public class Http11ResponseParserStrictnessTests
    {
        private static async Task<ParsedResponse> ParseAsync(string response, HttpMethod method = HttpMethod.GET)
        {
            var bytes = Encoding.ASCII.GetBytes(response);
            using var ms = new MemoryStream(bytes);
            var parsed = await Http11ResponseParser.ParseAsync(ms, method, CancellationToken.None);
            if (parsed.SegmentedBody != null || parsed.BodyFromPool)
            {
                var copy = parsed.SegmentedBody != null ? parsed.SegmentedBody.ToArray() : parsed.Body.ToArray();
                parsed.ReleaseBodyBuffers();
                parsed.Body = copy;
            }

            return parsed;
        }

        private static async Task<ParsedResponseHead> ParseHeadAsync(string response, RequestContext context = null)
        {
            var ms = new MemoryStream(Encoding.ASCII.GetBytes(response));
            return await Http11ResponseParser.ParseHeadAsync(ms, HttpMethod.GET, CancellationToken.None, context);
        }

        // ---- #39: EOF inside the response head or trailers ----

        [Test]
        public void Parse_EofMidHeaderLine_ThrowsIOException()
        {
            AssertAsync.ThrowsAsync<IOException>(async () => await ParseAsync("HTTP/1.1 200 OK\r\nContent-Le"));
        }

        [Test]
        public void Parse_EofBeforeBlankLine_ThrowsIOException()
        {
            AssertAsync.ThrowsAsync<IOException>(
                async () => await ParseAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n"));
        }

        [Test]
        public void Parse_EofMidStatusLine_ThrowsIOException()
        {
            AssertAsync.ThrowsAsync<IOException>(async () => await ParseAsync("HTTP/1.1 200 O"));
        }

        [Test]
        public void Parse_EofBeforeAnyStatusLineByte_ReportsClosedBeforeStatusLine()
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(string.Empty));
            Assert.AreEqual(Http11FailureKind.ClosedBeforeStatusLine, ex.Kind);
            Assert.AreEqual(Http11ResponseParser.ClosedBeforeStatusLineMessage, ex.Message);
        }

        [Test]
        public void Parse_ChunkedBody_EofInsideTrailerSection_ThrowsIOException()
        {
            AssertAsync.ThrowsAsync<IOException>(async () => await ParseAsync(
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\nX-T: y\r\n"));
        }

        [Test]
        public void Parse_ChunkedBody_EofMidTrailerLine_ThrowsIOException()
        {
            AssertAsync.ThrowsAsync<IOException>(async () => await ParseAsync(
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\nX-T: y"));
        }

        [Test]
        public void Parse_ChunkedBody_EofRightAfterLastChunk_ThrowsIOException()
        {
            AssertAsync.ThrowsAsync<IOException>(async () => await ParseAsync(
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\n"));
        }

        [Test]
        public void Parse_ChunkedBody_CompleteTrailerSection_StillParses()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(
                    "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\nX-T: y\r\n\r\n");
                Assert.AreEqual("a", Encoding.ASCII.GetString(parsed.Body.Span));
                Assert.AreEqual("y", parsed.Trailers.Get("X-T"));
            });
        }

        [Test]
        public void ParseHead_StreamingTrailers_EofInsideTrailerSection_ThrowsNetworkError()
        {
            AssertAsync.Run(async () =>
            {
                var bodyBytes = Encoding.ASCII.GetBytes("1\r\nA\r\n0\r\nX-Trailer: ok\r\n");
                await using var source = CreateChunkedBodySource(bodyBytes);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await source.GetTrailersAsync(CancellationToken.None));
                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
            });
        }

        [Test]
        public void ParseHead_StreamingTrailers_EofMidTrailerLine_ThrowsNetworkError()
        {
            AssertAsync.Run(async () =>
            {
                var bodyBytes = Encoding.ASCII.GetBytes("1\r\nA\r\n0\r\nX-Trai");
                await using var source = CreateChunkedBodySource(bodyBytes);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await source.GetTrailersAsync(CancellationToken.None));
                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
            });
        }

        // ---- #40: Transfer-Encoding framing ----

        [Test]
        public void Parse_TransferEncodingSplitAcrossFieldLines_FinalGzip_IsNotChunked()
        {
            var response = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nTransfer-Encoding: gzip\r\n\r\n" +
                           "1\r\na\r\n0\r\n\r\n";
            AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(response));
        }

        [Test]
        public void Parse_TransferEncodingSplitAcrossFieldLines_ChunkedOnly_IsChunked()
        {
            AssertAsync.Run(async () =>
            {
                var response = "HTTP/1.1 200 OK\r\nTransfer-Encoding: identity\r\nTransfer-Encoding: chunked\r\n\r\n" +
                               "1\r\na\r\n0\r\n\r\n";
                var parsed = await ParseAsync(response);
                Assert.AreEqual("a", Encoding.ASCII.GetString(parsed.Body.Span));
                Assert.IsTrue(parsed.KeepAlive);
            });
        }

        [Test]
        public void Parse_TransferEncodingChunkedTwice_ThrowsNotSupportedException()
        {
            var response = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked, chunked\r\n\r\n1\r\na\r\n0\r\n\r\n";
            AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(response));
        }

        [Test]
        public void ParseHead_TransferEncodingAndContentLength_ClosesConnectionAndDropsContentLength()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"));
                var context = new RequestContext(request);
                using var head = await ParseHeadAsync(
                    "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Length: 100\r\n\r\n1\r\na\r\n0\r\n\r\n",
                    context);

                Assert.AreEqual(Http11ResponseBodyKind.Chunked, head.BodyKind);
                Assert.IsFalse(head.KeepAlive);
                Assert.IsNull(head.ContentLength);
                Assert.IsNull(head.Headers.Get("Content-Length"));
                Assert.That(context.Timeline.Select(evt => evt.Name), Does.Contain("Http11DualFramingHeaders"));
            });
        }

        [Test]
        public void Parse_TransferEncodingAndContentLength_BufferedResponseIsNotReused()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(
                    "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Length: 1\r\n\r\n3\r\nabc\r\n0\r\n\r\n");
                Assert.AreEqual("abc", Encoding.ASCII.GetString(parsed.Body.Span));
                Assert.IsFalse(parsed.KeepAlive);
            });
        }

        [Test]
        public void ParseHead_Http10WithChunkedTransferEncoding_IsChunkedAndIsNotReused()
        {
            AssertAsync.Run(async () =>
            {
                // RFC 9112 Section 6.1 (faulty framing: close after) and 6.3 item 4 (chunked frames the body), #649.
                using var head = await ParseHeadAsync(
                    "HTTP/1.0 200 OK\r\nConnection: keep-alive\r\nTransfer-Encoding: chunked\r\nContent-Length: 3\r\n\r\n" +
                    "1\r\na\r\n0\r\n\r\n");

                Assert.AreEqual(Http11ResponseBodyKind.Chunked, head.BodyKind);
                Assert.IsFalse(head.KeepAlive);
                Assert.IsNull(head.ContentLength);
                Assert.IsNull(head.Headers.Get("Content-Length"));
            });
        }

        [Test]
        public void ParseHead_Http10WithTransferEncoding_HeadRequest_IsNotReused()
        {
            AssertAsync.Run(async () =>
            {
                var ms = new MemoryStream(Encoding.ASCII.GetBytes(
                    "HTTP/1.0 200 OK\r\nConnection: keep-alive\r\nTransfer-Encoding: chunked\r\n\r\n"));
                using var head = await Http11ResponseParser.ParseHeadAsync(ms, HttpMethod.HEAD, CancellationToken.None);

                Assert.AreEqual(Http11ResponseBodyKind.Empty, head.BodyKind);
                Assert.IsFalse(head.KeepAlive);
            });
        }

        // ---- #41: field-line syntax ----

        [Test]
        public void Parse_WhitespaceBetweenFieldNameAndColon_ThrowsFormatException()
        {
            AssertAsync.ThrowsAsync<Http11ResponseException>(
                async () => await ParseAsync("HTTP/1.1 200 OK\r\nContent-Length : 0\r\n\r\n"));
        }

        [Test]
        public void Parse_TabBetweenFieldNameAndColon_ThrowsFormatException()
        {
            AssertAsync.ThrowsAsync<Http11ResponseException>(
                async () => await ParseAsync("HTTP/1.1 200 OK\r\nX-A\t: 1\r\nContent-Length: 0\r\n\r\n"));
        }

        [Test]
        public void Parse_ObsFoldContinuationLine_IsUnfoldedIntoThePreviousField()
        {
            AssertAsync.Run(async () =>
            {
                // RFC 9112 Section 5.2: a user agent replaces obs-fold with SP (#651).
                var parsed = await ParseAsync("HTTP/1.1 200 OK\r\nX-A: one\r\n  two  \r\nContent-Length: 0\r\n\r\n");
                Assert.AreEqual("one two", parsed.Headers.Get("X-A"));
                Assert.AreEqual(1, parsed.Headers.GetValues("X-A").Count);
                Assert.AreEqual("0", parsed.Headers.Get("Content-Length"));
            });
        }

        [Test]
        public void Parse_ObsFoldWithTab_IsUnfoldedAndNeverCreatesAField()
        {
            AssertAsync.Run(async () =>
            {
                // The folded text looks like a field line but stays part of X-A's value.
                var parsed = await ParseAsync("HTTP/1.1 200 OK\r\nX-A: one\r\n\tContent-Length: 5\r\nContent-Length: 0\r\n\r\n");
                Assert.AreEqual("one Content-Length: 5", parsed.Headers.Get("X-A"));
                Assert.AreEqual(1, parsed.Headers.GetValues("Content-Length").Count);
                Assert.AreEqual("0", parsed.Headers.Get("Content-Length"));
                Assert.AreEqual(0, parsed.Body.Length);
            });
        }

        [Test]
        public void Parse_WhitespaceLineBeforeFirstField_ThrowsFormatException()
        {
            AssertAsync.ThrowsAsync<Http11ResponseException>(
                async () => await ParseAsync("HTTP/1.1 200 OK\r\n X-A: 1\r\nContent-Length: 0\r\n\r\n"));
        }

        [Test]
        public void Parse_NonTokenFieldName_ThrowsFormatException()
        {
            AssertAsync.ThrowsAsync<Http11ResponseException>(
                async () => await ParseAsync("HTTP/1.1 200 OK\r\nX(Bad): 1\r\nContent-Length: 0\r\n\r\n"));
        }

        [Test]
        public void Parse_EmptyFieldName_ThrowsFormatException()
        {
            AssertAsync.ThrowsAsync<Http11ResponseException>(
                async () => await ParseAsync("HTTP/1.1 200 OK\r\n: value\r\nContent-Length: 0\r\n\r\n"));
        }

        [Test]
        public void Parse_FieldLineWithoutColon_ThrowsFormatException()
        {
            AssertAsync.ThrowsAsync<Http11ResponseException>(
                async () => await ParseAsync("HTTP/1.1 200 OK\r\nNoColonHere\r\nContent-Length: 0\r\n\r\n"));
        }

        [Test]
        public void Parse_ValidFieldLines_TrimOptionalWhitespaceAroundValue()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync("HTTP/1.1 200 OK\r\nX-Token_1!: \t spaced value \t\r\nContent-Length:0\r\n\r\n");
                Assert.AreEqual("spaced value", parsed.Headers.Get("X-Token_1!"));
                Assert.AreEqual(0, parsed.Body.Length);
            });
        }

        // ---- #174: status-line HTTP-version ----

        [TestCase("HTTP/2.0 200 OK")]
        [TestCase("HTTP/1.10 200 OK")]
        [TestCase("http/1.1 200 OK")]
        [TestCase("HTTP/1. 200 OK")]
        [TestCase("HTTP/9 200 OK")]
        [TestCase("HTTP/1.a 200 OK")]
        [TestCase("HTTP/1.1x 200 OK")]
        public void Parse_InvalidStatusLineVersion_ThrowsFormatException(string statusLine)
        {
            AssertAsync.ThrowsAsync<Http11ResponseException>(
                async () => await ParseAsync(statusLine + "\r\nContent-Length: 0\r\n\r\n"));
        }

        [TestCase("HTTP/1.1", true)]
        [TestCase("HTTP/1.0", false)]
        [TestCase("HTTP/1.2", true)]
        [TestCase("HTTP/1.9", true)]
        public void Parse_SupportedStatusLineVersion_Parses(string version, bool expectedKeepAlive)
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(version + " 200 OK\r\nContent-Length: 0\r\n\r\n");
                Assert.AreEqual((int)HttpStatusCode.OK, parsed.StatusCode);
                Assert.AreEqual(expectedKeepAlive, parsed.KeepAlive);
            });
        }

        [Test]
        public void Parse_HigherMinorVersionWithTransferEncoding_TreatedAsHttp11()
        {
            // RFC 9110 Section 2.5: HTTP/1.2 is processed as HTTP/1.1, so the HTTP/1.0
            // Transfer-Encoding rule (RFC 9112 Section 6.1) does not apply: chunked framing is used.
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync("HTTP/1.2 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n0\r\n\r\n");
                Assert.AreEqual("abc", Encoding.ASCII.GetString(parsed.Body.Span));
                Assert.IsTrue(parsed.KeepAlive);
            });
        }

        private static Http11ResponseBodySource CreateChunkedBodySource(byte[] bodyBytes)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var stream = new MemoryStream(bodyBytes, writable: false);
            var reader = new BufferedStreamReader(stream);
            reader.BeginBody();
            var head = new ParsedResponseHead(reader)
            {
                StatusCode = 200,
                Headers = HttpHeaders.Empty,
                KeepAlive = false,
                BodyKind = Http11ResponseBodyKind.Chunked,
                ContentLength = null
            };

            var lease = new ConnectionLease(
                null,
                new SemaphoreSlim(0, 1),
                new PooledConnection(socket, stream, "example.test", 80, false));

            try
            {
                return new Http11ResponseBodySource(
                    head,
                    lease,
                    CancellationToken.None,
                    TimeSpan.FromSeconds(30));
            }
            finally
            {
                head.Dispose();
            }
        }

        // ---- #1430: obs-fold in the chunked trailer section (RFC 9112 Sections 5.2, 7.1.2) ----

        private const string ChunkedPrefix = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\n";

        [Test]
        public void Parse_ObsFoldInTrailer_IsJoinedWithSpAndNeverCreatesAField()
        {
            AssertAsync.Run(async () =>
            {
                // The tab-led continuation looks like a field line but stays part of X-T's value.
                var parsed = await ParseAsync(ChunkedPrefix +
                    "X-T: one\r\n  two  \r\n\tX-Injected: 1\r\n \t \r\nX-U: u\r\n\r\n");
                Assert.AreEqual("one two X-Injected: 1", parsed.Trailers.Get("X-T"));
                Assert.AreEqual(1, parsed.Trailers.GetValues("X-T").Count);
                Assert.IsNull(parsed.Trailers.Get("X-Injected"));
                Assert.AreEqual("u", parsed.Trailers.Get("X-U"));
                Assert.AreEqual("a", Encoding.ASCII.GetString(parsed.Body.Span));
            });
        }

        [Test]
        public void Parse_TrailerContinuationWithNoPreviousTrailer_IsRejected()
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(
                async () => await ParseAsync(ChunkedPrefix + " X-T: one\r\n\r\n"));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
            StringAssert.DoesNotContain("X-T", ex.Message);
        }

        [Test]
        public void Parse_FoldedTrailerValue_IsValidatedAsAWhole()
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(
                async () => await ParseAsync(ChunkedPrefix + "X-T: one\r\n t\u0001wo\r\n\r\n"));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
        }

        [Test]
        public void Parse_ProhibitedTrailer_IsDroppedWithItsContinuationLines()
        {
            AssertAsync.Run(async () =>
            {
                var parsed = await ParseAsync(ChunkedPrefix +
                    "Content-Type: text/plain;\r\n charset=utf-8\r\nX-U: u\r\n\r\n");
                Assert.IsNull(parsed.Trailers.Get("Content-Type"));
                Assert.IsNull(parsed.Trailers.Get("charset"));
                Assert.AreEqual("u", parsed.Trailers.Get("X-U"));
                Assert.AreEqual(1, parsed.Trailers.Count);
            });
        }

        [Test]
        public void Parse_TrailerContinuationBytes_CountAgainstTheTrailerByteCap()
        {
            // One field and continuation lines just past MaxTotalTrailerBytes (each line well under
            // the line cap): the cap counts every line, continuations included.
            var sb = new StringBuilder(ChunkedPrefix).Append("X-T: a\r\n");
            var continuation = " " + new string('b', 4000) + "\r\n";
            for (int i = 0; i * 4003 <= Http11ResponseParser.MaxTotalTrailerBytes; i++)
                sb.Append(continuation);
            sb.Append("\r\n");

            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(sb.ToString()));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
            Assert.AreEqual("Response trailers exceed maximum size", ex.Message);
        }

        [Test]
        public void Parse_TrailerContinuationLines_AreNotCountedAsFields()
        {
            AssertAsync.Run(async () =>
            {
                // More continuation lines than MaxHeaderFieldCount, under the byte cap: one field.
                var sb = new StringBuilder(ChunkedPrefix).Append("X-T: a\r\n");
                for (int i = 0; i < Http11ResponseParser.MaxHeaderFieldCount + 8; i++)
                    sb.Append(" b\r\n");
                sb.Append("\r\n");

                var parsed = await ParseAsync(sb.ToString());
                var value = parsed.Trailers.Get("X-T");
                Assert.IsNotNull(value);
                Assert.AreEqual(1 + (2 * (Http11ResponseParser.MaxHeaderFieldCount + 8)), value.Length);
            });
        }

        [Test]
        public void StreamingDecoder_ObsFoldInTrailer_IsUnfoldedLikeTheBufferedParser()
        {
            AssertAsync.Run(async () =>
            {
                // Http11BodyDecoder reads the trailer section of streamed responses with the same rules.
                var wire = "1\r\na\r\n0\r\nX-T: one\r\n\ttwo\r\nX-U: u\r\n\r\n";
                var reader = new BufferedStreamReader(
                    new MemoryStream(Encoding.ASCII.GetBytes(wire), writable: false));
                reader.BeginBody();
                using var decoder = new Http11BodyDecoder(reader, Http11ResponseBodyKind.Chunked, contentLength: null);

                var buffer = new byte[16];
                int total = 0;
                int read;
                while ((read = await decoder.ReadAsync(buffer, CancellationToken.None, CancellationToken.None)) > 0)
                    total += read;

                Assert.AreEqual(1, total);
                Assert.IsTrue(decoder.IsComplete);
                Assert.AreEqual("one two", decoder.Trailers.Get("X-T"));
                Assert.AreEqual("u", decoder.Trailers.Get("X-U"));
            });
        }

        [Test]
        public void StreamingDecoder_TrailerContinuationWithNoPreviousTrailer_IsRejected()
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () =>
            {
                var reader = new BufferedStreamReader(
                    new MemoryStream(Encoding.ASCII.GetBytes("0\r\n\tX-T: one\r\n\r\n"), writable: false));
                reader.BeginBody();
                using var decoder = new Http11BodyDecoder(reader, Http11ResponseBodyKind.Chunked, contentLength: null);
                var buffer = new byte[16];
                while (await decoder.ReadAsync(buffer, CancellationToken.None, CancellationToken.None) > 0)
                {
                }
            });
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
        }

        // ---- #888: one rule for malformed field lines in headers and trailers (RFC 9112 Sections 5, 7.1.2) ----

        [TestCase("missing colon", "X-A 1")]
        [TestCase("empty name", ": 1")]
        [TestCase("space before colon", "X-A : 1")]
        [TestCase("tab before colon", "X-A\t: 1")]
        [TestCase("non-token name", "X A: 1")]
        [TestCase("control char in value", "X-A: a\u0001b")]
        [TestCase("whitespace-led first line", " X-A: 1")]
        public void Parse_MalformedFieldLine_FailsTheResponseInHeadersAndTrailersAlike(string fault, string line)
        {
            var inHeaders = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(
                "HTTP/1.1 200 OK\r\n" + line + "\r\nContent-Length: 0\r\n\r\n"));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, inHeaders.Kind, fault + " (header section)");

            var inTrailers = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(
                ChunkedPrefix + line + "\r\n\r\n"));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, inTrailers.Kind, fault + " (trailer section)");
        }
    }
}
