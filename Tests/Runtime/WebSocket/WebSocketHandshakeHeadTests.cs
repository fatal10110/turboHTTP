using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1153: the opening-handshake response head is read and parsed by the reader the HTTP/1.1
    /// transport shares (Core.Internal), so it rejects the heads Http11ResponseParser rejects (RFC 9112
    /// Sections 2.3, 4, 5.1; RFC 9110 Section 5), and its size cap is
    /// <see cref="WebSocketConnectionOptions.MaxHandshakeHeaderBytes"/>. Both unfold obs-fold
    /// (RFC 9112 Section 5.2: #651 for the parser, #1430 for the handshake).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketHandshakeHeadTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/head");

        // Each case is a valid 101 head with one fault the HTTP/1.1 parser rejects. The validator used
        // to accept every one of them: it trimmed the name, split on CRLF only and decoded ASCII.
        private static readonly object[] MalformedHeads =
        {
            new object[] { "space before colon", "HTTP/1.1 101 Switching Protocols", "Sec-WebSocket-Accept : {accept}", null },
            new object[] { "non-token name", "HTTP/1.1 101 Switching Protocols", null, "X Info: a" },
            new object[] { "control char in value", "HTTP/1.1 101 Switching Protocols", null, "X-Info: a\u0001b" },
            new object[] { "bare CR in value", "HTTP/1.1 101 Switching Protocols", null, "X-Info: a\rb" },
            new object[] { "NUL in value", "HTTP/1.1 101 Switching Protocols", null, "X-Info: a\u0000b" },
            new object[] { "missing colon", "HTTP/1.1 101 Switching Protocols", null, "X-Info a" },
            new object[] { "empty name", "HTTP/1.1 101 Switching Protocols", null, ": a" },
            new object[] { "HTTP/2.0 status line", "HTTP/2.0 101 Switching Protocols", null, null },
            new object[] { "lowercase version", "http/1.1 101 Switching Protocols", null, null },
            new object[] { "two-digit status", "HTTP/1.1 10 Switching Protocols", null, null },
            // RFC 9112 Section 2.2: a whitespace-led line right after the status line folds nothing.
            new object[] { "whitespace-led first field line", "HTTP/1.1 101 Switching Protocols\r\n X-Info: a", null, null },
            // The joined value is checked as a whole (RFC 9110 Section 5.5).
            new object[] { "control char in a folded value", "HTTP/1.1 101 Switching Protocols", null, "X-Info: a\r\n b\u0001c" },
        };

        [TestCaseSource(nameof(MalformedHeads))]
        public void ValidateAsync_RejectsHeadTheHttp11ParserRejects(
            string fault,
            string statusLine,
            string acceptLine,
            string extraLines)
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var head = BuildHead(request.ClientKey, statusLine, acceptLine, extraLines);

                var result = await ValidateAsync(request, head).ConfigureAwait(false);
                Assert.IsFalse(result.Success, fault + ": the handshake accepted a malformed head.");
                Assert.IsFalse(result.ErrorMessage.Contains("folded") || result.ErrorMessage.Contains("a\u0001b"),
                    fault + ": the error echoed the header line.");

                Assert.IsTrue(await Http11ParserRejectsAsync(head).ConfigureAwait(false),
                    fault + ": the HTTP/1.1 parser accepted the head, so the rules diverge.");
            });
        }

        // obs-fold continuation lines: both the handshake (#1430) and the HTTP/1.1 parser (#651) replace
        // each fold with SP (RFC 9112 Section 5.2); a continuation never becomes a field of its own.
        [TestCase("obs-fold", "X-Info: a\r\n folded: b", "a folded: b")]
        [TestCase("tab-led line", "X-Info: a\r\n\tfolded: b", "a folded: b")]
        [TestCase("several folds", "X-Info:\r\n a \r\n \t \r\n\tb", "a b")]
        public void ValidateAsync_ObsFold_UnfoldedLikeTheHttp11Parser(string fault, string extraLines, string unfolded)
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var head = BuildHead(request.ClientKey, "HTTP/1.1 101 Switching Protocols", null, extraLines);

                var result = await ValidateAsync(request, head).ConfigureAwait(false);
                Assert.IsTrue(result.Success, fault + ": " + result.ErrorMessage);
                Assert.AreEqual(unfolded, result.ResponseHeaders.Get("X-Info"), fault + ": the handshake did not unfold.");
                Assert.AreEqual(1, result.ResponseHeaders.GetValues("X-Info").Count);
                Assert.IsNull(result.ResponseHeaders.Get("folded"), fault + ": a continuation became a field.");

                using var stream = new MemoryStream(Latin1(head));
                using var parsed = await Http11ResponseParser.ParseHeadAsync(stream, HttpMethod.GET, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.AreEqual(unfolded, parsed.Headers.Get("X-Info"), fault + ": the HTTP/1.1 parser did not unfold.");
            });
        }

        [Test]
        public void ValidateAsync_WellFormedHead_AcceptedByBothParsers()
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                // OWS around the value, obs-text (0xE9) in a value, and a reason phrase.
                var head = BuildHead(request.ClientKey, "HTTP/1.1 101 Switching Protocols", null,
                    "X-Info: \t café \t");

                var result = await ValidateAsync(request, head).ConfigureAwait(false);
                Assert.IsTrue(result.Success, result.ErrorMessage);
                Assert.AreEqual("Switching Protocols", result.ReasonPhrase);
                Assert.AreEqual("café", result.ResponseHeaders.Get("X-Info"));

                Assert.IsFalse(await Http11ParserRejectsAsync(head).ConfigureAwait(false));
            });
        }

        [Test]
        public void ValidateAsync_LfOnlyLineEndings_AcceptedLikeHttp11Parser()
        {
            AssertAsync.Run(async () =>
            {
                // RFC 9112 Section 2.2: a recipient may treat a lone LF as the line terminator, and
                // Http11ResponseParser does.
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var head = BuildHead(request.ClientKey, "HTTP/1.1 101 Switching Protocols", null, null)
                    .Replace("\r\n", "\n");

                var result = await ValidateAsync(request, head).ConfigureAwait(false);
                Assert.IsTrue(result.Success, result.ErrorMessage);
                Assert.IsFalse(await Http11ParserRejectsAsync(head).ConfigureAwait(false));
            });
        }

        [Test]
        public void ValidateAsync_BytesAfterHead_AreReturnedAsPrefetched()
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var head = BuildHead(request.ClientKey, "HTTP/1.1 101 Switching Protocols", null, null);
                var frame = new byte[] { 0x81, 0x02, (byte)'h', (byte)'i' };
                var wire = Concat(Latin1(head), frame);

                using var stream = new ScriptedResponseStream(endWithEof: false, wire);
                var result = await WebSocketHandshakeValidator.ValidateAsync(stream, request, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsTrue(result.Success, result.ErrorMessage);
                CollectionAssert.AreEqual(frame, result.PrefetchedBytes);
            });
        }

        [Test]
        public void ValidateAsync_LineLongerThan8192_FailsEvenUnderARaisedHeadLimit()
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var head = BuildHead(request.ClientKey, "HTTP/1.1 101 Switching Protocols", null,
                    "Set-Cookie: " + new string('a', 8192));

                var result = await ValidateAsync(request, head, maxHeadBytes: 64 * 1024).ConfigureAwait(false);
                Assert.IsFalse(result.Success);
                StringAssert.Contains("line exceeds maximum length", result.ErrorMessage);
            });
        }

        [Test]
        public void ValidateAsync_HeadOverLimit_ReportsTheLimit()
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var head = BuildHead(request.ClientKey, "HTTP/1.1 101 Switching Protocols", null, PaddingLines(9 * 1024));

                var result = await ValidateAsync(request, head).ConfigureAwait(false);
                Assert.IsFalse(result.Success);
                StringAssert.Contains("8192", result.ErrorMessage);
            });
        }

        [Test]
        public void Connect_NineKiBHead_FailsAtTheDefaultLimit()
        {
            var error = AssertAsync.ThrowsAsync<WebSocketException>(
                () => ConnectWithPaddedHeadAsync(
                    new WebSocketConnectionOptions { PingInterval = TimeSpan.Zero }.AllowLoopbackCleartext()));
            Assert.AreEqual(WebSocketError.HandshakeFailed, error.Error);
            StringAssert.Contains("8192", error.Message);
        }

        [Test]
        public void Connect_NineKiBHead_SucceedsWithRaisedMaxHandshakeHeaderBytes()
        {
            AssertAsync.Run(async () =>
            {
                var options = new WebSocketConnectionOptions
                {
                    PingInterval = TimeSpan.Zero,
                    MaxHandshakeHeaderBytes = 16 * 1024
                }.AllowLoopbackCleartext();

                var state = await ConnectWithPaddedHeadAsync(options).ConfigureAwait(false);
                Assert.AreEqual(WebSocketState.Open, state);
            });
        }

        [Test]
        public void Options_MaxHandshakeHeaderBytes_DefaultValidationAndClone()
        {
            var options = new WebSocketConnectionOptions();
            Assert.AreEqual(8192, options.MaxHandshakeHeaderBytes);

            options.MaxHandshakeHeaderBytes = 1023;
            Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
            options.MaxHandshakeHeaderBytes = 1024 * 1024 + 1;
            Assert.Throws<ArgumentOutOfRangeException>(options.Validate);

            options.MaxHandshakeHeaderBytes = 1024 * 1024;
            Assert.DoesNotThrow(options.Validate);
            Assert.AreEqual(1024 * 1024, options.Clone().MaxHandshakeHeaderBytes);
        }

        private static async Task<WebSocketState> ConnectWithPaddedHeadAsync(WebSocketConnectionOptions options)
        {
            using var stream = new HandshakeResponderStream(key =>
                BuildHead(key, "HTTP/1.1 101 Switching Protocols", null, PaddingLines(9 * 1024)));
            using var transport = new SingleStreamTransport(stream);
            var connection = new WebSocketConnection();
            try
            {
                await connection.ConnectAsync(TestUri, transport, options, CancellationToken.None).ConfigureAwait(false);
                return connection.State;
            }
            finally
            {
                connection.Dispose();
            }
        }

        private static async Task<WebSocketHandshakeResult> ValidateAsync(
            WebSocketHandshakeRequest request,
            string head,
            int maxHeadBytes = 8192)
        {
            using var stream = new ScriptedResponseStream(endWithEof: true, Latin1(head));
            return await WebSocketHandshakeValidator.ValidateAsync(stream, request, CancellationToken.None, maxHeadBytes)
                .ConfigureAwait(false);
        }

        private static async Task<bool> Http11ParserRejectsAsync(string head)
        {
            using var stream = new MemoryStream(Latin1(head));
            try
            {
                await Http11ResponseParser.ParseHeadAsync(stream, HttpMethod.GET, CancellationToken.None)
                    .ConfigureAwait(false);
                return false;
            }
            catch (Exception ex) when (!(ex is AssertionException))
            {
                return true;
            }
        }

        private static string BuildHead(string clientKey, string statusLine, string acceptLine, string extraLines)
        {
            var accept = WebSocketConstants.ComputeAcceptKey(clientKey);
            var sb = new StringBuilder();
            sb.Append(statusLine).Append("\r\n");
            sb.Append("Upgrade: websocket\r\n");
            sb.Append("Connection: Upgrade\r\n");
            sb.Append((acceptLine ?? "Sec-WebSocket-Accept: {accept}").Replace("{accept}", accept)).Append("\r\n");
            if (extraLines != null)
                sb.Append(extraLines).Append("\r\n");
            sb.Append("\r\n");
            return sb.ToString();
        }

        // Lines of about 1 KiB each, totalling at least the requested bytes (a gateway's big cookies).
        private static string PaddingLines(int bytes)
        {
            var sb = new StringBuilder();
            for (int i = 0; sb.Length < bytes; i++)
            {
                if (sb.Length > 0)
                    sb.Append("\r\n");
                sb.Append("Set-Cookie: c").Append(i).Append('=').Append(new string('v', 1000));
            }

            return sb.ToString();
        }

        private static byte[] Latin1(string text)
        {
            var bytes = new byte[text.Length];
            for (int i = 0; i < text.Length; i++)
                bytes[i] = (byte)text[i];
            return bytes;
        }

        private static byte[] Concat(byte[] a, byte[] b)
        {
            var result = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, result, 0, a.Length);
            Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
            return result;
        }

        /// <summary>
        /// Answers the client's upgrade request with the head <c>respond(Sec-WebSocket-Key)</c> builds,
        /// then reads block until the stream is disposed (EOF). Writes after the request are discarded.
        /// </summary>
        private sealed class HandshakeResponderStream : Stream
        {
            private static readonly Regex KeyPattern = new Regex("Sec-WebSocket-Key: *([^\\r\\n]+)\\r\\n");

            private readonly Func<string, string> _respond;
            private readonly MemoryStream _request = new MemoryStream();
            private readonly TaskCompletionSource<int> _closed =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly object _gate = new object();
            private byte[] _response;
            private int _offset;

            public HandshakeResponderStream(Func<string, string> respond)
            {
                _respond = respond;
            }

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                lock (_gate)
                {
                    if (_response != null && _offset < _response.Length)
                    {
                        int n = Math.Min(count, _response.Length - _offset);
                        Buffer.BlockCopy(_response, _offset, buffer, offset, n);
                        _offset += n;
                        return Task.FromResult(n);
                    }
                }

                return _closed.Task;
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Write(buffer, offset, count);
                return Task.CompletedTask;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                lock (_gate)
                {
                    if (_response != null)
                        return;

                    _request.Write(buffer, offset, count);
                    var text = Encoding.ASCII.GetString(_request.ToArray());
                    if (!text.Contains("\r\n\r\n"))
                        return;

                    var key = KeyPattern.Match(text).Groups[1].Value;
                    _response = Latin1(_respond(key));
                }
            }

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                _closed.TrySetResult(0);
                base.Dispose(disposing);
            }
        }
    }
}
