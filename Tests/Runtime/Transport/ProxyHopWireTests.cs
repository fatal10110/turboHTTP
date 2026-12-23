using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// The exact bytes of each proxy hop (#834): <c>Proxy-Authorization</c> only on the hop to the proxy,
    /// the origin's <c>Authorization</c> never in a CONNECT (RFC 9110 sections 9.3.6 and 11.7.2), and the
    /// caller's request never modified.
    /// </summary>
    [TestFixture]
    public class ProxyHopWireTests
    {
        private const string CallerProxyAuthorization = "Basic Y2FsbGVyOnN1cHBsaWVk";
        private const string OriginAuthorization = "Bearer origin-token";
        private const string ProxyBasic = "Basic YWxpY2U6c2VjcmV0LWE="; // alice:secret-a
        private const string Ok = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";
        private const string Basic407 =
            "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"p\"\r\nContent-Length: 0\r\n\r\n";

        // The caller's field goes out nowhere; the transport's own value takes its place in the order.
        [Test]
        public void Forwarded_CallerProxyAuthorization_ReplacedInPlaceAfterChallenge()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var proxy = new RecordingProxy(Basic407, Ok, Ok);
                using var transport = new RawSocketTransport();
                var request = Request("http://example.com/a?q=1", proxy.Settings())
                    .WithHeader("X-First", "1")
                    .WithHeader("Proxy-Authorization", CallerProxyAuthorization)
                    .WithHeader("Authorization", OriginAuthorization);

                await SendAsync(transport, request, cts.Token);
                await SendAsync(transport, request, cts.Token);

                Assert.AreEqual(3, proxy.Heads.Count);
                Assert.AreEqual(
                    ForwardedHead("X-First: 1\r\nAuthorization: " + OriginAuthorization + "\r\n"),
                    proxy.Heads[0]);
                var authenticated = ForwardedHead(
                    "X-First: 1\r\nProxy-Authorization: " + ProxyBasic + "\r\nAuthorization: " + OriginAuthorization + "\r\n");
                Assert.AreEqual(authenticated, proxy.Heads[1], "the answer to the 407");
                Assert.AreEqual(authenticated, proxy.Heads[2], "the preemptive credential");
                Assert.AreEqual(CallerProxyAuthorization, request.Headers.Get("Proxy-Authorization"));
                Assert.IsFalse(request.Metadata.ContainsKey(RequestMetadataKeys.ProxyAbsoluteForm));
            });
        }

        [Test]
        public void Forwarded_Credentials_FollowTheCallerFields()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var proxy = new RecordingProxy(Basic407, Ok);
                using var transport = new RawSocketTransport();
                var request = Request("http://example.com/a?q=1", proxy.Settings())
                    .WithHeader("Host", "other.example")
                    .WithHeader("X-First", "1");

                await SendAsync(transport, request, cts.Token);

                Assert.AreEqual(ForwardedHead("X-First: 1\r\n"), proxy.Heads[0]);
                Assert.AreEqual(ForwardedHead("X-First: 1\r\nProxy-Authorization: " + ProxyBasic + "\r\n"), proxy.Heads[1]);
            });
        }

        // The body path writes its head on its own code path (Expect: 100-continue).
        [Test]
        public void Forwarded_ExpectContinue_HeadIsAbsoluteFormWithoutCallerProxyAuthorization()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var proxy = new RecordingProxy("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                using var transport = new RawSocketTransport();
                var request = TestHelpers.AllowLoopbackCleartext(
                        new UHttpRequest(HttpMethod.POST, new Uri("http://example.com/up"), body: Encoding.ASCII.GetBytes("payload")))
                    .WithMetadata(RequestMetadataKeys.AllowCleartext, true)
                    .WithMetadata(RequestMetadataKeys.ProxySettings, proxy.Settings())
                    .WithHeader("Proxy-Authorization", CallerProxyAuthorization)
                    .WithExpectContinue();

                await SendAsync(transport, request, cts.Token, HttpStatusCode.Forbidden);

                StringAssert.StartsWith("POST http://example.com/up HTTP/1.1\r\nHost: example.com\r\n", proxy.Heads[0]);
                StringAssert.Contains("Expect: 100-continue\r\n", proxy.Heads[0]);
                StringAssert.DoesNotContain("Proxy-Authorization", proxy.Heads[0]);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Connect_NeverCarriesOriginFields(bool reconnectAfterChallenge)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var challenge = reconnectAfterChallenge
                    ? Basic407.Replace("Content-Length: 0\r\n", "Content-Length: 0\r\nConnection: close\r\n")
                    : Basic407;
                using var proxy = new RecordingProxy(
                    challenge, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                using var transport = new RawSocketTransport();
                var request = Request("https://example.com/a", proxy.Settings())
                    .WithHeader("Authorization", OriginAuthorization)
                    .WithHeader("Cookie", "sid=1")
                    .WithHeader("Proxy-Authorization", CallerProxyAuthorization);

                try
                {
                    await SendAsync(transport, request, cts.Token);
                    Assert.Fail("The proxy refused the tunnel.");
                }
                catch (UHttpException)
                {
                    // Expected: CONNECT was answered with 403.
                }

                const string connect =
                    "CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\nConnection: keep-alive\r\n";
                Assert.AreEqual(2, proxy.Heads.Count);
                Assert.AreEqual(connect + "\r\n", proxy.Heads[0]);
                Assert.AreEqual(connect + "Proxy-Authorization: " + ProxyBasic + "\r\n\r\n", proxy.Heads[1]);
            });
        }

        [Test]
        public void Http11Tunnel_OriginForm_WithoutProxyAuthorization()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var settings = Credentialed(3128);
                using var tunnel = new Tunnel(settings, "http/1.1", http2: false);
                var origin = ReadHeadAsync(tunnel.Origin, cts.Token);
                var request = Request("https://example.com/a?q=1", settings)
                    .WithMetadata(RequestMetadataKeys.ProxyAbsoluteForm, true) // never honoured inside a tunnel
                    .WithHeader("Authorization", OriginAuthorization)
                    .WithHeader("Proxy-Authorization", CallerProxyAuthorization)
                    .WithHeader("X-Last", "1");

                var send = SendAsync(tunnel.Transport, request, cts.Token);
                var head = await origin;
                await WriteAsync(tunnel.Origin, Ok, cts.Token);
                await send;

                StringAssert.StartsWith(
                    "GET /a?q=1 HTTP/1.1\r\nHost: example.com\r\nAuthorization: " + OriginAuthorization + "\r\nX-Last: 1\r\n",
                    head);
                StringAssert.DoesNotContain("Proxy-Authorization", head);
                Assert.AreEqual(CallerProxyAuthorization, request.Headers.Get("Proxy-Authorization"));
            });
        }

        // The hand-off of a new tunnel (first request) and the reuse of the published connection (second).
        [Test]
        public void Http2Tunnel_HandOffAndReuse_WithoutProxyAuthorization()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var settings = Credentialed(3128);
                using var tunnel = new Tunnel(settings, "h2", http2: true);
                var origin = ServeHttp2Async(tunnel.Origin, requests: 2, cts.Token);
                var request = Request("https://example.com/a?q=1", settings)
                    .WithHeader("Authorization", OriginAuthorization)
                    .WithHeader("Proxy-Authorization", CallerProxyAuthorization)
                    .WithHeader("X-Last", "1");

                await SendAsync(tunnel.Transport, request, cts.Token);
                await SendAsync(tunnel.Transport, request, cts.Token);

                var blocks = await origin;
                Assert.AreEqual(2, blocks.Count);
                foreach (var block in blocks)
                {
                    CollectionAssert.Contains(block, (":path", "/a?q=1"));
                    CollectionAssert.Contains(block, ("authorization", OriginAuthorization));
                    CollectionAssert.Contains(block, ("x-last", "1"));
                    foreach (var field in block)
                        Assert.AreNotEqual("proxy-authorization", field.Name.ToLowerInvariant());
                }
            });
        }

        private static string ForwardedHead(string callerFields) =>
            "GET http://example.com/a?q=1 HTTP/1.1\r\nHost: example.com\r\n" + callerFields +
            "User-Agent: " + UserAgent + "\r\nConnection: keep-alive\r\n\r\n";

        private static string UserAgent => TurboHTTP.Core.Internal.ProtocolDefaults.UserAgentProduct;

        private static ProxySettings Credentialed(int port) => new ProxySettings
        {
            Address = new Uri("http://127.0.0.1:" + port),
            Credentials = new NetworkCredential("alice", "secret-a"),
            AllowPlaintextProxyAuth = true
        };

        private static UHttpRequest Request(string url, ProxySettings proxy) =>
            TestHelpers.AllowLoopbackCleartext(new UHttpRequest(HttpMethod.GET, new Uri(url)))
                .WithMetadata(RequestMetadataKeys.AllowCleartext, true)
                .WithMetadata(RequestMetadataKeys.ProxySettings, proxy);

        private static async Task SendAsync(
            RawSocketTransport transport,
            UHttpRequest request,
            CancellationToken ct,
            HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var response = await TransportDispatchHelper.CollectResponseAsync(
                transport.DispatchAsync, request, new RequestContext(request), ct);
            Assert.AreEqual(expected, response.StatusCode);
        }

        private static Task WriteAsync(Stream stream, string text, CancellationToken ct)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            return stream.WriteAsync(bytes, 0, bytes.Length, ct);
        }

        /// <summary>One request head through its blank line, bounded at 16 KiB; null at the end of the stream.</summary>
        private static async Task<string> ReadHeadAsync(Stream stream, CancellationToken ct)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (head.Length < 16 * 1024)
            {
                if (await stream.ReadAsync(one, 0, 1, ct) == 0)
                    return null;
                head.Append((char)one[0]);
                if (one[0] == '\n' && head.Length >= 4 && head.ToString(head.Length - 4, 4) == "\r\n\r\n")
                    return head.ToString();
            }

            throw new IOException("The request head exceeded the test bound.");
        }

        private static async Task<List<List<(string Name, string Value)>>> ServeHttp2Async(
            Stream stream,
            int requests,
            CancellationToken ct)
        {
            var preface = new byte[Http2Constants.ConnectionPreface.Length];
            for (int read = 0; read < preface.Length;)
                read += await stream.ReadAsync(preface, read, preface.Length - read, ct);
            var codec = new Http2FrameCodec(stream);
            await codec.WriteFrameAsync(Frame(Http2FrameType.Settings, Http2FrameFlags.None, 0), ct);
            await codec.WriteFrameAsync(Frame(Http2FrameType.Settings, Http2FrameFlags.Ack, 0), ct);

            var decoder = new HpackDecoder();
            var blocks = new List<List<(string Name, string Value)>>();
            while (blocks.Count < requests)
            {
                var frame = await codec.ReadFrameAsync(16384, ct);
                if (frame.Type != Http2FrameType.Headers)
                    continue;

                blocks.Add(decoder.Decode(frame.Payload, 0, frame.Length));
                var ok = new HpackEncoder().Encode(new List<(string, string)> { (":status", "200") }).ToArray();
                await codec.WriteFrameAsync(
                    Frame(Http2FrameType.Headers, Http2FrameFlags.EndHeaders | Http2FrameFlags.EndStream, frame.StreamId, ok), ct);
            }

            return blocks;
        }

        private static Http2Frame Frame(Http2FrameType type, Http2FrameFlags flags, int streamId, byte[] payload = null)
        {
            payload = payload ?? Array.Empty<byte>();
            return new Http2Frame { Type = type, Flags = flags, StreamId = streamId, Payload = payload, Length = payload.Length };
        }

        /// <summary>A transport with one idle CONNECT tunnel to example.com:443, opened with the given proxy settings.</summary>
        private sealed class Tunnel : IDisposable
        {
            private readonly TcpClient _client = new TcpClient();
            private readonly TcpClient _server;
            private readonly TcpConnectionPool _pool =
                new TcpConnectionPool(maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream);

            public Tunnel(ProxySettings proxy, string alpn, bool http2)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                _client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                _server = listener.AcceptTcpClient();
                listener.Stop();

                var duplex = new TestDuplexStream();
                Origin = duplex.ServerStream;
                Transport = new RawSocketTransport(
                    _pool, TlsBackend.SslStream, new Http2Options { EnableHttp2ThroughConnectTunnels = http2 });
                var key = ProxyConnector.BuildConnectTunnelPoolKey(
                    ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", proxy), proxy.Address.Port, "example.com", 443);
                var connection = new PooledConnection(
                    _client.Client, duplex.ClientStream, "127.0.0.1", proxy.Address.Port, false);
                connection.UpdateTransportBinding(
                    duplex.ClientStream, "example.com", 443, isSecure: true, key, "1.3", "TestTls", alpn);
                var idle = (ConcurrentDictionary<string, IdleConnectionStack>)typeof(TcpConnectionPool)
                    .GetField("_idleConnections", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(_pool);
                idle.GetOrAdd(key, _ => new IdleConnectionStack()).Push(connection);
            }

            public RawSocketTransport Transport { get; }

            /// <summary>The origin's end of the tunnel.</summary>
            public Stream Origin { get; }

            public void Dispose()
            {
                Transport.Dispose();
                _pool.Dispose();
                _client.Close();
                _server.Close();
            }
        }

        /// <summary>Records each request head and answers the n-th one with the n-th reply, over any number of connections.</summary>
        private sealed class RecordingProxy : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly string[] _replies;
            private readonly List<string> _heads = new List<string>();

            public RecordingProxy(params string[] replies)
            {
                _replies = replies;
                _listener.Start();
                _ = AcceptLoopAsync();
            }

            /// <summary>The heads read so far; each is recorded before its reply is written.</summary>
            public IReadOnlyList<string> Heads
            {
                get
                {
                    lock (_heads)
                        return _heads.ToArray();
                }
            }

            public ProxySettings Settings() => Credentialed(((IPEndPoint)_listener.LocalEndpoint).Port);

            private async Task AcceptLoopAsync()
            {
                try
                {
                    while (true)
                        _ = ServeAsync(await _listener.AcceptTcpClientAsync());
                }
                catch (Exception)
                {
                    // Listener stopped.
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        while (true)
                        {
                            var head = await ReadHeadAsync(stream, _cts.Token);
                            if (head == null)
                                return;
                            string reply;
                            lock (_heads)
                            {
                                reply = _replies[_heads.Count];
                                _heads.Add(head);
                            }

                            await WriteAsync(stream, reply, _cts.Token);
                            if (reply.Contains("Connection: close"))
                                return;
                        }
                    }
                    catch (Exception)
                    {
                        // Client gone or test over.
                    }
                }
            }

            public void Dispose()
            {
                _cts.Cancel();
                _listener.Stop();
                _cts.Dispose();
            }
        }
    }
}
