using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #1504: a forwarded <c>http://</c> request through a proxy counts its per-host permit per origin
    /// (proxy x origin), counts against the proxy endpoint cap it shares with CONNECT tunnels, and leaves the
    /// per-host cap of direct connections to the proxy host alone. Idle forward-proxy connections stay shared
    /// by every origin. The loopback proxy below answers <c>/ok</c> requests and holds every other one open.
    /// </summary>
    [TestFixture]
    public sealed class ForwardedProxyPermitTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [Test]
        public void ForwardedRequestsToDifferentOrigins_DoNotShareThePerHostPermit()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ForwardProxy();
                var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                using var client = CreateClient(pool, proxy.Port);
                using var cts = new CancellationTokenSource();

                var first = Send(client, "http://a.example/hold", cts.Token);
                Assert.IsTrue(await proxy.WaitForRequestAsync(Guard), "The first forwarded request never reached the proxy.");

                // Before #1504 both origins counted against one per-host permit under the proxy host key.
                var second = Send(client, "http://b.example/hold", cts.Token);
                Assert.IsTrue(await proxy.WaitForRequestAsync(Guard),
                    "A forwarded request to another origin waited for the first origin's per-host permit.");
                Assert.AreEqual(2, proxy.AcceptCount);

                // The same origin keeps its per-host cap: the forward permit key the transport uses is taken.
                var sameOrigin = pool.GetProxyConnectionAsync(
                    "127.0.0.1",
                    proxy.Port,
                    secure: false,
                    ProxyConnector.BuildForwardProxyPoolKey("127.0.0.1", proxy.Port),
                    ProxyConnector.BuildForwardProxyPermitKey("127.0.0.1", proxy.Port, "a.example", 80),
                    skipIdle: false,
                    cts.Token).AsTask();
                Assert.AreEqual(1, pool.PermitWaiterCount, "A second connection to the same origin did not wait.");

                cts.Cancel();
                await ObserveAsync(first, second, sameOrigin);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void ForwardedRequest_CountsAgainstTheProxyEndpointCapSharedWithTunnels()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ForwardProxy();
                var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(maxConnectionsPerProxy: 1), maxConnectionsPerHost: 4);
                using var client = CreateClient(pool, proxy.Port);
                using var cts = new CancellationTokenSource();

                var forwarded = Send(client, "http://a.example/hold", cts.Token);
                Assert.IsTrue(await proxy.WaitForRequestAsync(Guard), "The forwarded request never reached the proxy.");

                // Before #1504 a forwarded connection took no proxy endpoint permit, so the tunnel did not wait.
                var tunnel = pool.GetConnectionAsync(
                    "127.0.0.1",
                    proxy.Port,
                    false,
                    ProxyConnector.BuildConnectTunnelPoolKey("127.0.0.1", proxy.Port, "c.example", 443),
                    cts.Token).AsTask();
                Assert.AreEqual(1, pool.PermitWaiterCount, "A tunnel exceeded the proxy endpoint cap of 1.");
                Assert.IsFalse(tunnel.IsCompleted);

                cts.Cancel();
                await ObserveAsync(forwarded, tunnel);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void ForwardedRequest_LeavesThePerHostCapOfDirectConnectionsToTheProxyHost()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ForwardProxy();
                var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                using var client = CreateClient(pool, proxy.Port);
                using var cts = new CancellationTokenSource();

                var forwarded = Send(client, "http://a.example/hold", cts.Token);
                Assert.IsTrue(await proxy.WaitForRequestAsync(Guard), "The forwarded request never reached the proxy.");

                // Before #1504 the forwarded request held the direct per-host permit of 127.0.0.1:port.
                var direct = pool.GetConnectionAsync("127.0.0.1", proxy.Port, false, cts.Token);
                Assert.AreEqual(0, pool.PermitWaiterCount, "A direct connection to the proxy host waited for a forwarded request.");
                using (var lease = await direct)
                    Assert.IsFalse(lease.Connection.IsReused);

                cts.Cancel();
                await ObserveAsync(forwarded);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void IdleForwardProxyConnection_IsReusedAcrossOrigins()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ForwardProxy();
                var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                using var client = CreateClient(pool, proxy.Port);

                using (var first = await client.Get("http://a.example/ok").WithTimeout(Guard).SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
                using (var second = await client.Get("http://b.example/ok").WithTimeout(Guard).SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);

                Assert.AreEqual(1, proxy.AcceptCount, "The second origin did not reuse the idle forward-proxy connection.");
                CollectionAssert.AreEqual(
                    new[] { "GET http://a.example/ok HTTP/1.1", "GET http://b.example/ok HTTP/1.1" },
                    proxy.RequestLines);
            }, TimeSpan.FromSeconds(30));
        }

        private static UHttpClient CreateClient(TcpConnectionPool pool, int proxyPort)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = new RawSocketTransport(pool),
                DisposeTransport = true,
                Proxy = new ProxySettings
                {
                    Address = new Uri($"http://127.0.0.1:{proxyPort}"),
                    UseEnvironmentVariables = false
                }
            });
        }

        private static Task Send(UHttpClient client, string url, CancellationToken ct)
        {
            return Task.Run(async () =>
            {
                using var response = await client.Get(url).WithTimeout(TimeSpan.FromSeconds(30)).SendBufferedAsync(ct);
            });
        }

        // The held requests end by cancellation (or by the pool's teardown); only their completion matters.
        private static async Task ObserveAsync(params Task[] tasks)
        {
            foreach (var task in tasks)
            {
                try
                {
                    await task;
                }
                catch (Exception ex) when (ex is OperationCanceledException || ex is UHttpException ||
                                           ex is ObjectDisposedException)
                {
                    // Expected: the test cancelled the held request or wait.
                }
            }
        }

        /// <summary>
        /// A forward proxy that answers itself: <c>/ok</c> requests get a 200 on a keep-alive connection, any
        /// other request is read and never answered. Counts connections and request lines.
        /// </summary>
        private sealed class ForwardProxy : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly List<string> _requestLines = new List<string>();
            private readonly object _lock = new object();
            private readonly SemaphoreSlim _requestSeen = new SemaphoreSlim(0);
            private int _acceptCount;
            private volatile bool _disposed;

            public ForwardProxy()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = Task.Run(AcceptLoopAsync);
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            public int AcceptCount => Volatile.Read(ref _acceptCount);

            public string[] RequestLines
            {
                get
                {
                    lock (_lock)
                        return _requestLines.ToArray();
                }
            }

            /// <summary>Waits (bounded by <paramref name="guard"/>) for the next request head to arrive.</summary>
            public Task<bool> WaitForRequestAsync(TimeSpan guard) => _requestSeen.WaitAsync(guard);

            private async Task AcceptLoopAsync()
            {
                while (!_disposed)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException || ex is SocketException ||
                                               ex is InvalidOperationException)
                    {
                        // The listener stopped (Dispose).
                        return;
                    }

                    lock (_lock)
                    {
                        if (_disposed)
                        {
                            client.Dispose();
                            return;
                        }

                        _clients.Add(client);
                    }

                    Interlocked.Increment(ref _acceptCount);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var received = new StringBuilder();
                    while (true)
                    {
                        int end;
                        while ((end = received.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0)
                        {
                            int read = await stream.ReadAsync(buffer, 0, buffer.Length);
                            if (read == 0)
                                return;
                            received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                        }

                        var head = received.ToString(0, end);
                        received.Remove(0, end + 4);
                        var requestLine = head.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
                        lock (_lock)
                            _requestLines.Add(requestLine);
                        _requestSeen.Release();

                        if (requestLine.IndexOf("/ok ", StringComparison.Ordinal) < 0)
                            return; // Held: never answered; the connection closes on Dispose.

                        var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
                        await stream.WriteAsync(reply, 0, reply.Length);
                        await stream.FlushAsync();
                    }
                }
                catch (Exception ex) when (ex is System.IO.IOException || ex is ObjectDisposedException ||
                                           ex is SocketException)
                {
                    // The client closed the connection or the proxy is shutting down.
                }
            }

            public void Dispose()
            {
                _disposed = true;
                _listener.Stop();
                lock (_lock)
                {
                    foreach (var client in _clients)
                        client.Dispose();
                    _clients.Clear();
                }
            }
        }
    }
}
