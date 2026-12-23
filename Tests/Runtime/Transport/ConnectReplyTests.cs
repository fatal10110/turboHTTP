using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// The CONNECT reply: interim 1xx heads skipped with the main parser's bound (#623, #836, RFC 9110
    /// section 15.2), strict status and field lines (#624, RFC 9112 sections 4 and 5), every
    /// Connection and Content-Length value in the reuse rule (#624), and a failed CONNECT reported with
    /// the proxy status and redacted reply headers (#670, RFC 9110 section 9.3.6).
    /// </summary>
    [TestFixture]
    public class ConnectReplyTests
    {
        // ---- #623 / #836: interim 1xx heads ----

        [Test]
        public void EarlyHintsThen200_ReturnsFinalReply_AndLeavesTunnelBytesUnread()
        {
            using var stream = Stream(
                "HTTP/1.1 103 Early Hints\r\nLink: </a.css>; rel=preload\r\n\r\n" +
                "HTTP/1.1 200 Connection Established\r\n\r\nTUNNEL");

            var reply = Read(stream, out var rest);

            Assert.AreEqual(200, reply.StatusCode);
            Assert.IsTrue(reply.IsTunnelEstablished);
            Assert.IsFalse(reply.Headers.Contains("Link"), "interim fields are not merged into the final head");
            Assert.AreEqual("TUNNEL", rest);
        }

        [TestCase(100, 407)]
        [TestCase(102, 502)]
        [TestCase(103, 403)]
        public void InterimThenFailure_ReturnsTheFinalFailure(int interim, int final)
        {
            using var stream = Stream(
                "HTTP/1.1 " + interim + " Interim\r\n\r\n" +
                "HTTP/1.1 " + final + " Final\r\nContent-Length: 0\r\n\r\n");

            var reply = Read(stream);

            Assert.AreEqual(final, reply.StatusCode);
            Assert.IsFalse(reply.IsTunnelEstablished);
        }

        [Test]
        public void MaxInterimResponsesThen200_EstablishesTheTunnel()
        {
            var sb = new StringBuilder();
            for (var i = 0; i < Http11ResponseParser.Max1xxResponses; i++)
                sb.Append("HTTP/1.1 103 Early Hints\r\n\r\n");
            sb.Append("HTTP/1.1 200 OK\r\n\r\n");
            using var stream = Stream(sb.ToString());

            Assert.AreEqual(200, Read(stream).StatusCode);
        }

        [Test]
        public void TooManyInterimResponses_FailsWithLimitExceeded_AndStopsReading()
        {
            var sb = new StringBuilder();
            for (var i = 0; i <= Http11ResponseParser.Max1xxResponses; i++)
                sb.Append("HTTP/1.1 103 Early Hints\r\n\r\n");
            var consumedAtBound = sb.Length;
            while (sb.Length < consumedAtBound + 4 * ConnectReplyReader.ReadBlockBytes)
                sb.Append("HTTP/1.1 103 Early Hints\r\n\r\n");
            sb.Append("HTTP/1.1 200 OK\r\n\r\n");
            using var stream = Stream(sb.ToString());

            var ex = ReadFails(stream);

            Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type);
            Assert.IsFalse(ex.HttpError.IsRetryable());
            StringAssert.Contains("interim 1xx", ex.HttpError.Message);
            Assert.Less(stream.Position, consumedAtBound + ConnectReplyReader.ReadBlockBytes,
                "no read follows the block that holds the head over the limit");
        }

        [Test]
        public void SwitchingProtocols_IsAFinalNon2xxReply()
        {
            using var stream = Stream("HTTP/1.1 101 Switching Protocols\r\nUpgrade: x\r\n\r\nrest");

            var reply = Read(stream, out var rest);

            Assert.AreEqual(101, reply.StatusCode);
            Assert.IsFalse(reply.IsTunnelEstablished);
            Assert.AreEqual("rest", rest);
        }

        [Test]
        public void EachHeadHasItsOwnHeaderBudget()
        {
            // Each head stays under MaxHeaderBytes; together they exceed it (the main parser's
            // per-head budget, Http11ResponseParser.Max1xxResponses bounds the total).
            var big = new string('a', 6 * 1024);
            using var stream = Stream(
                "HTTP/1.1 103 Early Hints\r\nX-A: " + big + "\r\nX-B: " + big + "\r\n\r\n" +
                "HTTP/1.1 200 OK\r\nX-C: " + big + "\r\nX-D: " + big + "\r\n\r\n");

            var reply = Read(stream);

            Assert.AreEqual(200, reply.StatusCode);
            Assert.AreEqual(big, reply.Headers.Get("X-D"));
        }

        [Test]
        public void EofAfterInterimHead_IsMalformedNotAnIdleClose()
        {
            using var stream = Stream("HTTP/1.1 100 Continue\r\n\r\n");

            var ex = ReadFails(stream);

            Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
            StringAssert.Contains("final CONNECT response", ex.HttpError.Message);
        }

        // ---- #624: strict status and field lines ----

        [TestCase("X-A :b")]
        [TestCase("X-A\t: b")]
        [TestCase(" :x")]
        [TestCase(":x")]
        [TestCase("X(A): b")]
        [TestCase("X A: b")]
        [TestCase("no-colon-line")]
        [TestCase("X-A: a\0b")]
        [TestCase("X-A: a\u0001b")]
        [TestCase("X-A: a\u007fb")]
        public void MalformedFieldLine_FailsWithNetworkError(string fieldLine)
        {
            using var stream = Stream("HTTP/1.1 200 OK\r\n" + fieldLine + "\r\n\r\n");

            var ex = ReadFails(stream);

            Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
            StringAssert.Contains("Invalid proxy CONNECT response header", ex.HttpError.Message);
        }

        // ---- #1461: obs-fold in the CONNECT reply head (RFC 9112 section 5.2) ----

        [Test]
        public void ObsFold_IsJoinedWithSpaceAndNeverCreatesAField()
        {
            using var stream = Stream(
                "HTTP/1.1 407 Auth\r\nX-A: first\r\n  folded\r\n\tmore \r\n \r\nX-B: b\r\n\r\ntunnel");

            var reply = Read(stream, out var rest);

            Assert.AreEqual(407, reply.StatusCode);
            Assert.AreEqual("first folded more", reply.Headers.Get("X-A"));
            Assert.AreEqual("b", reply.Headers.Get("X-B"));
            Assert.AreEqual(2, reply.Headers.Count);
            Assert.AreEqual("tunnel", rest);
        }

        [Test]
        public void ObsFold_OfLastFieldIsJoinedBeforeTheBlankLine()
        {
            using var stream = Stream(
                "HTTP/1.1 407 Auth\r\nProxy-Authenticate: Basic\r\n realm=\"proxy\"\r\n\r\n");

            var reply = Read(stream);

            Assert.AreEqual("Basic realm=\"proxy\"", reply.Headers.Get("Proxy-Authenticate"));
            Assert.AreEqual(1, reply.Headers.Count);
        }

        [TestCase("HTTP/1.1 407 Auth\r\n folded\r\nX-A: a\r\n\r\n")]
        [TestCase("HTTP/1.1 200 OK\r\n\tfolded\r\n\r\n")]
        public void WhitespaceLedLineAfterStatusLine_FailsWithNetworkError(string reply)
        {
            using var stream = Stream(reply);

            var ex = ReadFails(stream);

            Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
            StringAssert.Contains("Whitespace-led line", ex.HttpError.Message);
        }

        [Test]
        public void ObsFold_ContinuationWithControlCharacter_FailsWithoutEchoingIt()
        {
            using var stream = Stream("HTTP/1.1 407 Auth\r\nX-A: first\r\n secret-\u0001-value\r\n\r\n");

            var ex = ReadFails(stream);

            Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
            StringAssert.Contains("Invalid proxy CONNECT response header", ex.HttpError.Message);
            StringAssert.DoesNotContain("secret", ex.ToString());
        }

        [Test]
        public void ObsFold_ContinuationBytesCountAgainstHeaderBlockCap()
        {
            // Every continuation line is under MaxLineBytes, but together they exceed the
            // header-block cap: folding must not let a peer grow one field past it.
            var sb = new StringBuilder("HTTP/1.1 407 Auth\r\nX-A: a\r\n");
            var continuation = " " + new string('f', 1000) + "\r\n";
            while (sb.Length <= ConnectReplyReader.MaxHeaderBytes)
                sb.Append(continuation);
            sb.Append("\r\n");
            using var stream = Stream(sb.ToString());

            var ex = ReadFails(stream);

            Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type);
            Assert.IsFalse(ex.HttpError.IsRetryable());
            StringAssert.Contains("header block exceeded", ex.HttpError.Message);
            Assert.LessOrEqual(stream.Position, ConnectReplyReader.MaxHeaderBytes + 1);
        }

        [Test]
        public void ObsFold_ContinuationLineCountsAgainstLineCap()
        {
            using var stream = Stream(
                "HTTP/1.1 407 Auth\r\nX-A: a\r\n " + new string('f', ConnectReplyReader.MaxLineBytes) + "\r\n\r\n");

            var ex = ReadFails(stream);

            Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type);
            Assert.IsFalse(ex.HttpError.IsRetryable());
            StringAssert.Contains("line exceeded", ex.HttpError.Message);
            Assert.LessOrEqual(stream.Position, "HTTP/1.1 407 Auth\r\nX-A: a\r\n".Length + ConnectReplyReader.MaxLineBytes + 1);
        }

        [Test]
        public void FieldValueError_NeverEchoesTheValue()
        {
            using var stream = Stream("HTTP/1.1 200 OK\r\nX-A: secret-\u0001-value\r\n\r\n");

            var ex = ReadFails(stream);

            StringAssert.DoesNotContain("secret", ex.ToString());
        }

        [TestCase("HTTP/1.1 200 OK\r\nX-A: a\rb\r\n\r\n")]
        [TestCase("HTTP/1.1 200 O\rK\r\n\r\n")]
        [TestCase("HTTP/1.1 100 Continue\r\nX-A: a\rb\r\n\r\nHTTP/1.1 200 OK\r\n\r\n")]
        public void BareCrInStatusOrFieldLine_FailsWithNetworkError(string reply)
        {
            using var stream = Stream(reply);

            var ex = ReadFails(stream);

            Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
            StringAssert.Contains("bare CR", ex.HttpError.Message);
        }

        [TestCase("HTTP/2 200 OK")]
        [TestCase("HTTP/2.0 200 OK")]
        [TestCase("HTTP/1.10 200 OK")]
        [TestCase("http/1.1 200 OK")]
        [TestCase("HTTP/1.1 099 Low")]
        [TestCase("HTTP/1.1 20 OK")]
        public void NonHttp1StatusLine_FailsWithNetworkError(string statusLine)
        {
            using var stream = Stream(statusLine + "\r\n\r\n");

            var ex = ReadFails(stream);

            Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
            StringAssert.Contains("Invalid proxy CONNECT status line", ex.HttpError.Message);
        }

        [Test]
        public void FieldValuesAreOwsTrimmed_AndHttp10IsRecognized()
        {
            using var stream = Stream("HTTP/1.0 407 Auth\r\nX-A: \t v \t\r\nConnection: keep-alive\r\nContent-Length: 0\r\n\r\n");

            var reply = Read(stream);

            Assert.AreEqual("v", reply.Headers.Get("X-A"));
            Assert.IsTrue(reply.IsHttp10);
            Assert.IsTrue(reply.CanRetryOnSameConnection);
        }

        [TestCase("Content-Length: 5\r\nContent-Length: 6\r\n", false)]
        [TestCase("Content-Length: 5, 6\r\n", false)]
        [TestCase("Content-Length: 5\r\nContent-Length: x\r\n", false)]
        [TestCase("Content-Length: 5\r\nContent-Length: 5\r\n", true)]
        [TestCase("Content-Length: 5, 5\r\n", true)]
        [TestCase("Content-Length: 5\r\nConnection: keep-alive\r\nConnection: close\r\n", false)]
        [TestCase("Content-Length: 5\r\nConnection: keep-alive, Close\r\n", false)]
        public void ReuseDecision_EvaluatesEveryValue(string fields, bool reusable)
        {
            using var stream = Stream("HTTP/1.1 407 Auth\r\n" + fields + "\r\nhello");

            var reply = Read(stream);

            Assert.AreEqual(reusable, reply.CanRetryOnSameConnection);
        }

        [Test]
        public void ConnectionCloseInALaterValue_IsSeen()
        {
            using var stream = Stream("HTTP/1.1 407 Auth\r\nConnection: keep-alive\r\nConnection: close\r\n\r\n");

            Assert.IsTrue(Read(stream).HasConnectionClose);
        }

        [Test]
        public void DrainWithConflictingContentLength_FailsWithNetworkError()
        {
            AssertAsync.Run(async () =>
            {
                using var stream = Stream("HTTP/1.1 407 Auth\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\nhello!");
                var connection = new ReadAheadStream(stream);
                var reply = await ConnectReplyReader.ReadAsync(connection, CancellationToken.None);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(
                    () => ConnectReplyReader.DrainBodyAsync(connection, reply, CancellationToken.None));

                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
                StringAssert.Contains("Content-Length", ex.HttpError.Message);
            });
        }

        [Test]
        public void TransferEncodingOnSeveralLines_IsNotReusable()
        {
            using var stream = Stream("HTTP/1.1 407 Auth\r\nTransfer-Encoding: gzip\r\nTransfer-Encoding: chunked\r\n\r\n");

            var reply = Read(stream);

            Assert.IsTrue(reply.HasTransferCoding);
            Assert.IsFalse(reply.CanRetryOnSameConnection);
        }

        // ---- #670: failed CONNECT keeps the proxy status, redacted headers ----

        [TestCase(403, UHttpErrorType.HttpError, false)]
        [TestCase(407, UHttpErrorType.InvalidRequest, false)]
        [TestCase(503, UHttpErrorType.HttpError, true)]
        public void FailedConnect_CarriesStatusAndRedactedHeaders(
            int status,
            UHttpErrorType expectedType,
            bool expectedRetryable)
        {
            var reply =
                "HTTP/1.1 " + status + " Proxy Says No\r\n" +
                "Proxy-Authenticate: Basic realm=\"corp-realm-secret\"\r\n" +
                "Set-Cookie: proxy_session=cookie-secret\r\n" +
                "Retry-After: 30\r\n" +
                "Content-Length: 0\r\n" +
                "Connection: close\r\n\r\n";

            {
                using var proxy = new LoopbackProxy(reply);
                using var client = CreateClient(proxy.Port);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                    await client.Get("https://origin.example.com/resource").SendBufferedAsync());

                Assert.AreEqual(expectedType, ex.HttpError.Type, ex.ToString());
                Assert.AreEqual((HttpStatusCode)status, ex.HttpError.StatusCode);
                Assert.AreEqual(expectedRetryable, ex.HttpError.IsRetryable());

                var headers = ex.HttpError.ResponseHeaders;
                Assert.IsNotNull(headers);
                Assert.AreEqual("30", headers.Get("Retry-After"));
                Assert.AreEqual("[REDACTED]", headers.Get("Proxy-Authenticate"));
                Assert.AreEqual("[REDACTED]", headers.Get("Set-Cookie"));

                var text = ex.ToString() + ex.HttpError.Message;
                StringAssert.DoesNotContain("corp-realm-secret", text);
                StringAssert.DoesNotContain("cookie-secret", text);
            }
        }

        [Test]
        public void InterimThen502_FailsWithTheFinalStatus()
        {
            {
                using var proxy = new LoopbackProxy(
                    "HTTP/1.1 100 Continue\r\n\r\n" +
                    "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                using var client = CreateClient(proxy.Port);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                    await client.Get("https://origin.example.com/resource").SendBufferedAsync());

                Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type, ex.ToString());
                Assert.AreEqual((HttpStatusCode)502, ex.HttpError.StatusCode);
                Assert.IsTrue(ex.HttpError.IsRetryable());
            }
        }

        [Test]
        public void RedactConnectReplyHeaders_RedactsPatternNames_AndKeepsEveryValue()
        {
            var headers = new HttpHeaders();
            headers.Add("X-Session-Id", "abc");
            headers.Add("Via", "1.1 proxy-a");
            headers.Add("Via", "1.1 proxy-b");

            var copy = TurboHTTP.Transport.Proxy.ProxyConnector.RedactConnectReplyHeaders(headers);

            Assert.AreEqual("[REDACTED]", copy.Get("X-Session-Id"));
            CollectionAssert.AreEqual(new[] { "1.1 proxy-a", "1.1 proxy-b" }, copy.GetValues("Via"));
            Assert.AreEqual("abc", headers.Get("X-Session-Id"), "the reply itself is not modified");
        }

        // ---- helpers ----

        private static UHttpClient CreateClient(int proxyPort)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = new RawSocketTransport(),
                DisposeTransport = true,
                Proxy = new ProxySettings
                {
                    Address = new Uri($"http://127.0.0.1:{proxyPort}"),
                    UseEnvironmentVariables = false
                }
            });
        }

        private static ConnectReply Read(Stream stream) => Read(stream, out _);

        /// <summary>Reads the reply; <paramref name="rest"/> is what the connection serves after it.</summary>
        private static ConnectReply Read(Stream stream, out string rest)
        {
            var connection = new ReadAheadStream(stream);
            ConnectReply reply = null;
            AssertAsync.Run(async () =>
            {
                reply = await ConnectReplyReader.ReadAsync(connection, CancellationToken.None);
            });
            using var reader = new StreamReader(connection, Encoding.ASCII);
            rest = reader.ReadToEnd();
            return reply;
        }

        private static UHttpException ReadFails(Stream stream)
        {
            return AssertAsync.ThrowsAsync<UHttpException>(
                () => ConnectReplyReader.ReadAsync(new ReadAheadStream(stream), CancellationToken.None));
        }

        private static MemoryStream Stream(string text) =>
            new MemoryStream(Encoding.ASCII.GetBytes(text), writable: false);

        /// <summary>
        /// Loopback proxy: reads each CONNECT head and answers it with a fixed reply, then closes.
        /// Every accepted connection gets the same reply, so a client retry sees the same failure.
        /// </summary>
        private sealed class LoopbackProxy : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly byte[] _reply;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly object _lock = new object();

            public LoopbackProxy(string reply)
            {
                _reply = Encoding.ASCII.GetBytes(reply);
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = Task.Run(AcceptLoopAsync);
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            private async Task AcceptLoopAsync()
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch (SocketException)
                    {
                        if (_cts.IsCancellationRequested)
                            return;
                        continue;
                    }

                    lock (_lock)
                    {
                        _clients.Add(client);
                    }

                    _ = Task.Run(() => AnswerAsync(client));
                }
            }

            private async Task AnswerAsync(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    var one = new byte[1];
                    var matched = 0;
                    while (matched < 4)
                    {
                        var read = await stream.ReadAsync(one, 0, 1, _cts.Token);
                        if (read == 0)
                            return;

                        var expected = matched % 2 == 0 ? (byte)'\r' : (byte)'\n';
                        matched = one[0] == expected ? matched + 1 : (one[0] == (byte)'\r' ? 1 : 0);
                    }

                    await stream.WriteAsync(_reply, 0, _reply.Length, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                    client.Client.Shutdown(SocketShutdown.Send);
                }
                catch (Exception) when (_cts.IsCancellationRequested)
                {
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }

            public void Dispose()
            {
                _cts.Cancel();
                _listener.Stop();
                lock (_lock)
                {
                    foreach (var client in _clients)
                    {
                        try { client.Close(); } catch (Exception) { }
                    }

                    _clients.Clear();
                }
            }
        }
    }
}
