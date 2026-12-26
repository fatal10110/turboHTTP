using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Connection;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #854: the HTTP pool and the WebSocket transport dial through one <see cref="ConnectionDialer"/>, and each
    /// keeps the errors, lookups and NAT64 state it had. The resolver, the DNS timeout's delay and the TCP
    /// connect are test seams; a connect timeout runs against an address that never answers.
    /// </summary>
    [TestFixture]
    public sealed class ConnectionDialerTests
    {
        // Only for the tests that expect it to expire; every other dial runs under Guard.
        private static readonly TimeSpan ShortConnectTimeout = TimeSpan.FromMilliseconds(200);

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        private static readonly IPAddress[] TwoAddresses =
        {
            IPAddress.Parse("192.0.2.1"), IPAddress.Parse("192.0.2.2")
        };

        [Test]
        public void AllFailedRace_KeepsTheStackTraceOfTheFirstFailure([Values(false, true)] bool webSocket)
        {
            // Two addresses: the connector reports several failures as an AggregateException, which the dialer
            // unwraps. The WebSocket path used to rethrow with "throw", which reset the stack trace.
            var error = AssertAsync.ThrowsAsync<SocketException>(
                () => DialAsync(webSocket, RefuseConnectionAsync), Guard);

            Assert.AreEqual(SocketError.ConnectionRefused, error.SocketErrorCode);
            // An Android IL2CPP player reports empty stack traces (#1940): there is nothing to keep there.
            var direct = Assert.Throws<SocketException>(ThrowConnectionRefused).StackTrace ?? string.Empty;
            if (direct.Contains(nameof(ThrowConnectionRefused)))
                StringAssert.Contains(nameof(ThrowConnectionRefused), error.StackTrace);
        }

        [Test]
        public void Pool_ConnectTimeout_IsUHttpTimeout()
        {
            using var pool = new TcpConnectionPool(connectTimeout: ShortConnectTimeout) { SocketConnectHook = NeverConnectAsync };

            var error = AssertAsync.ThrowsAsync<UHttpException>(async () =>
            {
                using var lease = await pool.GetConnectionAsync("192.0.2.1", 80, secure: false, CancellationToken.None);
            }, Guard);

            Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
            Assert.AreEqual("TCP connect timed out after 200ms", error.HttpError.Message);
            Assert.IsInstanceOf<TimeoutException>(error.HttpError.InnerException);
        }

        [Test]
        public void WebSocket_ConnectTimeout_StaysTimeoutException()
        {
            AssertAsync.ThrowsAsync<TimeoutException>(
                () => DialAsync(webSocket: true, NeverConnectAsync, connectTimeout: ShortConnectTimeout), Guard);
        }

        [Test]
        public void WebSocket_ProxyConnectTimeout_IsProxyConnectionFailed()
        {
            var proxy = new WebSocketProxySettings(new Uri("http://proxy.test:3128"));

            var error = AssertAsync.ThrowsAsync<WebSocketException>(
                () => DialAsync(webSocket: true, NeverConnectAsync, proxy, ShortConnectTimeout), Guard);

            Assert.AreEqual(WebSocketError.ProxyConnectionFailed, error.Error, error.ToString());
            Assert.IsInstanceOf<TimeoutException>(error.InnerException);
        }

        [Test]
        public void Pool_DnsTimeout_IsUHttpTimeout()
        {
            using var pool = new TcpConnectionPool(
                new TcpConnectionPoolSeams(dnsResolver: NeverResolve), dnsTimeout: TimeSpan.FromSeconds(7))
            {
                DnsTimeoutDelayHook = (timeoutMs, token) => Task.CompletedTask
            };

            var error = AssertAsync.ThrowsAsync<UHttpException>(
                () => pool.ResolveDnsAsync("slow.test", CancellationToken.None), Guard);

            Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
            Assert.AreEqual("DNS resolution timed out after 7000ms", error.HttpError.Message);
        }

        [Test]
        public void WebSocket_DnsTimeout_IsDnsResolutionFailed()
        {
            var error = AssertAsync.ThrowsAsync<WebSocketException>(
                () => RawSocketWebSocketTransport.ResolveDnsAsync(
                    "slow.test", 7000, NeverResolve, CancellationToken.None, (timeoutMs, token) => Task.CompletedTask),
                Guard);

            Assert.AreEqual(WebSocketError.DnsResolutionFailed, error.Error, error.ToString());
            StringAssert.Contains("DNS resolution timed out after 7000ms.", error.Message);
            Assert.IsInstanceOf<TimeoutException>(error.InnerException);
        }

        [Test]
        public void Resolve_ReportsASharedLookupOnlyWhenItTimedOut()
        {
            var lookup = NeverResolve("shared.test");
            var timedOut = new ConcurrentQueue<Task<IPAddress[]>>();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            Task<IPAddress[]> Resolve(CancellationToken ct) => ConnectionDialer.ResolveAsync(
                "shared.test",
                1000,
                host => lookup,
                timeoutMs => new TimeoutException(),
                ct,
                (host, task) => timedOut.Enqueue(task),
                (timeoutMs, token) => Task.CompletedTask);

            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => Resolve(cancelled.Token), Guard);
            Assert.IsEmpty(timedOut, "A cancelled dial gave up the lookup other dials still wait on.");

            AssertAsync.ThrowsAsync<TimeoutException>(() => Resolve(CancellationToken.None), Guard);
            CollectionAssert.AreEqual(new[] { lookup }, timedOut);
        }

        [Test]
        public void WebSocket_LiteralWithoutIpv4Route_ConnectsThroughNat64_AndDiscoversThePrefixPerDial()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new LoopbackServer();
                int prefixLookups = 0;
                Task<IPAddress[]> Resolve(string host)
                {
                    if (host != Nat64AddressSynthesizer.WellKnownName)
                        return Task.FromResult(new[] { IPAddress.Parse(host) });
                    Interlocked.Increment(ref prefixLookups);
                    return Task.FromResult(new[] { IPAddress.Parse("64:ff9b::c000:aa") });
                }

                using var transport = new RawSocketWebSocketTransport(TlsBackend.Auto, null, Resolve)
                {
                    SocketConnectHook = (address, port, ct) => address.AddressFamily == AddressFamily.InterNetwork
                        ? throw new SocketException((int)SocketError.NetworkUnreachable)
                        : server.ConnectAsync()
                };

                for (int dial = 1; dial <= 2; dial++)
                {
                    using var stream = await transport.ConnectAsync(
                        new Uri("ws://8.8.8.8/"), Options(), CancellationToken.None);
                    Assert.IsInstanceOf<HoldingNetworkStream>(stream);
                    Assert.AreEqual(dial, Volatile.Read(ref prefixLookups), "ipv4only.arpa lookups");
                }
            }, Guard);
        }

        [TestCase(SocketIoMode.NetworkStream, typeof(HoldingNetworkStream))]
        [TestCase(SocketIoMode.Saea, typeof(SocketChannelStream))]
        [TestCase(SocketIoMode.PollSelect, typeof(SocketChannelStream))]
        public void BaseStream_FollowsTheIoMode_AndOwnsTheSocket(SocketIoMode mode, Type expected)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new LoopbackServer();
                var socket = await server.ConnectAsync();

                using (var stream = ConnectionDialer.CreateBaseStream(socket, mode))
                    Assert.IsInstanceOf(expected, stream);

                Assert.IsFalse(socket.Connected, "Disposing the base stream left its socket open.");
            }, Guard);
        }

        private static WebSocketConnectionOptions Options(
            WebSocketProxySettings proxy = null, TimeSpan? connectTimeout = null) =>
            new WebSocketConnectionOptions
            {
                AllowCleartext = true,
                ConnectTimeout = connectTimeout ?? Guard,
                ProxySettings = proxy
            };

        // One cleartext dial through the pool or the WebSocket transport.
        private static async Task DialAsync(
            bool webSocket,
            Func<IPAddress, int, CancellationToken, Task<Socket>> connector,
            WebSocketProxySettings proxy = null,
            TimeSpan? connectTimeout = null)
        {
            if (webSocket)
            {
                using var transport = new RawSocketWebSocketTransport(
                    TlsBackend.Auto, null, name => Task.FromResult(TwoAddresses))
                {
                    SocketConnectHook = connector
                };
                using var stream = await transport.ConnectAsync(
                    new Uri("ws://dial.test/"), Options(proxy, connectTimeout), CancellationToken.None);
                return;
            }

            using var pool = new TcpConnectionPool(
                new TcpConnectionPoolSeams(dnsResolver: name => Task.FromResult(TwoAddresses)), dnsTimeout: Guard)
            {
                SocketConnectHook = connector
            };
            using var lease = await pool.GetConnectionAsync("dial.test", 80, secure: false, CancellationToken.None);
        }

        private static async Task<Socket> RefuseConnectionAsync(IPAddress address, int port, CancellationToken ct)
        {
            await Task.Yield();
            ThrowConnectionRefused();
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowConnectionRefused() =>
            throw new SocketException((int)SocketError.ConnectionRefused);

        private static async Task<Socket> NeverConnectAsync(IPAddress address, int port, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }

        private static Task<IPAddress[]> NeverResolve(string host) =>
            new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously).Task;

        private sealed class LoopbackServer : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);

            public LoopbackServer() => _listener.Start();

            public async Task<Socket> ConnectAsync()
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(_listener.LocalEndpoint);
                    return socket;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }

            public void Dispose() => _listener.Stop();
        }
    }
}
