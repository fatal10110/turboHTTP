using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Proxy;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #654: one span tokenizer for comma-separated field lists (RFC 9110 sections 5.6.1 and 5.6.3)
    /// iterates every field line, trims SP/HTAB only and skips empty members, and the CONNECT reply,
    /// Expect and HTTP/1.1 parser rules answer through it. #622: one proxy drain cap and one Basic
    /// <c>Proxy-Authorization</c> builder.
    /// </summary>
    [TestFixture]
    public sealed class FieldListTokenizerTests
    {
        [Test]
        public void Tokenizer_IteratesEveryLine_TrimsOws_SkipsEmptyMembers()
        {
            var members = Members(new[] { "a, b", "", " \tc ,, d\t", null, "e," });

            CollectionAssert.AreEqual(new[] { "a", "b", "c", "d", "e" }, members);
        }

        [Test]
        public void Tokenizer_RecordsSkippedEmptyMember()
        {
            var clean = new HttpFieldListTokenizer(new[] { "a", "b" });
            while (clean.MoveNext())
            {
            }

            var withEmpty = new HttpFieldListTokenizer("a,,b".AsSpan());
            while (withEmpty.MoveNext())
            {
            }

            Assert.IsFalse(clean.SkippedEmptyMember);
            Assert.IsTrue(withEmpty.SkippedEmptyMember);
        }

        [Test]
        public void Tokenizer_NoBreakSpaceIsNotOws()
        {
            // RFC 9110 section 5.6.3: OWS is SP and HTAB. U+00A0 is obs-text after Latin-1 decoding
            // (section 5.5) and belongs to the member.
            CollectionAssert.AreEqual(new[] { "close\u00A0" }, Members(new[] { "close\u00A0" }));
            Assert.IsFalse(HttpFieldList.ContainsToken(new[] { "close\u00A0" }, "close"));
            Assert.IsFalse(HttpFieldList.ContainsToken("\u0085close", "close"));
            Assert.IsTrue(HttpFieldList.ContainsToken("keep-alive,\tCLOSE ", "close"));
        }

        [Test]
        public void Tokenizer_CommaInsideQuotedString_DoesNotSplit()
        {
            CollectionAssert.AreEqual(
                new[] { "a=\"x,y\"", "b=\"q\\\",r\"", "c" },
                Members(new[] { "a=\"x,y\", b=\"q\\\",r\" ,c" }));
        }

        [Test]
        public void Tokenizer_UnterminatedQuote_DoesNotHideLaterMembers()
        {
            CollectionAssert.AreEqual(
                new[] { "a=\"x", "close" },
                Members(new[] { "a=\"x, close" }));
            Assert.IsTrue(HttpFieldList.ContainsToken("foo=\"bar, close", "close"));
        }

        [Test]
        public void Tokenizer_NullOrEmptyInput_HasNoMembers()
        {
            Assert.IsEmpty(Members(null));
            Assert.IsEmpty(Members(Array.Empty<string>()));
            Assert.IsFalse(HttpFieldList.ContainsToken((IReadOnlyList<string>)null, "close"));
            Assert.IsFalse(HttpFieldList.ContainsToken((string)null, "close"));
            Assert.IsFalse(HttpFieldList.HasMembers(new[] { " ", ",\t," }));
        }

        [Test]
        public void LastMemberIs_ReadsTheCombinedList()
        {
            Assert.IsTrue(HttpFieldList.LastMemberIs(new[] { "gzip", "chunked," }, "chunked"));
            Assert.IsTrue(HttpFieldList.LastMemberIs(new[] { "gzip, CHUNKED" }, "chunked"));
            Assert.IsFalse(HttpFieldList.LastMemberIs(new[] { "chunked", "gzip" }, "chunked"));
            Assert.IsFalse(HttpFieldList.LastMemberIs(new[] { "chunked\u00A0" }, "chunked"));
            Assert.IsFalse(HttpFieldList.LastMemberIs(Array.Empty<string>(), "chunked"));
        }

        [TestCase(new[] { "5" }, (int)ContentLengthParseResult.Valid, 5L)]
        [TestCase(new[] { "5, 5" }, (int)ContentLengthParseResult.Valid, 5L)]
        [TestCase(new[] { "5", " 5\t" }, (int)ContentLengthParseResult.Valid, 5L)]
        [TestCase(new[] { "0000000000000000005" }, (int)ContentLengthParseResult.Valid, 5L)]
        [TestCase(new[] { "9223372036854775807" }, (int)ContentLengthParseResult.Valid, long.MaxValue)]
        [TestCase(new[] { "9223372036854775808" }, (int)ContentLengthParseResult.Invalid, -1L)]
        [TestCase(new[] { "5", "6" }, (int)ContentLengthParseResult.Conflicting, -1L)]
        [TestCase(new[] { "5, 6" }, (int)ContentLengthParseResult.Conflicting, -1L)]
        [TestCase(new[] { "5," }, (int)ContentLengthParseResult.Invalid, -1L)]
        [TestCase(new[] { "5,,5" }, (int)ContentLengthParseResult.Invalid, -1L)]
        [TestCase(new[] { "" }, (int)ContentLengthParseResult.Invalid, -1L)]
        [TestCase(new[] { "+5" }, (int)ContentLengthParseResult.Invalid, -1L)]
        [TestCase(new[] { "5\u00A0" }, (int)ContentLengthParseResult.Invalid, -1L)]
        [TestCase(new[] { "5", "abc" }, (int)ContentLengthParseResult.Invalid, -1L)]
        [TestCase(new string[0], (int)ContentLengthParseResult.Absent, -1L)]
        public void ParseContentLength_OneRule(string[] lines, int expected, long expectedLength)
        {
            var result = HttpFieldList.ParseContentLength(lines, out var length);

            Assert.AreEqual((ContentLengthParseResult)expected, result);
            Assert.AreEqual(expectedLength, length);
        }

        [Test]
        public void ConnectReply_ConnectionCloseOnALaterLine_CannotRetryOnSameConnection()
        {
            var headers = new HttpHeaders();
            headers.Add("Connection", "keep-alive");
            headers.Add("Connection", "close");
            headers.Set("Content-Length", "0");

            var reply = new ConnectReply(407, headers);

            Assert.IsTrue(reply.HasConnectionClose);
            Assert.IsFalse(reply.CanRetryOnSameConnection);
        }

        [Test]
        public void ConnectReply_ConflictingContentLengthLines_AreRejectedAsByTheParser()
        {
            var headers = new HttpHeaders();
            headers.Add("Content-Length", "5");
            headers.Add("Content-Length", "6");

            var reply = new ConnectReply(407, headers);

            Assert.IsFalse(reply.TryGetContentLength(out _));
            Assert.IsFalse(reply.CanRetryOnSameConnection);
            Assert.AreEqual(
                ContentLengthParseResult.Conflicting,
                HttpFieldList.ParseContentLength(headers.GetValues("Content-Length"), out _));
        }

        [Test]
        public void ConnectReply_FinalCoding_UsesListRule()
        {
            // Before #654 the final coding was the text after the last comma, trimmed with
            // string.Trim: an empty last member hid "chunked", and U+00A0 was stripped.
            Assert.IsTrue(Reply("Transfer-Encoding", "chunked,").IsChunked);
            Assert.IsTrue(Reply("Transfer-Encoding", "gzip, chunked").IsChunked);
            Assert.IsFalse(Reply("Transfer-Encoding", "chunked\u00A0").IsChunked);
            Assert.IsFalse(Reply("Transfer-Encoding", " , ").HasTransferCoding);
        }

        [Test]
        public void ConnectReply_HasConnectionClose_NoBreakSpaceIsNotOws()
        {
            Assert.IsFalse(Reply("Connection", "close\u00A0").HasConnectionClose);
            Assert.IsTrue(Reply("Connection", ",\tclose ,").HasConnectionClose);
        }

        [Test]
        public void ExpectHelpers_IterateEveryLine()
        {
            var headers = new HttpHeaders();
            headers.Add("Expect", " ,");
            headers.Add("Expect", "100-CONTINUE");

            Assert.IsTrue(ExpectContinueHelper.HasExpectContinueHeader(headers));
            Assert.IsTrue(ExpectContinueHelper.HasOnlyExpectContinueExpectation(headers));

            headers.Add("Expect", "custom=\"a,100-continue\"");
            Assert.IsFalse(ExpectContinueHelper.HasOnlyExpectContinueExpectation(headers));
        }

        // ---- #622: one drain cap, one Basic builder ----

        [Test]
        public void DrainCap_IsTheForwardProxyCap()
        {
            Assert.AreEqual(ProxyConnector.MaxProxyChallengeDrainBytes, ConnectReplyReader.MaxDrainBytes);
            Assert.AreEqual(64 * 1024, ConnectReplyReader.MaxDrainBytes);
        }

        [Test]
        public void ConnectReply_BodyOverDrainCap_RetriesOnANewConnection()
        {
            var atCap = Reply("Content-Length", ConnectReplyReader.MaxDrainBytes.ToString());
            var overCap = Reply("Content-Length", (ConnectReplyReader.MaxDrainBytes + 1).ToString());

            Assert.IsTrue(atCap.CanRetryOnSameConnection);
            Assert.IsFalse(overCap.CanRetryOnSameConnection);
        }

        [Test]
        public void NegotiateConnect_Basic407OverDrainCap_AsksForReconnectWithoutReadingTheBody()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream(
                    "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                    "Proxy-Authenticate: Basic realm=\"p\"\r\n" +
                    "Content-Length: " + (ConnectReplyReader.MaxDrainBytes + 1) + "\r\n\r\n");

                var negotiation = await ProxyConnector.NegotiateConnectAsync(
                    stream,
                    "example.test:443",
                    ProxyConnector.BuildBasicProxyAuthorization("user", "pass"),
                    includeAuth: false,
                    CancellationToken.None);

                Assert.IsTrue(negotiation.NeedsReconnect);
                Assert.IsFalse(negotiation.AttemptedAuth);
                StringAssert.DoesNotContain("Proxy-Authorization", stream.Written);
            });
        }

        [TestCase("user", "pass", "Basic dXNlcjpwYXNz")]
        [TestCase("us\u00E9r", "p:ss", "Basic dXPDqXI6cDpzcw==")]
        [TestCase(null, null, "Basic Og==")]
        public void BasicProxyAuthorization_OneBuilder(string user, string password, string expected)
        {
            Assert.AreEqual(expected, ProxyConnector.BuildBasicProxyAuthorization(user, password));
        }

        private static ConnectReply Reply(string name, string value)
        {
            var headers = new HttpHeaders();
            headers.Add(name, value);
            return new ConnectReply(407, headers);
        }

        private static List<string> Members(IReadOnlyList<string> lines)
        {
            var result = new List<string>();
            var tokenizer = new HttpFieldListTokenizer(lines);
            while (tokenizer.MoveNext())
                result.Add(tokenizer.Current.ToString());

            return result;
        }

        /// <summary>Reads a fixed script and records what is written.</summary>
        private sealed class ScriptedDuplexStream : Stream
        {
            private readonly byte[] _script;
            private readonly MemoryStream _written = new MemoryStream();
            private int _offset;

            public ScriptedDuplexStream(string script)
            {
                _script = Encoding.ASCII.GetBytes(script);
            }

            public string Written => Encoding.ASCII.GetString(_written.ToArray());

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var toCopy = Math.Min(count, _script.Length - _offset);
                if (toCopy <= 0)
                    return 0;
                Buffer.BlockCopy(_script, _offset, buffer, offset, toCopy);
                _offset += toCopy;
                return toCopy;
            }

            public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
