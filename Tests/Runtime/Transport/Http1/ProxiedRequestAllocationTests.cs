#if NETCOREAPP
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

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// What one request through a proxy allocates on a warm connection (#834): the request is not copied,
    /// so its header fields and metadata entries add nothing. Whole transport dispatches over in-memory
    /// connections that complete synchronously. The harness runs a DEBUG build; only differences between
    /// two requests are asserted, the totals are printed.
    /// </summary>
    [TestFixture]
    public sealed class ProxiedRequestAllocationTests
    {
        private const int ProxyPort = 3128;
        private const int Extras = 10;
        private const string Origin = "example.com";
        // One valid label longer than Origin's: a key built for it is over a hundred bytes larger.
        private static readonly string LongOrigin = new string('a', 60) + "." + Origin;
        private static readonly string LongUser = new string('u', 200);

        [TestCase("http://example.com/path", false, TestName = "Forwarded_HeadersAndMetadata_AddNoAllocation")]
        [TestCase("http://example.com/path", true, TestName = "ForwardedWithCredentials_HeadersAndMetadata_AddNoAllocation")]
        [TestCase("https://example.com/path", false, TestName = "Http11Tunnel_HeadersAndMetadata_AddNoAllocation")]
        [TestCase("https://example.com/path", true, TestName = "Http11TunnelWithCredentials_HeadersAndMetadata_AddNoAllocation")]
        public void Http11_HeadersAndMetadata_AddNoAllocation(string url, bool credentials)
        {
            var proxy = Proxy(credentials);
            using var pair = SocketPair.Create();
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream);
            using var transport = new RawSocketTransport(pool, TlsBackend.SslStream);
            Seed(pool, pair, new RepeatingResponseStream(), proxy, new Uri(url), "http/1.1");

            using var bare = Get(url, proxy, headers: 0, metadata: 0);
            using var withHeaders = Get(url, proxy, headers: Extras, metadata: 0);
            using var withMetadata = Get(url, proxy, headers: 0, metadata: Extras);
            long bareBytes = ThreadAllocations.PerRun(() => Send(transport, bare));
            long headerBytes = ThreadAllocations.PerRun(() => Send(transport, withHeaders));
            long metadataBytes = ThreadAllocations.PerRun(() => Send(transport, withMetadata));

            TestContext.WriteLine("[#834][Allocation] " + url + " credentials=" + credentials +
                " request=" + bareBytes + " +10 headers=" + headerBytes + " +10 metadata=" + metadataBytes);
            Assert.AreEqual(0, headerBytes - bareBytes, "bytes ten header fields add");
            Assert.AreEqual(0, metadataBytes - bareBytes, "bytes ten metadata entries add");
        }

        // The tunnel keys come from the caches (#834). A key built per request would make a longer origin name
        // (the tunnel pool key) or a longer proxy user name (the HMAC input) cost more; the cached lookup does not.
        [Test]
        public void Http11TunnelReuse_LongerOriginOrProxyUser_AddsNoAllocation()
        {
            long baseline = Http11TunnelBytes(Origin, "alice");
            long longOrigin = Http11TunnelBytes(LongOrigin, "alice");
            long longUser = Http11TunnelBytes(Origin, LongUser);

            TestContext.WriteLine("[#834][Allocation] h1 tunnel reuse request=" + baseline +
                " longer origin=" + longOrigin + " longer proxy user=" + longUser);
            Assert.AreEqual(0, longOrigin - baseline, "bytes a longer origin name adds: the tunnel pool key is built per request");
            Assert.AreEqual(0, longUser - baseline, "bytes a longer proxy user name adds: the credential key is built per request");
        }

        // The same for the HTTP/2 tunnel key of the connection manager.
        [Test]
        public void Http2TunnelReuse_LongerOriginOrProxyUser_AddsNoAllocation()
        {
            AssertAsync.Run(async () =>
            {
                long baseline = (await Http2TunnelBytesAsync(Origin, "alice", 0))[0];
                long longOrigin = (await Http2TunnelBytesAsync(LongOrigin, "alice", 0))[0];
                long longUser = (await Http2TunnelBytesAsync(Origin, LongUser, 0))[0];

                TestContext.WriteLine("[#834][Allocation] h2 tunnel reuse request=" + baseline +
                    " longer origin=" + longOrigin + " longer proxy user=" + longUser);
                Assert.AreEqual(0, longOrigin - baseline, "bytes a longer origin name adds: the tunnel key is built per request");
                Assert.AreEqual(0, longUser - baseline, "bytes a longer proxy user name adds: the credential key is built per request");
            });
        }

        [Test]
        public void Http2TunnelReuse_Metadata_AddsNoAllocation()
        {
            AssertAsync.Run(async () =>
            {
                var bytes = await Http2TunnelBytesAsync(Origin, "alice", 0, Extras);

                TestContext.WriteLine("[#834][Allocation] h2 tunnel reuse request=" + bytes[0] +
                    " +10 metadata=" + bytes[1]);
                Assert.AreEqual(0, bytes[1] - bytes[0], "bytes ten metadata entries add");
            });
        }

        private static long Http11TunnelBytes(string originHost, string proxyUser)
        {
            var url = "https://" + originHost + "/path";
            var proxy = Proxy(credentials: true, proxyUser);
            using var pair = SocketPair.Create();
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream);
            using var transport = new RawSocketTransport(pool, TlsBackend.SslStream);
            Seed(pool, pair, new RepeatingResponseStream(), proxy, new Uri(url), "http/1.1");
            using var request = Get(url, proxy, headers: 0, metadata: 0);
            return ThreadAllocations.PerRun(() => Send(transport, request));
        }

        /// <summary>
        /// The HTTP/2 reuse path: the bytes the calling thread allocates until the dispatch waits for the
        /// response (the head is encoded and written by then), for one request per metadata count.
        /// </summary>
        private static async Task<long[]> Http2TunnelBytesAsync(string originHost, string proxyUser, params int[] metadataCounts)
        {
            var url = "https://" + originHost + "/path";
            var proxy = Proxy(credentials: true, proxyUser);
            using var cts = new CancellationTokenSource(30000);
            using var pair = SocketPair.Create();
            using var reply = new SemaphoreSlim(0);
            var duplex = new TestDuplexStream();
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream);
            using var transport = new RawSocketTransport(
                pool, TlsBackend.SslStream, new Http2Options { EnableHttp2ThroughConnectTunnels = true });
            Seed(pool, pair, duplex.ClientStream, proxy, new Uri(url), "h2");
            var origin = ServeHttp2Async(duplex.ServerStream, reply, cts.Token);

            var bytes = new long[metadataCounts.Length];
            for (int i = 0; i < bytes.Length; i++)
            {
                using var request = Get(url, proxy, headers: 0, metadata: metadataCounts[i]);
                bytes[i] = await TypicalStartAsync(transport, request, reply, cts.Token);
            }

            cts.Cancel();
            try { await origin; } catch (Exception) { /* cancelled or closed */ }
            return bytes;
        }

        // The origin holds each reply until the sample is taken, so every sample covers the same work. The
        // median, not the minimum: a single sample that raced the read loop decides nothing.
        private static async Task<long> TypicalStartAsync(
            RawSocketTransport transport,
            UHttpRequest request,
            SemaphoreSlim reply,
            CancellationToken ct)
        {
            const int warmupRuns = 20;
            var samples = new long[101];
            for (int i = -warmupRuns; i < samples.Length; i++)
            {
                var context = new RequestContext(request);
                long start = GC.GetAllocatedBytesForCurrentThread();
                var dispatch = TransportDispatchHelper.CollectResponseAsync(transport.DispatchAsync, request, context, ct);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                if (dispatch.IsCompleted)
                    throw new InvalidOperationException("The dispatch ended before the origin replied.", dispatch.Exception);
                reply.Release();
                using var response = await dispatch;
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidOperationException("The request did not reach the origin.");
                if (i >= 0)
                    samples[i] = allocated;
            }

            Array.Sort(samples);
            return samples[samples.Length / 2];
        }

        private static void Send(RawSocketTransport transport, UHttpRequest request)
        {
            var dispatch = TransportDispatchHelper.CollectResponseAsync(
                transport.DispatchAsync, request, new RequestContext(request), CancellationToken.None);
            // Not an Assert: a constraint allocates.
            if (dispatch.Status != TaskStatus.RanToCompletion)
                throw new InvalidOperationException("The dispatch must complete synchronously.", dispatch.Exception);
            dispatch.Result.Dispose();
        }

        private static ProxySettings Proxy(bool credentials, string user = "alice")
        {
            var proxy = new ProxySettings { Address = new Uri("http://127.0.0.1:" + ProxyPort) };
            if (credentials)
            {
                proxy.Credentials = new NetworkCredential(user, "secret-a");
                proxy.AllowPlaintextProxyAuth = true;
            }

            return proxy;
        }

        private static UHttpRequest Get(string url, ProxySettings proxy, int headers, int metadata)
        {
            var request = TestHelpers.AllowLoopbackCleartext(new UHttpRequest(HttpMethod.GET, new Uri(url)))
                .WithMetadata(RequestMetadataKeys.ProxySettings, proxy)
                .WithMetadata(RequestMetadataKeys.AllowCleartext, true);
            for (int i = 0; i < headers; i++)
                request.WithHeader("X-Header-" + i, "value");
            for (int i = 0; i < metadata; i++)
                request.WithMetadata("test.key." + i, "value");
            return request;
        }

        private static void Seed(
            TcpConnectionPool pool,
            SocketPair pair,
            Stream stream,
            ProxySettings proxy,
            Uri origin,
            string alpn)
        {
            bool tunnel = origin.Scheme == "https";
            var key = tunnel
                ? ProxyConnector.BuildConnectTunnelPoolKey(
                    ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", proxy), ProxyPort, origin.Host, 443)
                : ProxyConnector.BuildForwardProxyPoolKey("127.0.0.1", ProxyPort);
            var connection = new PooledConnection(pair.Client, stream, "127.0.0.1", ProxyPort, false);
            connection.UpdateTransportBinding(
                stream,
                tunnel ? origin.Host : "127.0.0.1",
                tunnel ? 443 : ProxyPort,
                isSecure: tunnel,
                poolKey: key,
                tlsVersion: tunnel ? "1.3" : null,
                tlsProviderName: tunnel ? "TestTls" : null,
                negotiatedAlpnProtocol: tunnel ? alpn : null);

            var idle = (ConcurrentDictionary<string, IdleConnectionStack>)typeof(TcpConnectionPool)
                .GetField("_idleConnections", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(pool);
            idle.GetOrAdd(key, _ => new IdleConnectionStack()).Push(connection);
        }

        private static async Task ServeHttp2Async(Stream stream, SemaphoreSlim reply, CancellationToken ct)
        {
            var preface = new byte[Http2Constants.ConnectionPreface.Length];
            for (int read = 0; read < preface.Length;)
                read += await stream.ReadAsync(preface, read, preface.Length - read, ct);
            var codec = new Http2FrameCodec(stream);
            await codec.WriteFrameAsync(Frame(Http2FrameType.Settings, Http2FrameFlags.None, 0), ct);
            await codec.WriteFrameAsync(Frame(Http2FrameType.Settings, Http2FrameFlags.Ack, 0), ct);
            var ok = new HpackEncoder().Encode(new List<(string, string)> { (":status", "200") }).ToArray();
            while (true)
            {
                var frame = await codec.ReadFrameAsync(16384, ct);
                if (frame.Type == Http2FrameType.Headers)
                {
                    await reply.WaitAsync(ct);
                    await codec.WriteFrameAsync(
                        Frame(Http2FrameType.Headers, Http2FrameFlags.EndHeaders | Http2FrameFlags.EndStream, frame.StreamId, ok), ct);
                }
            }
        }

        private static Http2Frame Frame(Http2FrameType type, Http2FrameFlags flags, int streamId, byte[] payload = null)
        {
            payload = payload ?? Array.Empty<byte>();
            return new Http2Frame { Type = type, Flags = flags, StreamId = streamId, Payload = payload, Length = payload.Length };
        }

        /// <summary>Answers every request head with the same response; every operation completes synchronously.</summary>
        internal sealed class RepeatingResponseStream : Stream
        {
            private static readonly byte[] Response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
            private int _position = Response.Length;

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                int count = Math.Min(buffer.Length, Response.Length - _position);
                Response.AsSpan(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromResult(Read(buffer, offset, count));

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                new ValueTask<int>(Read(buffer.Span));

            public override void Write(byte[] buffer, int offset, int count) => _position = 0;

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                _position = 0;
                return Task.CompletedTask;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _position = 0;
                return default;
            }

            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        /// <summary>A connected socket for the pool's idle check; no byte ever travels on it.</summary>
        internal sealed class SocketPair : IDisposable
        {
            private readonly TcpClient _client;
            private readonly TcpClient _server;

            private SocketPair(TcpClient client, TcpClient server)
            {
                _client = client;
                _server = server;
            }

            public Socket Client => _client.Client;

            public static SocketPair Create()
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var client = new TcpClient();
                    client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                    return new SocketPair(client, listener.AcceptTcpClient());
                }
                finally
                {
                    listener.Stop();
                }
            }

            public void Dispose()
            {
                _client.Close();
                _server.Close();
            }
        }
    }
}
#endif
