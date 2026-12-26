using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #707: <see cref="Http2Options.Enabled"/> controls the ALPN offer and the use of HTTP/2, direct and through
    /// CONNECT; HTTP_1_1_REQUIRED (RFC 9113 Section 7) moves the refused request and the origin to HTTP/1.1.
    /// The loopback origin serves plaintext behind a TLS stand-in that records each ALPN offer.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        [Test]
        public void Http2Switch_Off_OffersOnlyHttp11([Values] bool viaProxy, [Values] bool providerReportsH2)
        {
            RunProtocolTest(viaProxy, SwitchedOff(), RefuseNothingAsync, async (origin, ct) =>
            {
                origin.ReportH2Always = providerReportsH2;
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/one", null, ct), "http/1.1 GET /one");
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/two", null, ct), "http/1.1 GET /two");

                origin.AssertOffers(AlpnProtocols.Http11Only);
                Assert.AreEqual(0, origin.Http2Requests.Count);
            });
        }

        [Test]
        public void Http2Switch_Off_StaleRetryOffersOnlyHttp11([Values] bool viaProxy)
        {
            RunProtocolTest(viaProxy, SwitchedOff(), RefuseNothingAsync, async (origin, ct) =>
            {
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/one", null, ct), "http/1.1 GET /one");
                origin.CloseOnPath = "/two";
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/two", null, ct), "http/1.1 GET /two");

                origin.AssertOffers(AlpnProtocols.Http11Only, AlpnProtocols.Http11Only);
            });
        }

        [Test]
        public void Http2Switch_Default_IsOn_AndIsCopied()
        {
            Assert.IsTrue(new Http2Options().Enabled);
            Assert.IsFalse(new Http2Options { Enabled = false }.Clone().Enabled);
            RunProtocolTest(viaProxy: false, new Http2Options(), RefuseNothingAsync, async (origin, ct) =>
            {
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/one", null, ct), "GET /one");
                origin.AssertOffers(AlpnProtocols.H2AndHttp11);
            });
        }

        [Test]
        public void Http11Required_Reset_ReplaysIdempotentOverHttp11AndRemembersOrigin([Values] bool viaProxy)
        {
            RunProtocolTest(viaProxy, TunnelHttp2(), ResetAsync, async (origin, ct) =>
            {
                await AssertBodyAsync(
                    origin.SendAsync(HttpMethod.PUT, "/one", Upload("data"), ct, out var context),
                    "http/1.1 PUT /one data");
                Assert.AreEqual(1, context.Timeline.Count(e => e.Name == "TransportH2Http11RequiredRetry"));
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/two", null, ct), "http/1.1 GET /two");

                // The second request reuses the HTTP/1.1 connection of the replay.
                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.Http11Only);
                CollectionAssert.AreEqual(new[] { "PUT /one" }, origin.Http2Requests.ToArray());
            });
        }

        /// <summary>
        /// A reset with this code does not say that the request was not processed (RFC 9113 Section 8.7), so a
        /// POST is not sent twice (RFC 9110 Section 9.2.2); the next request already uses HTTP/1.1.
        /// </summary>
        [Test]
        public void Http11Required_Reset_FailsNonIdempotentAndRemembersOrigin([Values] bool viaProxy)
        {
            RunProtocolTest(viaProxy, TunnelHttp2(), ResetAsync, async (origin, ct) =>
            {
                await AssertNetworkErrorAsync(origin.SendAsync(HttpMethod.POST, "/one", Upload("data"), ct));
                Assert.AreEqual(0, origin.Http11Requests.Count, "the POST must not be replayed");
                await AssertBodyAsync(
                    origin.SendAsync(HttpMethod.POST, "/two", Upload("data"), ct), "http/1.1 POST /two data");

                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.Http11Only);
            });
        }

        [Test]
        public void Http11Required_GoAway_ReplaysUnprocessedPostOverHttp11([Values] bool viaProxy)
        {
            RunProtocolTest(viaProxy, TunnelHttp2(), GoAwayUnprocessedAsync, async (origin, ct) =>
            {
                await AssertBodyAsync(
                    origin.SendAsync(HttpMethod.POST, "/one", Upload("data"), ct), "http/1.1 POST /one data");
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/two", null, ct), "http/1.1 GET /two");

                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.Http11Only);
                CollectionAssert.AreEqual(new[] { "POST /one" }, origin.Http2Requests.ToArray());
            });
        }

        [Test]
        public void Http11Required_NonReplayableBody_FailsWithoutReplay([Values] bool goAway)
        {
            Func<Http2FrameCodec, ObservedRequest, CancellationToken, Task> refuse = ResetAsync;
            if (goAway)
                refuse = GoAwayUnprocessedAsync;
            RunProtocolTest(viaProxy: false, new Http2Options(), refuse, async (origin, ct) =>
            {
                using var body = new NonSeekableBody(Encoding.ASCII.GetBytes("data"));
                await AssertNetworkErrorAsync(origin.SendAsync(
                    HttpMethod.PUT, "/one", r => r.WithStreamBody(body, 4, leaveOpen: true), ct));
                Assert.AreEqual(0, origin.Http11Requests.Count, "a one-shot body must not be sent again");
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/two", null, ct), "http/1.1 GET /two");

                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.Http11Only);
            });
        }

        /// <summary>The GOAWAY covers the request, which is answered: no failure, but the origin is remembered.</summary>
        [Test]
        public void Http11Required_GoAwayAfterAnsweredRequest_NextRequestUsesHttp11([Values] bool viaProxy)
        {
            RunProtocolTest(viaProxy, TunnelHttp2(), async (codec, request, ct) =>
            {
                await codec.WriteFrameAsync(GoAway(request.StreamId, Http2ErrorCode.Http11Required), ct);
                await RespondAsync(codec, request, ct);
            }, async (origin, ct) =>
            {
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/one", null, ct), "GET /one");
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/two", null, ct), "http/1.1 GET /two");

                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.Http11Only);
            });
        }

        /// <summary>
        /// With one stream allowed, a POST waits behind the stream that is reset: it was not sent, so it goes
        /// out over HTTP/1.1 (and also when it comes too late to wait).
        /// </summary>
        [Test]
        public void Http11Required_Reset_MovesQueuedRequestToHttp11()
        {
            var firstArrived = NewSignal();
            var releaseReset = NewSignal();
            RunProtocolTest(viaProxy: false, new Http2Options(), async (codec, request, ct) =>
            {
                if (request.Path == "/warm")
                {
                    await RespondAsync(codec, request, ct);
                    return;
                }

                firstArrived.TrySetResult(true);
                await releaseReset.Task;
                await ResetAsync(codec, request, ct);
            }, async (origin, ct) =>
            {
                origin.MaxConcurrentStreams = 1;
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/warm", null, ct), "GET /warm");
                var first = origin.SendAsync(HttpMethod.GET, "/first", null, ct);
                await firstArrived.Task;
                var queued = origin.SendAsync(HttpMethod.POST, "/queued", Upload("data"), ct, out var context);
                while (!HasEvent(context, "TransportH2Reuse"))
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Yield();
                }

                releaseReset.TrySetResult(true);
                await AssertBodyAsync(first, "http/1.1 GET /first");
                await AssertBodyAsync(queued, "http/1.1 POST /queued data");
                CollectionAssert.AreEqual(new[] { "GET /warm", "GET /first" }, origin.Http2Requests.ToArray());
            });
        }

        /// <summary>Only the refused stream ends (RFC 9113 Section 5.4.2): the other one finishes over HTTP/2.</summary>
        [Test]
        public void Http11Required_Reset_OtherStreamFinishesOnHttp2()
        {
            ObservedRequest held = null;
            var heldArrived = NewSignal();
            RunProtocolTest(viaProxy: false, new Http2Options(), async (codec, request, ct) =>
            {
                if (request.Path == "/held")
                {
                    held = request;
                    heldArrived.TrySetResult(true);
                    return;
                }

                await ResetAsync(codec, request, ct);
                await RespondAsync(codec, held, ct);
            }, async (origin, ct) =>
            {
                var heldResponse = origin.SendAsync(HttpMethod.GET, "/held", null, ct);
                await heldArrived.Task;
                await AssertBodyAsync(origin.SendAsync(HttpMethod.GET, "/refused", null, ct), "http/1.1 GET /refused");
                await AssertBodyAsync(heldResponse, "GET /held");

                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.Http11Only);
            });
        }

        [Test]
        public void ShouldRetryH2Request_Http11Required_AppliesMethodRuleWhateverTheAttempt()
        {
            var put = new UHttpRequest(HttpMethod.PUT, new Uri("https://example.com/"), body: new byte[] { 1 });
            var post = new UHttpRequest(HttpMethod.POST, new Uri("https://example.com/"), body: new byte[] { 1 });
            var error = new UHttpError(UHttpErrorType.NetworkError, "HTTP/1.1 required");
            var reset = new Http2RetryableRequestException(error, requestNotProcessed: false, http11Required: true);
            var unprocessed = new Http2RetryableRequestException(error, requestNotProcessed: true, http11Required: true);

            int afterRefusals = RawSocketTransport.MaxH2UnprocessedRetries;
            Assert.IsTrue(RawSocketTransport.ShouldRetryH2Request(reset, put, afterRefusals, CancellationToken.None));
            Assert.IsFalse(RawSocketTransport.ShouldRetryH2Request(reset, post, 0, CancellationToken.None));
            Assert.IsTrue(RawSocketTransport.ShouldRetryH2Request(unprocessed, post, afterRefusals, CancellationToken.None));
        }

        [Test]
        public void Http11Required_RememberedOrigins_AreBounded()
        {
            using var manager = new Http2ConnectionManager(new Http2Options(), new StreamingOptions());
            Assert.IsFalse(manager.RequiresHttp11("host-0.example", 443));

            for (int i = 0; i < Http2ConnectionManager.MaxRememberedHttp11Origins; i++)
                manager.RememberHttp11Required($"host-{i}.example", 443);
            manager.RememberHttp11Required("HOST-0.example", 443);
            Assert.IsTrue(manager.RequiresHttp11("host-0.example", 443), "a known origin does not clear the full set");
            Assert.IsFalse(manager.RequiresHttp11("host-0.example", 8443), "the port is part of the origin");

            manager.RememberHttp11Required("one-more.example", 443);
            Assert.IsTrue(manager.RequiresHttp11("one-more.example", 443));
            Assert.IsFalse(manager.RequiresHttp11("host-0.example", 443), "the full set is cleared, not grown");
        }

        // --- Harness ---

        /// <summary>The switch wins over the tunnel option.</summary>
        private static Http2Options SwitchedOff() =>
            new Http2Options { Enabled = false, EnableHttp2ThroughConnectTunnels = true };

        private static Http2Options TunnelHttp2() => new Http2Options { EnableHttp2ThroughConnectTunnels = true };

        private static Task RefuseNothingAsync(Http2FrameCodec codec, ObservedRequest request, CancellationToken ct) =>
            RespondAsync(codec, request, ct);

        private static Task ResetAsync(Http2FrameCodec codec, ObservedRequest request, CancellationToken ct) =>
            codec.WriteFrameAsync(RstStream(request.StreamId, Http2ErrorCode.Http11Required), ct);

        private static Task GoAwayUnprocessedAsync(Http2FrameCodec codec, ObservedRequest request, CancellationToken ct) =>
            codec.WriteFrameAsync(GoAway(0, Http2ErrorCode.Http11Required), ct);

        private static Func<UHttpRequest, UHttpRequest> Upload(string body) => request => request.WithBody(body);

        private static void RunProtocolTest(
            bool viaProxy,
            Http2Options options,
            Func<Http2FrameCodec, ObservedRequest, CancellationToken, Task> onHttp2,
            Func<ProtocolOrigin, CancellationToken, Task> body)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                options.PingInterval = TimeSpan.Zero;
                using var origin = new ProtocolOrigin(viaProxy, options, onHttp2);
                await body(origin, cts.Token);
            });
        }

        private static async Task AssertBodyAsync(Task<UHttpResponse> send, string expected)
        {
            using var response = await send;
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(expected, response.GetBodyAsString());
        }

        private static async Task AssertNetworkErrorAsync(Task<UHttpResponse> send)
        {
            UHttpException failure = null;
            try
            {
                using var response = await send;
            }
            catch (UHttpException ex)
            {
                failure = ex;
            }

            Assert.IsNotNull(failure, "the request must fail");
            Assert.AreEqual(UHttpErrorType.NetworkError, failure.HttpError.Type);
        }

        /// <summary>
        /// A loopback origin, or a CONNECT proxy that is the origin itself: it speaks what the client
        /// speaks. The HTTP/1.1 body is "http/1.1 METHOD path body"; <c>onHttp2</c> answers HTTP/2 requests.
        /// </summary>
        private sealed class ProtocolOrigin : IDisposable
        {
            private readonly bool _viaProxy;
            private readonly Func<Http2FrameCodec, ObservedRequest, CancellationToken, Task> _onHttp2;
            private readonly TcpListener _listener;
            private readonly int _port;
            private readonly TcpConnectionPool _pool;
            private readonly RawSocketTransport _transport;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly ConcurrentBag<TcpClient> _clients = new ConcurrentBag<TcpClient>();
            private readonly ConcurrentQueue<string[]> _offers = new ConcurrentQueue<string[]>();
            private string _closeOnPath;

            public ProtocolOrigin(
                bool viaProxy,
                Http2Options options,
                Func<Http2FrameCodec, ObservedRequest, CancellationToken, Task> onHttp2)
            {
                _viaProxy = viaProxy;
                _onHttp2 = onHttp2;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = AcceptLoopAsync(); // ends when Dispose stops the listener
                _pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(tlsProviderResolver: _ => new OfferRecordingTlsProvider(this)),
                    tlsBackend: TlsBackend.SslStream);
                _transport = new RawSocketTransport(_pool, TlsBackend.SslStream, options);
            }

            public ConcurrentQueue<string> Http2Requests { get; } = new ConcurrentQueue<string>();
            public ConcurrentQueue<string> Http11Requests { get; } = new ConcurrentQueue<string>();

            /// <summary>The TLS stand-in reports h2 whatever was offered.</summary>
            public bool ReportH2Always { get; set; }

            /// <summary>The server's SETTINGS_MAX_CONCURRENT_STREAMS, when set before the first request.</summary>
            public int? MaxConcurrentStreams { get; set; }

            /// <summary>
            /// When set, HTTP/2 requests go to <c>onHttp2</c> once their DATA frames carried this many bytes,
            /// with no body; the server grants no window beyond the default 65535 bytes.
            /// </summary>
            public int? AnswerAfterBodyBytes { get; set; }

            /// <summary>When set, a client write on an HTTP/2 connection blocks after this many bytes until the close.</summary>
            public int? BlockHttp2WritesAfter { get; set; }

            /// <summary>The first HTTP/1.1 request for this path gets a closed connection instead of a response.</summary>
            public string CloseOnPath
            {
                set => Volatile.Write(ref _closeOnPath, value);
            }

            public void AssertOffers(params string[][] expected)
            {
                CollectionAssert.AreEqual(
                    expected.Select(o => string.Join(",", o)).ToArray(),
                    _offers.Select(o => string.Join(",", o)).ToArray(),
                    "the ALPN offer of each TLS handshake");
            }

            public Task<UHttpResponse> SendAsync(
                HttpMethod method, string path, Func<UHttpRequest, UHttpRequest> configure, CancellationToken ct) =>
                SendAsync(method, path, configure, ct, out _);

            public Task<UHttpResponse> SendAsync(
                HttpMethod method,
                string path,
                Func<UHttpRequest, UHttpRequest> configure,
                CancellationToken ct,
                out RequestContext context)
            {
                Dictionary<string, object> metadata = null;
                if (_viaProxy)
                {
                    metadata = new Dictionary<string, object>
                    {
                        [RequestMetadataKeys.AllowCleartext] = true,
                        [RequestMetadataKeys.ProxySettings] = new ProxySettings
                        {
                            Address = new Uri($"http://127.0.0.1:{_port}"),
                            UseEnvironmentVariables = false
                        }
                    };
                }

                var host = _viaProxy ? "origin.example" : $"127.0.0.1:{_port}";
                var request = new UHttpRequest(method, new Uri($"https://{host}{path}"), metadata: metadata);
                if (configure != null)
                    request = configure(request);
                context = new RequestContext(request);
                return TransportDispatchHelper.CollectResponseAsync(_transport.DispatchAsync, request, context, ct);
            }

            private async Task AcceptLoopAsync()
            {
                while (true)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch (Exception)
                    {
                        return; // listener stopped
                    }

                    _clients.Add(client);
                    _ = ServeClientAsync(client);
                }
            }

            private async Task ServeClientAsync(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    if (_viaProxy)
                    {
                        await ReadHeadAsync(stream);
                        await WriteAsync(stream, "HTTP/1.1 200 Connection Established\r\n\r\n");
                    }

                    var line = await ReadLineAsync(stream);
                    if (line == "PRI * HTTP/2.0")
                        await ServeHttp2Async(stream);
                    else
                        await ServeHttp11Async(stream, line);
                }
                catch (Exception)
                {
                    // The client closed the connection, or the test is over.
                }
                finally
                {
                    client.Close();
                }
            }

            private async Task ServeHttp2Async(Stream stream)
            {
                await ReadBytesAsync(stream, 8); // the rest of the preface: "\r\nSM\r\n\r\n"
                var codec = new Http2FrameCodec(stream);
                await codec.ReadFrameAsync(16384, _cts.Token);
                int limit = MaxConcurrentStreams ?? 0;
                var settings = limit == 0
                    ? Array.Empty<byte>()
                    : new byte[] { 0, (byte)Http2SettingId.MaxConcurrentStreams, 0, 0, 0, (byte)limit };
                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Settings,
                    Payload = settings,
                    Length = settings.Length
                }, _cts.Token);
                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Settings,
                    Flags = Http2FrameFlags.Ack,
                    Payload = Array.Empty<byte>()
                }, _cts.Token);
                Task Answer(Http2FrameCodec c, ObservedRequest request)
                {
                    Http2Requests.Enqueue($"{request.Method} {request.Path}");
                    return _onHttp2(c, request, _cts.Token);
                }

                if (AnswerAfterBodyBytes.HasValue)
                    await ServeUploadsAsync(codec, AnswerAfterBodyBytes.Value, Answer, _cts.Token);
                else
                    await ServeAsync(codec, Answer, _cts.Token);
            }

            private async Task ServeHttp11Async(Stream stream, string requestLine)
            {
                while (true)
                {
                    int length = await ReadHeadAsync(stream);
                    var body = Encoding.ASCII.GetString(await ReadBytesAsync(stream, length));
                    var target = requestLine.Substring(0, requestLine.LastIndexOf(' '));
                    var path = target.Substring(target.IndexOf(' ') + 1);
                    if (Volatile.Read(ref _closeOnPath) == path)
                    {
                        Volatile.Write(ref _closeOnPath, null);
                        return;
                    }

                    Http11Requests.Enqueue(target);
                    var reply = "http/1.1 " + (body.Length == 0 ? target : target + " " + body);
                    await WriteAsync(stream, $"HTTP/1.1 200 OK\r\nContent-Length: {reply.Length}\r\n\r\n{reply}");
                    requestLine = await ReadLineAsync(stream);
                }
            }

            /// <summary>Reads up to the empty line; returns the Content-Length (0: none).</summary>
            private async Task<int> ReadHeadAsync(Stream stream)
            {
                int length = 0;
                string line;
                while ((line = await ReadLineAsync(stream)).Length != 0)
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(line.Substring("Content-Length:".Length).Trim());
                }

                return length;
            }

            private async Task<string> ReadLineAsync(Stream stream)
            {
                var line = new StringBuilder();
                while (true)
                {
                    char c = (char)(await ReadBytesAsync(stream, 1))[0];
                    if (c == '\n')
                        return line.ToString();
                    if (c != '\r')
                        line.Append(c);
                }
            }

            private async Task<byte[]> ReadBytesAsync(Stream stream, int count)
            {
                var buffer = new byte[count];
                int read = 0;
                while (read < count)
                {
                    int n = await stream.ReadAsync(buffer, read, count - read, _cts.Token);
                    if (n == 0)
                        throw new IOException("closed");
                    read += n;
                }

                return buffer;
            }

            private Task WriteAsync(Stream stream, string text)
            {
                var bytes = Encoding.ASCII.GetBytes(text);
                return stream.WriteAsync(bytes, 0, bytes.Length, _cts.Token);
            }

            public void Dispose()
            {
                _transport.Dispose();
                _pool.Dispose();
                _cts.Cancel();
                _listener.Stop();
                foreach (var client in _clients)
                    client.Close();
                _cts.Dispose();
            }

            private sealed class OfferRecordingTlsProvider : ITlsProvider
            {
                private readonly ProtocolOrigin _origin;

                public OfferRecordingTlsProvider(ProtocolOrigin origin)
                {
                    _origin = origin;
                }

                public string ProviderName => "OfferRecordingTls";

                public bool IsAlpnSupported() => true;

                public Task<TlsResult> WrapAsync(
                    Stream innerStream, string host, string[] alpnProtocols, CancellationToken ct)
                {
                    _origin._offers.Enqueue(alpnProtocols);
                    var negotiated = _origin.ReportH2Always || alpnProtocols.Contains("h2") ? "h2" : "http/1.1";
                    if (negotiated == "h2" && _origin.BlockHttp2WritesAfter.HasValue)
                        innerStream = new BlockingWriteStream(innerStream, _origin.BlockHttp2WritesAfter.Value);
                    return Task.FromResult(new TlsResult(innerStream, negotiated, "1.3", providerName: ProviderName));
                }
            }
        }
    }
}
