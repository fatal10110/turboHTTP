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
    /// Proxy credentials stay in their scope: a caller <c>Proxy-Authorization</c> never reaches an
    /// origin over a direct connection (#833, RFC 9110 section 11.7.2), and a CONNECT tunnel is reused
    /// only with the proxy credentials it was opened with (#835).
    /// </summary>
    [TestFixture]
    public class ProxyCredentialScopeTests
    {
        private const string CallerProxyAuthorization = "Basic Y2FsbGVyOnN1cHBsaWVk";

        // #833: direct HTTP/1.1. The request has no proxy, so the header has no hop to go to.
        [Test]
        public void DirectHttp11_CallerProxyAuthorization_NeverOnTheWire()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var serverTask = ServeOneHttp11Async(listener, cts.Token);

                    using var transport = new RawSocketTransport();
                    // Opted into cleartext like the other loopback fixtures: players default to no
                    // cleartext (#85), which refused the request before it reached the wire (#1517).
                    var request = TestHelpers.AllowLoopbackCleartext(
                            new UHttpRequest(HttpMethod.GET, new Uri($"http://127.0.0.1:{port}/direct")))
                        .WithHeader("Proxy-Authorization", CallerProxyAuthorization)
                        .WithHeader("X-Kept", "yes");

                    using (var response = await TransportDispatchHelper.CollectResponseAsync(
                               transport.DispatchAsync,
                               request,
                               new RequestContext(request),
                               cts.Token))
                    {
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                        Assert.AreEqual("ok", response.GetBodyAsString());
                    }

                    var head = await serverTask;
                    StringAssert.StartsWith("GET /direct HTTP/1.1\r\n", head);
                    StringAssert.Contains("X-Kept: yes", head);
                    StringAssert.DoesNotContain("Proxy-Authorization", head);
                    StringAssert.DoesNotContain("Y2FsbGVyOnN1cHBsaWVk", head);
                    Assert.AreEqual(
                        CallerProxyAuthorization,
                        request.Headers.Get("Proxy-Authorization"),
                        "the caller's request is never modified");
                }
                finally
                {
                    listener.Stop();
                }
            });
        }

        // #833: direct HTTP/2 (an idle pooled connection that negotiated h2).
        [Test]
        public void DirectHttp2_CallerProxyAuthorization_NeverInHeaderBlock()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var pair = LoopbackSocketPair.Create();
                var duplex = new TestDuplexStream();
                var observed = new List<List<(string Name, string Value)>>();
                var serverTask = RunHttp2OriginAsync(duplex.ServerStream, new[] { "h2" }, observed, cts.Token);

                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream);
                using var transport = new RawSocketTransport(pool, TlsBackend.SslStream);
                var poolKey = TcpConnectionPool.BuildConnectionKey("example.com", 443, true);
                var connection = new PooledConnection(pair.ClientSocket, duplex.ClientStream, "example.com", 443, true);
                connection.UpdateTransportBinding(
                    duplex.ClientStream,
                    "example.com",
                    443,
                    isSecure: true,
                    poolKey: poolKey,
                    tlsVersion: "1.3",
                    tlsProviderName: "TestTls",
                    negotiatedAlpnProtocol: "h2");
                EnqueueIdleConnection(pool, poolKey, connection);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.com/h2-direct"))
                    .WithHeader("Proxy-Authorization", CallerProxyAuthorization)
                    .WithHeader("X-Kept", "yes");
                using (var response = await TransportDispatchHelper.CollectResponseAsync(
                           transport.DispatchAsync,
                           request,
                           new RequestContext(request),
                           cts.Token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.AreEqual("h2", response.GetBodyAsString());
                }

                await serverTask;
                Assert.AreEqual(1, observed.Count);
                AssertHeader(observed[0], ":path", "/h2-direct");
                AssertHeader(observed[0], "x-kept", "yes");
                foreach (var header in observed[0])
                {
                    Assert.AreNotEqual(
                        "proxy-authorization",
                        header.Name.ToLowerInvariant(),
                        "a direct HTTP/2 request carries no Proxy-Authorization");
                }
            });
        }

        // #835: the key host carries a credential discriminator, never the credentials themselves.
        [Test]
        public void BuildTunnelProxyKeyHost_DiscriminatesCredentialsWithoutExposingThem()
        {
            var none = new ProxySettings { Address = new Uri("http://127.0.0.1:3128") };
            var alice = Credentialed("alice", "secret-a");
            var aliceCopy = alice.Clone();
            var bob = Credentialed("bob", "secret-b");
            var alicePasswordChanged = Credentialed("alice", "secret-b");
            var aliceOtherDomain = Credentialed("alice", "secret-a");
            aliceOtherDomain.Credentials.Domain = "corp";

            var noneKey = ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", none);
            var aliceKey = ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", alice);

            Assert.AreEqual("127.0.0.1", noneKey, "no credentials: the key host is the proxy host");
            Assert.AreEqual("127.0.0.1", ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", null));
            Assert.AreEqual(aliceKey, ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", aliceCopy));
            StringAssert.EndsWith("@127.0.0.1", aliceKey);
            Assert.AreNotEqual(noneKey, aliceKey);
            Assert.AreNotEqual(aliceKey, ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", bob));
            Assert.AreNotEqual(aliceKey, ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", alicePasswordChanged));
            Assert.AreNotEqual(aliceKey, ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", aliceOtherDomain));
            StringAssert.DoesNotContain("alice", aliceKey);
            StringAssert.DoesNotContain("secret", aliceKey);

            var alicePoolKey = ProxyConnector.BuildConnectTunnelPoolKey(aliceKey, 3128, "example.com", 443);
            var nonePoolKey = ProxyConnector.BuildConnectTunnelPoolKey(noneKey, 3128, "example.com", 443);
            Assert.AreNotEqual(alicePoolKey, nonePoolKey);
            StringAssert.DoesNotContain("secret", alicePoolKey);
        }

        // #835: two clients on one shared transport, one proxy and one origin. An idle HTTP/1.1 tunnel
        // opened with credentials A is never handed to a client with credentials B or none.
        [Test]
        public void Http11Tunnel_OtherOrNoCredentials_NeverReuseIdleTunnel()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var proxy = new RejectingConnectProxy();
                using var pair = LoopbackSocketPair.Create();
                var duplex = new TestDuplexStream();
                var originRequests = new ConcurrentQueue<string>();
                var originTask = ServeTunneledHttp11Async(duplex.ServerStream, originRequests, cts.Token);

                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 4, tlsBackend: TlsBackend.SslStream);
                using var transport = new RawSocketTransport(pool, TlsBackend.SslStream);
                var proxyA = Credentialed("alice", "secret-a", proxy.Port);
                SeedIdleTunnel(pool, pair, duplex, proxy.Port, proxyA, "http/1.1");

                using var clientB = CreateClient(transport, Credentialed("bob", "secret-b", proxy.Port));
                using var clientNone = CreateClient(transport, Proxy(proxy.Port));
                using var clientA = CreateClient(transport, Credentialed("alice", "secret-a", proxy.Port));

                await AssertProxyRejectedAsync(clientB, "https://example.com/b");
                var connectsAfterB = proxy.ConnectCount;
                Assert.GreaterOrEqual(connectsAfterB, 1, "credentials B open their own tunnel");

                await AssertProxyRejectedAsync(clientNone, "https://example.com/none");
                Assert.Greater(proxy.ConnectCount, connectsAfterB, "no credentials open their own tunnel");
                Assert.AreEqual(0, originRequests.Count, "the tunnel of credentials A carried nothing yet");

                var connectsBeforeA = proxy.ConnectCount;
                using (var response = await clientA.Get("https://example.com/a").SendBufferedAsync(cts.Token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.AreEqual("ok", response.GetBodyAsString());
                }

                await originTask;
                Assert.AreEqual(connectsBeforeA, proxy.ConnectCount, "equal credentials reuse the idle tunnel");
                Assert.IsTrue(originRequests.TryDequeue(out var only));
                StringAssert.StartsWith("GET /a HTTP/1.1\r\n", only);
                Assert.AreEqual(0, originRequests.Count);
            });
        }

        // #835: the tunneled HTTP/2 connection is keyed by the credentials too: published under
        // credentials A, it is never found by a client with credentials B.
        [Test]
        public void Http2Tunnel_OtherCredentials_NeverReusePublishedConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var proxy = new RejectingConnectProxy();
                using var pair = LoopbackSocketPair.Create();
                var duplex = new TestDuplexStream();
                var observed = new List<List<(string Name, string Value)>>();
                var originTask = RunHttp2OriginAsync(duplex.ServerStream, new[] { "one" }, observed, cts.Token);

                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 4, tlsBackend: TlsBackend.SslStream);
                using var transport = new RawSocketTransport(
                    pool,
                    TlsBackend.SslStream,
                    new Http2Options { EnableHttp2ThroughConnectTunnels = true });
                var proxyA = Credentialed("alice", "secret-a", proxy.Port);
                SeedIdleTunnel(pool, pair, duplex, proxy.Port, proxyA, "h2");

                using var clientA = CreateClient(transport, Credentialed("alice", "secret-a", proxy.Port));
                using var clientB = CreateClient(transport, Credentialed("bob", "secret-b", proxy.Port));

                using (var response = await clientA.Get("https://example.com/a").SendBufferedAsync(cts.Token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.AreEqual("one", response.GetBodyAsString());
                }

                await originTask;
                var keyHostA = ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", proxyA);
                Assert.IsTrue(transport.HasHttp2Connection("example.com", 443, keyHostA, proxy.Port));
                Assert.IsFalse(
                    transport.HasHttp2Connection("example.com", 443, "127.0.0.1", proxy.Port),
                    "the HTTP/2 tunnel key carries the credential discriminator");
                Assert.AreEqual(0, proxy.ConnectCount);

                await AssertProxyRejectedAsync(clientB, "https://example.com/b");
                Assert.GreaterOrEqual(proxy.ConnectCount, 1, "credentials B open their own tunnel");
                Assert.AreEqual(1, observed.Count, "the HTTP/2 tunnel of credentials A carried only A's request");
            });
        }

        private static ProxySettings Proxy(int port)
        {
            return new ProxySettings
            {
                Address = new Uri($"http://127.0.0.1:{port}"),
                UseEnvironmentVariables = false
            };
        }

        private static ProxySettings Credentialed(string user, string password, int port = 3128)
        {
            var proxy = Proxy(port);
            proxy.Credentials = new NetworkCredential(user, password);
            proxy.AllowPlaintextProxyAuth = true;
            return proxy;
        }

        private static UHttpClient CreateClient(RawSocketTransport transport, ProxySettings proxy)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = transport,
                DisposeTransport = false,
                DefaultTimeout = TimeSpan.FromSeconds(10),
                Proxy = proxy
            });
        }

        private static async Task AssertProxyRejectedAsync(UHttpClient client, string url)
        {
            UHttpException failure = null;
            try
            {
                using var response = await client.Get(url).SendBufferedAsync();
                Assert.Fail($"Expected the proxy to reject the new tunnel, got {(int)response.StatusCode}.");
            }
            catch (UHttpException ex)
            {
                failure = ex;
            }

            Assert.IsNotNull(failure);
        }

        /// <summary>Queues an idle CONNECT tunnel to example.com:443 opened with the credentials of <paramref name="proxy"/>.</summary>
        private static void SeedIdleTunnel(
            TcpConnectionPool pool,
            LoopbackSocketPair pair,
            TestDuplexStream duplex,
            int proxyPort,
            ProxySettings proxy,
            string alpn)
        {
            var tunnelPoolKey = ProxyConnector.BuildConnectTunnelPoolKey(
                ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", proxy),
                proxyPort,
                "example.com",
                443);
            var connection = new PooledConnection(pair.ClientSocket, duplex.ClientStream, "127.0.0.1", proxyPort, false);
            connection.UpdateTransportBinding(
                duplex.ClientStream,
                "example.com",
                443,
                isSecure: true,
                poolKey: tunnelPoolKey,
                tlsVersion: "1.3",
                tlsProviderName: "TestTls",
                negotiatedAlpnProtocol: alpn);
            EnqueueIdleConnection(pool, tunnelPoolKey, connection);
        }

        private static void EnqueueIdleConnection(TcpConnectionPool pool, string poolKey, PooledConnection connection)
        {
            var idleField = typeof(TcpConnectionPool).GetField(
                "_idleConnections",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(idleField);
            var idle = (ConcurrentDictionary<string, ConcurrentQueue<PooledConnection>>)idleField.GetValue(pool);
            idle.GetOrAdd(poolKey, _ => new ConcurrentQueue<PooledConnection>()).Enqueue(connection);
        }

        private static async Task<string> ServeOneHttp11Async(TcpListener listener, CancellationToken ct)
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var head = await ReadHeadAsync(stream, ct);
            var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
            await stream.WriteAsync(reply, 0, reply.Length, ct);
            await stream.FlushAsync(ct);
            return head;
        }

        private static async Task ServeTunneledHttp11Async(Stream stream, ConcurrentQueue<string> requests, CancellationToken ct)
        {
            var head = await ReadHeadAsync(stream, ct);
            requests.Enqueue(head);
            var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
            await stream.WriteAsync(reply, 0, reply.Length, ct);
            await stream.FlushAsync(ct);
        }

        /// <summary>Reads one request head (through the blank line), bounded at 16 KiB.</summary>
        private static async Task<string> ReadHeadAsync(Stream stream, CancellationToken ct)
        {
            var bytes = new List<byte>(512);
            var one = new byte[1];
            while (bytes.Count < 16 * 1024)
            {
                var read = await stream.ReadAsync(one, 0, 1, ct);
                if (read == 0)
                    throw new IOException("The peer closed before the end of the request head.");

                bytes.Add(one[0]);
                var n = bytes.Count;
                if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                    return Encoding.ASCII.GetString(bytes.ToArray());
            }

            throw new IOException("The request head exceeded the test bound.");
        }

        private static async Task RunHttp2OriginAsync(
            Stream serverStream,
            string[] responseBodies,
            List<List<(string Name, string Value)>> observedRequests,
            CancellationToken ct)
        {
            await ReadExactlyAsync(serverStream, new byte[Http2Constants.ConnectionPreface.Length], ct);
            var codec = new Http2FrameCodec(serverStream);
            await codec.ReadFrameAsync(16384, ct);
            await codec.WriteFrameAsync(EmptySettings(Http2FrameFlags.None), ct);
            await codec.WriteFrameAsync(EmptySettings(Http2FrameFlags.Ack), ct);
            await codec.ReadFrameAsync(16384, ct);

            var decoder = new HpackDecoder();
            for (int i = 0; i < responseBodies.Length; i++)
            {
                Http2Frame requestHeaders;
                do
                {
                    requestHeaders = await codec.ReadFrameAsync(16384, ct);
                }
                while (requestHeaders.Type != Http2FrameType.Headers);

                observedRequests.Add(decoder.Decode(requestHeaders.Payload, 0, requestHeaders.Length));

                var headerBlock = new HpackEncoder().Encode(new List<(string, string)> { (":status", "200") }).ToArray();
                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Headers,
                    Flags = Http2FrameFlags.EndHeaders,
                    StreamId = requestHeaders.StreamId,
                    Payload = headerBlock,
                    Length = headerBlock.Length
                }, ct);

                var body = Encoding.ASCII.GetBytes(responseBodies[i]);
                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Data,
                    Flags = Http2FrameFlags.EndStream,
                    StreamId = requestHeaders.StreamId,
                    Payload = body,
                    Length = body.Length
                }, ct);
            }
        }

        private static Http2Frame EmptySettings(Http2FrameFlags flags)
        {
            return new Http2Frame
            {
                Type = Http2FrameType.Settings,
                Flags = flags,
                StreamId = 0,
                Payload = Array.Empty<byte>(),
                Length = 0
            };
        }

        private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken ct)
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer, read, buffer.Length - read, ct);
                if (n == 0)
                    throw new IOException("Unexpected end of stream.");
                read += n;
            }
        }

        private static void AssertHeader(List<(string Name, string Value)> headers, string name, string value)
        {
            foreach (var header in headers)
            {
                if (header.Name == name && header.Value == value)
                    return;
            }

            Assert.Fail($"Header {name}: {value} was not sent.");
        }

        /// <summary>
        /// A proxy that records each CONNECT and refuses it with 403: any new tunnel fails, so a request
        /// succeeds only on a tunnel already in the pool.
        /// </summary>
        private sealed class RejectingConnectProxy : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private int _connectCount;

            public RejectingConnectProxy()
            {
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = AcceptLoopAsync();
            }

            public int Port { get; }

            /// <summary>CONNECT requests read, counted before the 403 is written.</summary>
            public int ConnectCount => Volatile.Read(ref _connectCount);

            private async Task AcceptLoopAsync()
            {
                while (!_cts.IsCancellationRequested)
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

                    _ = RejectAsync(client);
                }
            }

            private async Task RejectAsync(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var head = await ReadHeadAsync(stream, _cts.Token);
                        if (head.StartsWith("CONNECT ", StringComparison.Ordinal))
                            Interlocked.Increment(ref _connectCount);

                        var reply = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(reply, 0, reply.Length, _cts.Token);
                        await stream.FlushAsync(_cts.Token);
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
                try { _listener.Stop(); } catch { } // ends the accept loop
                _cts.Dispose();
            }
        }

        private sealed class LoopbackSocketPair : IDisposable
        {
            private readonly TcpClient _client;
            private readonly TcpClient _server;

            private LoopbackSocketPair(TcpClient client, TcpClient server)
            {
                _client = client;
                _server = server;
            }

            public Socket ClientSocket => _client.Client;

            public static LoopbackSocketPair Create()
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var client = new TcpClient();
                    client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                    return new LoopbackSocketPair(client, listener.AcceptTcpClient());
                }
                finally
                {
                    listener.Stop();
                }
            }

            public void Dispose()
            {
                try { _client.Close(); } catch { }
                try { _server.Close(); } catch { }
            }
        }
    }
}
