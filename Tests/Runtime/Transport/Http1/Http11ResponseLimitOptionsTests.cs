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

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// The HTTP/1.1 response limits of <see cref="StreamingOptions"/> (#644): each can be raised and lowered,
    /// reaches the head parser, the expect-continue exchange and the body source, and an over-limit
    /// response is a non-retryable <see cref="UHttpErrorType.LimitExceeded"/>.
    /// </summary>
    [TestFixture]
    public class Http11ResponseLimitOptionsTests
    {
        private const string Status = "HTTP/1.1 200 OK\r\n";
        private const string EarlyHints = "HTTP/1.1 103 Early Hints\r\n\r\n";
        private const string Continue = "HTTP/1.1 100 Continue\r\n\r\n";
        private const string Empty = Status + "Content-Length: 0\r\n\r\n";
        private const string Chunked = Status + "Transfer-Encoding: chunked\r\n\r\n1\r\nA\r\n0\r\n";
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        /// <summary>
        /// A response that a limit of <see cref="AtLimit"/> just accepts. One the defaults accept shows that
        /// the limit can be lowered, one they refuse that it can be raised.
        /// </summary>
        public sealed class Scenario
        {
            private readonly string _name;

            internal Scenario(string name, bool acceptedByDefault, int atLimit, string wire, Action<StreamingOptions, int> set)
            {
                _name = name;
                AcceptedByDefault = acceptedByDefault;
                AtLimit = atLimit;
                Wire = wire;
                Set = set;
            }

            internal bool AcceptedByDefault { get; }
            internal int AtLimit { get; }
            internal string Wire { get; }
            internal Action<StreamingOptions, int> Set { get; }

            internal StreamingOptions With(int limit)
            {
                var options = new StreamingOptions();
                Set(options, limit);
                return options;
            }

            public override string ToString() => _name;
        }

        private static IEnumerable<Scenario> Scenarios()
        {
            Action<StreamingOptions, int> line = (o, v) => o.MaxHttp11FieldLineBytes = v;
            Action<StreamingOptions, int> header = (o, v) => o.MaxHttp11HeaderBytes = v;
            Action<StreamingOptions, int> trailer = (o, v) => o.MaxHttp11TrailerBytes = v;
            Action<StreamingOptions, int> interim = (o, v) => o.MaxHttp11InterimResponses = v;

            yield return new Scenario("FieldLine_Raised", false, 70000, Status + Line(70000) + "Content-Length: 0\r\n\r\n", line);
            yield return new Scenario("FieldLine_Lowered", true, 1000, Status + Line(1000) + "Content-Length: 0\r\n\r\n", line);
            yield return new Scenario("TrailerLine_Raised", false, 70000, Chunked + Line(70000) + "\r\n", (o, v) =>
            {
                o.MaxHttp11FieldLineBytes = v;
                o.MaxHttp11TrailerBytes = 100000; // the line alone is over the default section limit
            });
            yield return new Scenario("TrailerLine_Lowered", true, 1000, Chunked + Line(1000) + "\r\n", line);
            yield return new Scenario("Header_Raised", false, 150000, HeadOf(150000), header);
            yield return new Scenario("Header_Lowered", true, 3000, HeadOf(3000), header);
            yield return new Scenario("Trailer_Raised", false, 90000, Chunked + LinesOf(90000) + "\r\n", trailer);
            yield return new Scenario("Trailer_Lowered", true, 3000, Chunked + LinesOf(3000) + "\r\n", trailer);
            yield return new Scenario("Interim_Raised", false, 12, Repeat(EarlyHints, 12) + Empty, interim);
            yield return new Scenario("Interim_Lowered", true, 2, Repeat(EarlyHints, 2) + Empty, interim);
        }

        [TestCaseSource(nameof(Scenarios))]
        public void Limit_ReachesTheWholeTransport_AndOverLimitIsNotRetryable(Scenario scenario)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new CannedServer(scenario.Wire);

                await AssertAcceptedAsync(server, scenario.With(scenario.AtLimit));
                await AssertLimitExceededAsync(server, scenario.With(scenario.AtLimit - 1));

                if (scenario.AcceptedByDefault)
                    await AssertAcceptedAsync(server, new StreamingOptions());
                else
                    await AssertLimitExceededAsync(server, new StreamingOptions());
            }, Guard);
        }

        [Test]
        public void Defaults_AcceptWhatHttp2AcceptsByDefault()
        {
            var options = new StreamingOptions();
            Assert.AreEqual(new Http2Options().MaxHeaderListSize, options.MaxHttp11FieldLineBytes);
            Assert.AreEqual(new Http2Options().MaxHeaderListSize, options.MaxHttp11TrailerBytes);
            Assert.AreEqual(102400, options.MaxHttp11HeaderBytes);
            Assert.AreEqual(10, options.MaxHttp11InterimResponses);

            // One field as large as the HTTP/2 default allows (name + value + 32 = 64 KiB), as a header and
            // as a trailer. The old 8 KiB line limit refused both.
            var field = "a: " + new string('v', (64 * 1024) - 32 - 1) + "\r\n";
            AssertAsync.Run(async () =>
            {
                var response = await Http11TestResponse.ReadAsync(
                    Status + field + "Transfer-Encoding: chunked\r\n\r\n0\r\n" + field + "\r\n");
                Assert.AreEqual((64 * 1024) - 33, response.Headers.Get("a").Length);
                Assert.AreEqual((64 * 1024) - 33, response.Trailers.Get("a").Length);
            });
        }

        [Test]
        public void ExpectContinue_InterimLimit_CountsAcrossThe100([Values(3, 2)] int limit)
        {
            AssertAsync.Run(async () =>
            {
                // One hint, the 100 and one more hint: three interim heads around the body send.
                var stream = new Http11ExchangeTests.ScriptedDuplexStream();
                stream.Enqueue(EarlyHints + Continue + EarlyHints + Empty);

                await AssertExchangeAsync(
                    stream, new StreamingOptions { MaxHttp11InterimResponses = limit }, accepted: limit == 3);
            }, Guard);
        }

        [Test]
        public void ExpectContinue_HeaderLimit_AppliesToTheFirstAndTheFinalHead(
            [Values("", EarlyHints, Continue)] string interim,
            [Values(3000, 2999)] int limit)
        {
            AssertAsync.Run(async () =>
            {
                var stream = new Http11ExchangeTests.ScriptedDuplexStream();
                stream.Enqueue(interim + HeadOf(3000));

                await AssertExchangeAsync(
                    stream, new StreamingOptions { MaxHttp11HeaderBytes = limit }, accepted: limit == 3000);
            }, Guard);
        }

        [Test]
        public void EarlyResponseReadOverTls_AppliesTheHeaderLimit([Values(3000, 2999)] int limit)
        {
            AssertAsync.Run(async () =>
            {
                // A byte waiting on the connection's socket starts the head read between two body slices.
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await client.ConnectAsync(listener.LocalEndpoint);
                using var server = await listener.AcceptSocketAsync();
                listener.Stop();
                server.Send(new byte[1]);
                Assert.IsTrue(client.Poll(30_000_000, SelectMode.SelectRead));

                var stream = new Http11ExchangeTests.ScriptedDuplexStream();
                stream.Enqueue(HeadOf(3000));

                await AssertExchangeAsync(
                    stream,
                    new StreamingOptions
                    {
                        MaxHttp11HeaderBytes = limit,
                        SmallBufferedRequestThresholdBytes = 1,
                        DefaultStreamingSendBufferBytes = 1
                    },
                    accepted: limit == 3000,
                    expectContinue: false,
                    tlsSocket: client);
            }, Guard);
        }

        public enum SendFailurePath
        {
            OneShot,
            ContinueReceived,
            ContinueWaitExpired
        }

        [Test]
        public void SendFailure_ThenOverLimitHead_ReportsTheLimitNotTheRetryableSendFailure([Values] SendFailurePath path)
        {
            const string rejection = "HTTP/1.1 413 Too Large\r\n";
            AssertAsync.Run(async () =>
            {
                bool waitExpires = path == SendFailurePath.ContinueWaitExpired;
                var stream = new Http11ExchangeTests.ScriptedDuplexStream();
                if (!waitExpires)
                    stream.Enqueue((path == SendFailurePath.ContinueReceived ? Continue : "") + rejection + Line(2000) + "\r\n");

                stream.FailWritesAfterFlushes(
                    path == SendFailurePath.OneShot ? 0 : 1,
                    new IOException("broken pipe", new SocketException((int)SocketError.ConnectionReset)));

                // The exchange reads the body only once the expect wait expired: the head arrives then.
                var body = waitExpires
                    ? new HookedBodyStream(() => stream.Enqueue(rejection + Line(2000) + "\r\n"))
                    : null;
                await AssertExchangeAsync(
                    stream,
                    new StreamingOptions { MaxHttp11FieldLineBytes = 1000 },
                    accepted: false,
                    expectContinue: path != SendFailurePath.OneShot,
                    body: body,
                    expectContinueTimeoutMs: waitExpires ? 500 : 30000);
                Assert.IsTrue(body == null || body.WasRead);
            }, Guard);
        }

        [Test]
        public void StatusLine_CountsAgainstBothHeadLimits()
        {
            var wire = "HTTP/1.1 200 " + new string('r', 87) + "\r\n\r\n"; // a 100-byte line
            AssertAsync.Run(async () =>
            {
                using var accepted = await ParseHeadAsync(
                    wire, new StreamingOptions { MaxHttp11FieldLineBytes = 100, MaxHttp11HeaderBytes = 102 });
                Assert.AreEqual(200, accepted.StatusCode);
            });

            foreach (var options in new[]
                     {
                         new StreamingOptions { MaxHttp11FieldLineBytes = 99 },
                         new StreamingOptions { MaxHttp11HeaderBytes = 101 }
                     })
            {
                var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseHeadAsync(wire, options));
                Assert.AreEqual(Http11FailureKind.LimitExceeded, ex.Kind);
            }
        }

        [Test]
        public void UnfinishedLine_FailsAtTheHeadOrTrailerLimit_WhenItIsBelowTheLineLimit()
        {
            AssertAsync.Run(async () =>
            {
                // The line never ends: a client that buffered it up to the line limit would report a truncated response.
                using (var server = new CannedServer(Status + "a:" + new string('v', 2000)))
                    await AssertLimitExceededAsync(server, new StreamingOptions { MaxHttp11HeaderBytes = 1000 });
                using (var server = new CannedServer(Chunked + "a:" + new string('v', 2000)))
                    await AssertLimitExceededAsync(server, new StreamingOptions { MaxHttp11TrailerBytes = 1000 });
            }, Guard);
        }

        [Test]
        public void ValuesThatRemoveABound_AreRejected()
        {
            var options = new StreamingOptions();
            foreach (var value in new[] { int.MinValue, -1, 0, (4 * 1024 * 1024) + 1, int.MaxValue })
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxHttp11FieldLineBytes = value);
                Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxHttp11HeaderBytes = value);
                Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxHttp11TrailerBytes = value);
            }

            foreach (var value in new[] { int.MinValue, -1, 0, 101, int.MaxValue })
                Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxHttp11InterimResponses = value);

            Assert.IsTrue(options.IsDefault(), "a rejected value configures nothing");
        }

        [Test]
        public void Clone_CopiesEveryLimit()
        {
            var clone = new StreamingOptions
            {
                MaxHttp11FieldLineBytes = 1,
                MaxHttp11HeaderBytes = 4 * 1024 * 1024,
                MaxHttp11TrailerBytes = 3,
                MaxHttp11InterimResponses = 100
            }.Clone();

            Assert.AreEqual(1, clone.MaxHttp11FieldLineBytes);
            Assert.AreEqual(4 * 1024 * 1024, clone.MaxHttp11HeaderBytes);
            Assert.AreEqual(3, clone.MaxHttp11TrailerBytes);
            Assert.AreEqual(100, clone.MaxHttp11InterimResponses);
        }

        // --- Helpers ---

        private static async Task AssertAcceptedAsync(CannedServer server, StreamingOptions options)
        {
            using var client = CreateClient(options);
            using var response = await client.Get(server.Url).SendBufferedAsync();
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        private static async Task AssertLimitExceededAsync(CannedServer server, StreamingOptions options)
        {
            using var client = CreateClient(options);
            try
            {
                using var response = await client.Get(server.Url).SendBufferedAsync();
            }
            catch (UHttpException ex)
            {
                Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type, ex.ToString());
                Assert.IsFalse(ex.HttpError.IsRetryable());
                return;
            }

            Assert.Fail("Expected the response to exceed the limit.");
        }

        private static UHttpClient CreateClient(StreamingOptions options) =>
            new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = new RawSocketTransport(
                    pool: null,
                    tlsBackend: TlsBackend.Auto,
                    http2Options: new Http2Options(),
                    streamingOptions: options),
                DisposeTransport = true
            });

        private static async Task AssertExchangeAsync(
            Http11ExchangeTests.ScriptedDuplexStream stream,
            StreamingOptions options,
            bool accepted,
            bool expectContinue = true,
            Socket tlsSocket = null,
            Stream body = null,
            int expectContinueTimeoutMs = 30000)
        {
            options.ExpectContinueTimeoutMs = expectContinueTimeoutMs;
            var request = new UHttpRequest(HttpMethod.POST, new Uri("http://example.test/upload"));
            request = body == null ? request.WithBody("body") : request.WithStreamBody(body, body.Length);
            if (expectContinue)
                request = request.WithExpectContinue();

            try
            {
                using var head = await Http11ExchangeRunner.SendAsync(
                    stream,
                    new BufferedStreamReader(stream),
                    request,
                    new Http11ExchangeOptions(options, earlyResponseSocket: tlsSocket, earlyResponseOverTls: tlsSocket != null),
                    new RequestContext(request),
                    new Http11RequestWriteState(),
                    CancellationToken.None);
                Assert.IsTrue(accepted, "Expected the head to exceed the limit.");
                Assert.AreEqual(200, head.StatusCode);
            }
            catch (Http11ResponseException ex)
            {
                Assert.IsFalse(accepted, ex.ToString());
                Assert.AreEqual(Http11FailureKind.LimitExceeded, ex.Kind);
            }
        }

        private static async Task<ParsedResponseHead> ParseHeadAsync(string wire, StreamingOptions options)
        {
            using var stream = new MemoryStream(Encoding.ASCII.GetBytes(wire), writable: false);
            return await Http11ResponseParser.ParseHeadAsync(
                stream, HttpMethod.HEAD, CancellationToken.None, options: options);
        }

        /// <summary>One field line of <paramref name="bytes"/> bytes, plus its CRLF.</summary>
        private static string Line(int bytes) => "a:" + new string('v', bytes - 2) + "\r\n";

        /// <summary>Field lines of <paramref name="bytes"/> wire bytes, CRLFs included, each at most 1002 bytes long.</summary>
        private static string LinesOf(int bytes)
        {
            var sb = new StringBuilder(bytes);
            for (int left = bytes; left > 0;)
            {
                int next = left >= 1500 ? 1000 : left > 1000 ? 500 : left;
                sb.Append(Line(next - 2));
                left -= next;
            }

            return sb.ToString();
        }

        /// <summary>A complete response without a body whose head is charged <paramref name="bytes"/> bytes.</summary>
        private static string HeadOf(int bytes)
        {
            const string length = "Content-Length: 0\r\n";
            return Status + length + LinesOf(bytes - Status.Length - length.Length) + "\r\n";
        }

        private static string Repeat(string value, int count) => new StringBuilder().Insert(0, value, count).ToString();

        /// <summary>A four-byte request body that runs a hook before its first read.</summary>
        private sealed class HookedBodyStream : MemoryStream
        {
            private readonly Action _onFirstRead;

            internal HookedBodyStream(Action onFirstRead)
                : base(Encoding.ASCII.GetBytes("body"), writable: false)
            {
                _onFirstRead = onFirstRead;
            }

            internal bool WasRead { get; private set; }

            // The async overloads of a derived MemoryStream all end here.
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (!WasRead)
                {
                    WasRead = true;
                    _onFirstRead();
                }

                return base.Read(buffer, offset, count);
            }
        }

        /// <summary>Loopback server that answers one request per connection with the same bytes, then closes.</summary>
        private sealed class CannedServer : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly byte[] _response;

            internal CannedServer(string response)
            {
                _response = Encoding.ASCII.GetBytes(response);
                _listener.Start();
                Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
                _ = AcceptLoopAsync();
            }

            internal string Url { get; }

            private async Task AcceptLoopAsync()
            {
                while (true)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException || ex is SocketException)
                    {
                        return; // the test ended
                    }

                    await AnswerAsync(client).ConfigureAwait(false);
                }
            }

            private async Task AnswerAsync(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        await ReadRequestHeadAsync(stream).ConfigureAwait(false);
                        await stream.WriteAsync(_response, 0, _response.Length).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        // The client closed the connection at its limit; the assertions observe the outcome.
                    }
                }
            }

            private static async Task ReadRequestHeadAsync(Stream stream)
            {
                var one = new byte[1];
                int matched = 0;
                while (matched < 4 && await stream.ReadAsync(one, 0, 1).ConfigureAwait(false) == 1)
                    matched = one[0] == "\r\n\r\n"[matched] ? matched + 1 : one[0] == '\r' ? 1 : 0;
            }

            public void Dispose() => _listener.Stop();
        }
    }
}
