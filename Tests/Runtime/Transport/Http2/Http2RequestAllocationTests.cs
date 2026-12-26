#if NETCOREAPP
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// What one request on a warm direct HTTP/2 connection allocates (#685): the bytes the calling thread
    /// allocates until the dispatch waits for the response, when the head is encoded and written. The tunnel
    /// counterpart is ProxiedRequestAllocationTests. The harness runs a DEBUG build on .NET 8.
    /// </summary>
    [TestFixture]
    public sealed class Http2RequestAllocationTests
    {
        private const string Origin = "example.com";
        // One valid label longer: a key string built for it is over a hundred bytes larger.
        private static readonly string LongOrigin = new string('a', 60) + "." + Origin;

        // The measured value with ten common header fields. 3,688 B when six nested async methods waited for the response
        // (#1956), 3,832 B with one more around its completion (#1929); connection keys and lower-case names built per
        // request added about 550 B (#685).
        private const long RequestBudgetBytes = 2952;

        private static readonly string[] CommonHeaders =
        {
            "Accept", "Accept-Encoding", "Accept-Language", "Authorization", "Cache-Control", "Content-Type",
            "If-None-Match", "Origin", "User-Agent", "X-Request-Id",
        };

        [Test]
        public void DirectReuse_LongerOrigin_AddsNoAllocation()
        {
            AssertAsync.Run(async () =>
            {
                long baseline = await DirectRequestBytesAsync(Origin, Array.Empty<string>());
                long longOrigin = await DirectRequestBytesAsync(LongOrigin, Array.Empty<string>());

                TestContext.WriteLine("[#685][Allocation] h2 direct reuse request=" + baseline + " longer origin=" + longOrigin);
                Assert.AreEqual(0, longOrigin - baseline, "bytes a longer origin name adds: a connection key is built per request");
            });
        }

        [Test]
        public void DirectReuse_MixedCaseCommonHeaderNames_AddNoAllocation()
        {
            AssertAsync.Run(async () =>
            {
                long lowerCase = await DirectRequestBytesAsync(Origin, Array.ConvertAll(CommonHeaders, h => h.ToLowerInvariant()));
                long mixedCase = await DirectRequestBytesAsync(Origin, CommonHeaders);

                TestContext.WriteLine("[#685][Allocation] h2 ten lower-case names=" + lowerCase + " mixed-case names=" + mixedCase);
                Assert.AreEqual(0, mixedCase - lowerCase, "bytes the casing of common header names adds");
            });
        }

        [Test]
        public void DirectReuse_TenCommonHeaders_StaysWithinBudget()
        {
            AssertAsync.Run(async () =>
            {
                long bytes = await DirectRequestBytesAsync(Origin, CommonHeaders);

                TestContext.WriteLine("[#685][Allocation] h2 request with ten headers=" + bytes);
                Assert.LessOrEqual(bytes, RequestBudgetBytes);
            });
        }

        private static async Task<long> DirectRequestBytesAsync(string host, string[] headerNames)
        {
            using var cts = new CancellationTokenSource(30000);
            // A connected socket for the pool's idle check; no byte ever travels on it.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var client = new TcpClient();
            client.Connect((IPEndPoint)listener.LocalEndpoint);
            using var peer = listener.AcceptTcpClient();
            listener.Stop();
            using var reply = new SemaphoreSlim(0);
            var duplex = new TestDuplexStream();
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream);
            using var transport = new RawSocketTransport(pool, TlsBackend.SslStream);
            Seed(pool, client.Client, duplex.ClientStream, host);
            var origin = ServeAsync(duplex.ServerStream, reply, cts.Token);

            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://" + host + "/path"));
            foreach (var name in headerNames)
                request.WithHeader(name, "value");
            long bytes = await TypicalStartAsync(transport, request, reply, cts.Token);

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

        private static void Seed(TcpConnectionPool pool, Socket socket, Stream stream, string host)
        {
            var key = TcpConnectionPool.BuildConnectionKey(host, 443, true);
            var connection = new PooledConnection(socket, stream, host, 443, true);
            connection.UpdateTransportBinding(
                stream,
                host,
                443,
                isSecure: true,
                poolKey: key,
                tlsVersion: "1.3",
                tlsProviderName: "TestTls",
                negotiatedAlpnProtocol: "h2");

            var idle = (ConcurrentDictionary<string, IdleConnectionStack>)typeof(TcpConnectionPool)
                .GetField("_idleConnections", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(pool);
            idle.GetOrAdd(key, _ => new IdleConnectionStack()).Push(connection);
        }

        private static async Task ServeAsync(Stream stream, SemaphoreSlim reply, CancellationToken ct)
        {
            var preface = new byte[Http2Constants.ConnectionPreface.Length];
            for (int read = 0; read < preface.Length;)
            {
                int n = await stream.ReadAsync(preface, read, preface.Length - read, ct);
                if (n == 0)
                    throw new IOException("closed before the preface");
                read += n;
            }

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
    }
}
#endif
