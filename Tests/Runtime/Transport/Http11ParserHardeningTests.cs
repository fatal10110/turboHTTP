using System;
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
    /// HTTP/1.1 response parser hardening: the head budget charges every line its bytes plus CRLF
    /// and caps the field count (#647); errors never echo peer bytes (#650); chunk-size lines follow
    /// RFC 9112 Section 7.1 exactly, in the body readers and the proxy CONNECT reply reader (#661).
    /// </summary>
    [TestFixture]
    public class Http11ParserHardeningTests
    {
        private const string ChunkedHead = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n";
        private const int HeadBudget = 102400;

        private static async Task<ParsedResponse> ParseAsync(string response)
        {
            using var ms = new MemoryStream(Encoding.ASCII.GetBytes(response));
            var parsed = await Http11ResponseParser.ParseAsync(ms, HttpMethod.GET, CancellationToken.None);
            if (parsed.SegmentedBody != null || parsed.BodyFromPool)
            {
                var copy = parsed.SegmentedBody != null ? parsed.SegmentedBody.ToArray() : parsed.Body.ToArray();
                parsed.ReleaseBodyBuffers();
                parsed.Body = copy;
            }

            return parsed;
        }

        private static ParsedResponse AssertParses(string response)
        {
            ParsedResponse parsed = null;
            AssertAsync.Run(async () => parsed = await ParseAsync(response));
            Assert.IsNotNull(parsed);
            return parsed;
        }

        private static Http11ResponseException AssertMalformed(string response)
        {
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseAsync(response));
            Assert.AreEqual(Http11FailureKind.MalformedResponse, ex.Kind);
            return ex;
        }

        private static string Repeat(string line, int count)
        {
            var sb = new StringBuilder(line.Length * count);
            for (int i = 0; i < count; i++)
                sb.Append(line);
            return sb.ToString();
        }

        /// <summary>Field lines totalling exactly <paramref name="bytes"/> wire bytes, CRLFs included.</summary>
        private static string FieldLinesOfWireBytes(int bytes)
        {
            var sb = new StringBuilder(bytes);
            int first = 1000 + (bytes % 1000);
            int full = (bytes - first) / 1000;
            sb.Append("a:").Append('v', first - 4).Append("\r\n");
            for (int i = 0; i < full; i++)
                sb.Append("a:").Append('v', 996).Append("\r\n");
            Assert.AreEqual(bytes, sb.Length);
            return sb.ToString();
        }

        private static void AssertNoPeerBytes(string message, int maxLength = 128)
        {
            Assert.IsNotNull(message);
            Assert.LessOrEqual(message.Length, maxLength, "message is not bounded");
            foreach (char c in message)
                Assert.IsFalse(c < 0x20 || c == 0x7F, $"message holds control character 0x{(int)c:X2}");
        }

        // ---- #647: head byte budget and field-count cap ----

        [Test]
        public void Head_51200MinimalFields_IsRejected()
        {
            // 51,200 x "a:" is exactly 102,400 characters: within the old character-only cap.
            var ex = AssertMalformed("HTTP/1.1 200 OK\r\n" + Repeat("a:\r\n", 51200) + "\r\n");
            AssertNoPeerBytes(ex.Message);
        }

        [Test]
        public void Head_FieldCount_CappedPerHead()
        {
            var cap = Http11ResponseParser.MaxHeaderFieldCount;
            var ok = AssertParses(
                "HTTP/1.1 200 OK\r\n" + Repeat("a:\r\n", cap - 1) + "Content-Length: 0\r\n\r\n");
            Assert.AreEqual(200, (int)ok.StatusCode);

            var ex = AssertMalformed("HTTP/1.1 200 OK\r\n" + Repeat("a:\r\n", cap) + "Content-Length: 0\r\n\r\n");
            StringAssert.Contains("field count", ex.Message);
        }

        [Test]
        public void Head_StatusLineAndCrlfCharged_AtBudget_IsAccepted()
        {
            const string status = "HTTP/1.1 200 OK\r\n"; // 17 bytes with its CRLF
            var parsed = AssertParses(status + FieldLinesOfWireBytes(HeadBudget - status.Length) + "\r\n");
            Assert.AreEqual(200, (int)parsed.StatusCode);
        }

        [Test]
        public void Head_StatusLineAndCrlfCharged_OneByteOverBudget_IsRejected()
        {
            const string status = "HTTP/1.1 200 OK\r\n";
            var ex = AssertMalformed(status + FieldLinesOfWireBytes(HeadBudget - status.Length + 1) + "\r\n");
            StringAssert.Contains("exceed maximum size", ex.Message);
        }

        [Test]
        public void InterimHead_51200MinimalFields_IsRejected()
        {
            AssertMalformed(
                "HTTP/1.1 103 Early Hints\r\n" + Repeat("a:\r\n", 51200) + "\r\n" +
                "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        }

        [Test]
        public void InterimHeads_BudgetIsPerHead_MaxInterimPlusFinalAccepted()
        {
            // Each head sits just under the per-head byte and count caps; 10 interim heads plus the
            // final head are read, the 11th interim head is refused.
            var fields = Repeat("a:" + new string('v', 190) + "\r\n", 500); // 97,000 bytes, 500 fields
            var interim = "HTTP/1.1 103 Early Hints\r\n" + fields + "\r\n";
            var final = "HTTP/1.1 200 OK\r\n" + fields + "Content-Length: 0\r\n\r\n";

            var parsed = AssertParses(Repeat(interim, Http11ResponseParser.Max1xxResponses) + final);
            Assert.AreEqual(200, (int)parsed.StatusCode);

            var ex = AssertMalformed(Repeat(interim, Http11ResponseParser.Max1xxResponses + 1) + final);
            StringAssert.Contains("Too many 1xx", ex.Message);
        }

        [Test]
        public void Trailers_FieldCountCapped_BufferedParser()
        {
            var cap = Http11ResponseParser.MaxHeaderFieldCount;
            AssertParses(ChunkedHead + "1\r\nA\r\n0\r\n" + Repeat("a:\r\n", cap) + "\r\n");

            var ex = AssertMalformed(ChunkedHead + "1\r\nA\r\n0\r\n" + Repeat("a:\r\n", cap + 1) + "\r\n");
            StringAssert.Contains("trailer field count", ex.Message);
        }

        [Test]
        public void Trailers_FieldCountCapped_StreamingBodySource()
        {
            AssertAsync.Run(async () =>
            {
                var wire = "1\r\nA\r\n0\r\n" + Repeat("a:\r\n", Http11ResponseParser.MaxHeaderFieldCount + 1) + "\r\n";
                await using var source = CreateChunkedBodySource(wire);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await source.GetTrailersAsync(CancellationToken.None));
                StringAssert.Contains("trailer field count", ex.HttpError.Message);
            });
        }

        private static Http11ResponseBodySource CreateChunkedBodySource(string wire)
        {
            var stream = new MemoryStream(Encoding.ASCII.GetBytes(wire), writable: false);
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

            var source = new Http11ResponseBodySource(head, null, null, CancellationToken.None, TimeSpan.FromSeconds(30));
            head.Dispose();
            return source;
        }

        // ---- #650: no peer bytes in messages ----

        [Test]
        public void StatusLine_WithKilobytesOfControlCharacters_MessageHasNoPeerBytes()
        {
            var response = "HTTP/1.1 " + new string('\u0001', 4000) + "\u001b[31m" + new string('\u0007', 4000) +
                "\r\nContent-Length: 0\r\n\r\n";
            var ex = AssertMalformed(response);
            Assert.AreEqual("Invalid HTTP status code", ex.Message);

            var mapped = Http11Failure.TryMap(ex);
            Assert.IsNotNull(mapped);
            AssertNoPeerBytes(mapped.HttpError.Message);
        }

        [Test]
        public void ChunkSize_MalformedToken_MessageHasNoPeerBytes()
        {
            var ex = AssertMalformed(ChunkedHead + "zz\u0001\u001b[2J\u0007\r\nhello\r\n0\r\n\r\n");
            Assert.AreEqual("Invalid chunk size", ex.Message);
            AssertNoPeerBytes(Http11Failure.TryMap(ex).HttpError.Message);

            var lineEx = Assert.Throws<Http11ResponseException>(
                () => Http11ResponseParser.ParseChunkSizeLine("fffffffffffffffffffff\u0001"));
            Assert.AreEqual("Invalid chunk size", lineEx.Message);
        }

        // ---- #661: strict chunk-size lines (RFC 9112 Section 7.1) ----

        [TestCase("5\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_BareLf_Rejected")]
        [TestCase("5\r;x\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_BareCr_Rejected")]
        [TestCase(" 5\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_LeadingSpace_Rejected")]
        [TestCase("5 6\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_TrailingDigits_Rejected")]
        [TestCase("5 \0junk\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_TrailingNulGarbage_Rejected")]
        [TestCase("5 \r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_TrailingBwsWithoutExtension_Rejected")]
        [TestCase("\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_Empty_Rejected")]
        [TestCase("0x5\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_HexPrefix_Rejected")]
        [TestCase("5;\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_EmptyExtensionName_Rejected")]
        [TestCase("5;a=\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_EmptyExtensionValue_Rejected")]
        [TestCase("5;a=\"x\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_UnterminatedQuotedValue_Rejected")]
        [TestCase("5;a\u0001\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_ControlInExtension_Rejected")]
        [TestCase("5;a b\r\nhello\r\n0\r\n\r\n", TestName = "ChunkLine_ExtensionGarbage_Rejected")]
        [TestCase("5\r\nhello\r\n0\n\r\n", TestName = "ChunkLine_LastChunkBareLf_Rejected")]
        public void ChunkSizeLine_MalformedShape_IsRejected(string body)
        {
            AssertMalformed(ChunkedHead + body);
        }

        [TestCase("5\r\n", TestName = "ChunkLine_Plain_Accepted")]
        [TestCase("000005\r\n", TestName = "ChunkLine_LeadingZeros_Accepted")]
        [TestCase("5;a\r\n", TestName = "ChunkLine_NameOnlyExtension_Accepted")]
        [TestCase("5;a=b;c\r\n", TestName = "ChunkLine_TwoExtensions_Accepted")]
        [TestCase("5 ; a = b\r\n", TestName = "ChunkLine_BwsAroundExtension_Accepted")]
        [TestCase("5\t;a=\"x;y\\\"z\"\r\n", TestName = "ChunkLine_QuotedExtensionValue_Accepted")]
        public void ChunkSizeLine_ValidShape_IsAccepted(string sizeLine)
        {
            var parsed = AssertParses(ChunkedHead + sizeLine + "hello\r\n0\r\n\r\n");
            Assert.AreEqual("hello", Encoding.ASCII.GetString(parsed.Body.ToArray()));
        }

        [TestCase("5", TestName = "ChunkLine_EofInsideSizeLine_IsIncomplete")]
        [TestCase("5;a=b\r", TestName = "ChunkLine_EofBeforeLf_IsIncomplete")]
        [TestCase("", TestName = "ChunkLine_EofBeforeSizeLine_IsIncomplete")]
        public void ChunkSizeLine_EofBeforeTerminator_IsIncompleteMessage(string wire)
        {
            AssertAsync.ThrowsAsync<IOException>(async () =>
            {
                using var reader = new BufferedStreamReader(
                    new MemoryStream(Encoding.ASCII.GetBytes(wire)));
                reader.BeginBody();
                await reader.ReadChunkSizeAsync(CancellationToken.None, 256);
            });
        }

        [TestCase("5\nhello\r\n0\r\n\r\n", TestName = "ConnectChunkLine_BareLf_Rejected")]
        [TestCase("5\r;x\r\nhello\r\n0\r\n\r\n", TestName = "ConnectChunkLine_BareCr_Rejected")]
        [TestCase(" 5\r\nhello\r\n0\r\n\r\n", TestName = "ConnectChunkLine_LeadingSpace_Rejected")]
        [TestCase("5 6\r\nhello\r\n0\r\n\r\n", TestName = "ConnectChunkLine_TrailingGarbage_Rejected")]
        [TestCase("5\r\nhello\n0\r\n\r\n", TestName = "ConnectChunkLine_DelimiterBareLf_Rejected")]
        public void ConnectReply_MalformedChunkSizeLine_IsRejected(string body)
        {
            var ex = AssertAsync.ThrowsAsync<UHttpException>(() => DrainConnectBodyAsync(body));
            var cause = ex.HttpError.InnerException as Http11ResponseException;
            Assert.IsNotNull(cause, "expected a response fault");
            Assert.AreEqual(Http11FailureKind.MalformedResponse, cause.Kind);
            AssertNoPeerBytes(ex.HttpError.Message);
        }

        [Test]
        public void ConnectReply_ValidChunkedBody_IsDrained()
        {
            AssertAsync.Run(() => DrainConnectBodyAsync("5 ;a=\"b\"\r\nhello\r\n0\r\nX-T: y\r\n\r\n"));
        }

        private static Task DrainConnectBodyAsync(string body)
        {
            var headers = new HttpHeaders();
            headers.Set("Transfer-Encoding", "chunked");
            var reply = new ConnectReply(407, headers);
            return ConnectReplyReader.DrainBodyAsync(
                new MemoryStream(Encoding.ASCII.GetBytes(body)), reply, CancellationToken.None);
        }
    }
}
