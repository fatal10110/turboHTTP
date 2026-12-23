using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #826: the one HTTP/2 hand-off (<see cref="Http2HandOff.PublishAsync"/>) used by the direct dial,
    /// the CONNECT tunnel and both HTTP/1.1 stale-retry paths. The two stale-retry copies it replaced
    /// had no dial fallback: a fresh connection whose HTTP/2 preface failed failed the request even
    /// though a connection for the same key could still take it. The hand-off falls back on every
    /// path, keeps the permit semantics of each caller, and releases what it owns exactly once.
    /// </summary>
    [TestFixture]
    public class RawSocketTransportH2HandoffTests
    {
        private const string Host = "handoff.example.com";
        private const int Port = 443;
        private const string ProxyHost = "proxy.example.com";
        private const int ProxyPort = 3128;

        [Test]
        public void StaleRetryShape_Direct_PrefaceFails_FallsBackToSaturatedConnection()
        {
            AssertPrefaceFailureFallsBack(proxyHost: null, proxyPort: 0, holdPermitUntilPublished: true);
        }

        [Test]
        public void StaleRetryShape_Tunnel_PrefaceFails_FallsBackToSaturatedConnection()
        {
            AssertPrefaceFailureFallsBack(ProxyHost, ProxyPort, holdPermitUntilPublished: false);
        }

        [Test]
        public void ExtraDialClaim_PrefaceFails_FallsBackAndReleasesClaim()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var manager = CreateManager();
                var saturated = await CreateSaturatedConnectionAsync(manager, null, 0, cts.Token);

                Assert.IsNull(manager.GetIfExists(Host, Port, out var extraDial));
                Assert.IsNotNull(extraDial, "a saturated origin below the maximum hands out the extra-dial claim");

                using var permit = new SemaphoreSlim(0, 1);
                var lease = CreateFailingLease(permit);
                var context = new RequestContext(new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}/")));
                var connection = await new Http2HandOff(manager).PublishAsync(
                    lease, true, Host, Port, null, 0, extraDial, null, context.Request, context, cts.Token);

                Assert.AreSame(saturated.Connection, connection);
                Assert.AreEqual(1, permit.CurrentCount, "the permit is released on the fallback path");
                Assert.IsNull(manager.GetIfExists(Host, Port, out var nextClaim));
                Assert.IsNotNull(nextClaim, "the hand-off released the claim it owned");
                manager.ReleaseExtraDial(ref nextClaim);
                Assert.IsTrue(context.Timeline.Any(e => e.Name == "TransportH2ExtraDialFallback"));
            });
        }

        [Test]
        public void NoFallback_PrefaceFails_RethrowsAndReleasesPermit()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var manager = CreateManager();
                using var permit = new SemaphoreSlim(0, 1);
                var lease = CreateFailingLease(permit);
                var context = new RequestContext(new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}/")));

                Exception failure = null;
                try
                {
                    await new Http2HandOff(manager).PublishAsync(
                        lease, true, Host, Port, null, 0, null, null, context.Request, context, cts.Token);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                Assert.IsNotNull(failure, "with no connection to fall back to, the preface failure surfaces");
                Assert.AreEqual(1, permit.CurrentCount, "the permit is released on the failure path");
                Assert.IsFalse(manager.HasConnection(Host, Port), "the failed connection is never published");
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Publish_KeepsTheCallersPermitSemantics(bool holdPermitUntilPublished)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var manager = CreateManager();
                using var permit = new SemaphoreSlim(0, 1);
                var duplex = new TestDuplexStream();
                var gate = new GatedWriteStream(duplex.ClientStream);
                var prefaceHeld = gate.BlockWrite(_ => true);
                var lease = CreateLease(gate, permit);
                var context = new RequestContext(new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}/")));

                var publish = new Http2HandOff(manager).PublishAsync(
                    lease, holdPermitUntilPublished, Host, Port, null, 0, null, null, context.Request, context, cts.Token);

                // The client preface is not written yet: the connection is not published.
                Assert.AreSame(prefaceHeld, await Task.WhenAny(prefaceHeld, Task.Delay(Timeout.Infinite, cts.Token)));
                Assert.IsFalse(publish.IsCompleted);
                Assert.AreEqual(
                    holdPermitUntilPublished ? 0 : 1,
                    permit.CurrentCount,
                    "the direct dial holds the permit until the publish (#736); the tunnel releases it at once");

                // Written: published at once, with no answer from the server (#714).
                gate.Release();
                var connection = await publish;

                Assert.IsFalse(connection.SettingsAcknowledged.IsCompleted);
                Assert.AreSame(connection, manager.GetIfExists(Host, Port));
                Assert.AreEqual(1, permit.CurrentCount);
                Assert.IsTrue(context.Timeline.Any(e => e.Name == "TransportH2Init"));
            });
        }

        private static void AssertPrefaceFailureFallsBack(string proxyHost, int proxyPort, bool holdPermitUntilPublished)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var manager = CreateManager();
                var saturated = await CreateSaturatedConnectionAsync(manager, proxyHost, proxyPort, cts.Token);

                using var permit = new SemaphoreSlim(0, 1);
                var lease = CreateFailingLease(permit);
                var context = new RequestContext(new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}/")));

                // The stale retry's call shape: a fresh dial that holds no claim.
                var connection = await new Http2HandOff(manager).PublishAsync(
                    lease,
                    holdPermitUntilPublished,
                    Host,
                    Port,
                    proxyHost,
                    proxyPort,
                    extraDial: null,
                    coldDial: null,
                    context.Request,
                    context,
                    cts.Token);

                Assert.AreSame(saturated.Connection, connection,
                    "the request queues on the connection that can still take it instead of failing");
                Assert.AreEqual(1, permit.CurrentCount, "the permit is released on the fallback path");
                Assert.IsTrue(context.Timeline.Any(e => e.Name == "TransportH2DialFallback"));
                Assert.IsTrue(context.Timeline.Any(e => e.Name == (proxyHost == null ? "TransportH2Init" : "TransportProxyH2Init")));
            });
        }

        private static Http2ConnectionManager CreateManager()
        {
            // Two connections per origin: a saturated connection makes the manager open another one,
            // so the hand-off really runs the preface on the new stream (#238).
            return new Http2ConnectionManager(
                new Http2Options { MaxConnectionsPerOrigin = 2, PingInterval = TimeSpan.Zero },
                new StreamingOptions());
        }

        /// <summary>A lease whose connection fails the client's preface write. A peer that closes after the
        /// preface fails the request instead (RawSocketTransportHttp2ConnectionManagementTests.EarlyRequest).</summary>
        private static ConnectionLease CreateFailingLease(SemaphoreSlim permit)
        {
            var duplex = new TestDuplexStream();
            duplex.ClientStream.Dispose();
            return CreateLease(duplex.ClientStream, permit);
        }

        private static ConnectionLease CreateLease(Stream stream, SemaphoreSlim permit)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var connection = new PooledConnection(socket, stream, Host, Port, true);
            return new ConnectionLease(null, permit, connection);
        }

        private sealed class ServerConnection
        {
            public Http2Connection Connection;
            public Http2FrameCodec Codec;
        }

        /// <summary>A published connection whose only stream slot is taken.</summary>
        private static async Task<ServerConnection> CreateSaturatedConnectionAsync(
            Http2ConnectionManager manager,
            string proxyHost,
            int proxyPort,
            CancellationToken ct)
        {
            var duplex = new TestDuplexStream();
            var serverTask = CompleteHandshakeAsync(duplex.ServerStream, ct);
            var connection = proxyHost == null
                ? await manager.GetOrCreateAsync(Host, Port, duplex.ClientStream, ct)
                : await manager.GetOrCreateAsync(Host, Port, proxyHost, proxyPort, duplex.ClientStream, ct);
            var server = new ServerConnection { Connection = connection, Codec = await serverTask };

            var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}/slow"));
            _ = connection.SendRequestAsync(request, new RequestContext(request), ct).AsTask();
            while (true)
            {
                var frame = await server.Codec.ReadFrameAsync(16384, ct);
                if (frame.Type == Http2FrameType.Headers)
                    break;
            }

            Assert.IsFalse(connection.HasFreeStreamSlot, "the connection is saturated");
            return server;
        }

        private static async Task<Http2FrameCodec> CompleteHandshakeAsync(Stream serverStream, CancellationToken ct)
        {
            await ReadPrefaceAsync(serverStream, ct);
            return await CompleteHandshakeAfterPrefaceAsync(serverStream, ct);
        }

        private static async Task ReadPrefaceAsync(Stream serverStream, CancellationToken ct)
        {
            var preface = new byte[Http2Constants.ConnectionPreface.Length];
            int read = 0;
            while (read < preface.Length)
            {
                int n = await serverStream.ReadAsync(preface, read, preface.Length - read, ct);
                if (n == 0)
                    throw new IOException("closed before the preface");
                read += n;
            }
        }

        /// <summary>Server SETTINGS (MAX_CONCURRENT_STREAMS = 1) and ACK, then waits for the client's ACK.</summary>
        private static async Task<Http2FrameCodec> CompleteHandshakeAfterPrefaceAsync(Stream serverStream, CancellationToken ct)
        {
            var codec = new Http2FrameCodec(serverStream);
            await codec.ReadFrameAsync(16384, ct);
            var settings = new byte[] { 0x00, 0x03, 0x00, 0x00, 0x00, 0x01 };
            await codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Settings,
                StreamId = 0,
                Payload = settings,
                Length = settings.Length
            }, ct);
            await codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Settings,
                Flags = Http2FrameFlags.Ack,
                StreamId = 0,
                Payload = Array.Empty<byte>(),
                Length = 0
            }, ct);

            while (true)
            {
                var frame = await codec.ReadFrameAsync(16384, ct);
                if (frame.Type == Http2FrameType.Settings && frame.HasFlag(Http2FrameFlags.Ack))
                    return codec;
            }
        }
    }
}
