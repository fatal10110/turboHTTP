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
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #671 (delivered by #1227): when <see cref="StreamingOptions.StreamingResponseIdleTimeoutMs"/> ends a
    /// stalled streamed HTTP/1.1 body read, the half-open connection is closed and its lease and per-host
    /// permit go back to the pool exactly once: a new request to the host gets the permit on a new
    /// connection, and disposing the timed-out response afterwards does not hand out a second permit.
    /// </summary>
    [TestFixture]
    public sealed class StreamingIdleTimeoutLeaseReleaseTests
    {
        [Test]
        public void IdleTimeout_ReleasesTheLeaseAndPermitExactlyOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new StallingServer();
                var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                using var client = CreateClient(pool, idleTimeoutMs: 200);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var uri = new Uri($"http://127.0.0.1:{server.Port}/stall");

                var stalled = await client.SendStreamingAsync(new UHttpRequest(HttpMethod.GET, uri), cts.Token);
                var buffer = new byte[64];
                Assert.Greater(await stalled.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token), 0);

                // The server holds the connection open: only the idle timer ends this read.
                var error = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await stalled.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token));
                Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
                Assert.AreEqual(0, pool.ActiveLeaseCountForTest, "The timed-out body kept its lease.");

                // The one permit is free again, without disposing the response: the next request gets it on a
                // new connection (the half-open one was closed, not pooled).
                using (var next = await client.SendStreamingAsync(new UHttpRequest(HttpMethod.GET, uri), cts.Token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, next.StatusCode);
                    Assert.AreEqual(2, server.AcceptCount, "The timed-out connection was reused.");

                    // Disposing the timed-out response now must not give its permit back a second time.
                    stalled.Dispose();
                    var overCap = pool.GetConnectionAsync("127.0.0.1", server.Port, false, cts.Token).AsTask();
                    Assert.AreEqual(1, pool.PermitWaiterCount,
                        "A second permit was handed out: the timed-out lease released its permit twice.");
                    Assert.IsFalse(overCap.IsCompleted);

                    next.Dispose();
                    using var lease = await overCap;
                    Assert.IsNotNull(lease.Connection);
                }
            }, TimeSpan.FromSeconds(30));
        }

        private static UHttpClient CreateClient(TcpConnectionPool pool, int idleTimeoutMs)
        {
            var streaming = new StreamingOptions { StreamingResponseIdleTimeoutMs = idleTimeoutMs };
            return new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = new RawSocketTransport(pool, TlsBackend.Auto, new Http2Options(), streaming),
                DisposeTransport = true
            });
        }

        /// <summary>
        /// Answers every connection with a 100-byte Content-Length head and its first 5 bytes, then holds the
        /// connection open. Counts connections; they close on Dispose.
        /// </summary>
        private sealed class StallingServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly object _lock = new object();
            private int _acceptCount;

            public StallingServer()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = Task.Run(AcceptLoopAsync);
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            public int AcceptCount => Volatile.Read(ref _acceptCount);

            private async Task AcceptLoopAsync()
            {
                while (!_cts.IsCancellationRequested)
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
                        _clients.Add(client);
                    Interlocked.Increment(ref _acceptCount);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    var request = new byte[4096];
                    var received = new StringBuilder();
                    while (received.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
                    {
                        int read = await stream.ReadAsync(request, 0, request.Length, _cts.Token);
                        if (read == 0)
                            return;
                        received.Append(Encoding.ASCII.GetString(request, 0, read));
                    }

                    var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nhello");
                    await stream.WriteAsync(bytes, 0, bytes.Length, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
                catch (Exception ex) when (ex is System.IO.IOException || ex is ObjectDisposedException ||
                                           ex is OperationCanceledException || ex is SocketException)
                {
                    // The client closed the connection or the server is shutting down.
                }
            }

            public void Dispose()
            {
                _cts.Cancel();
                _listener.Stop();
                lock (_lock)
                {
                    foreach (var client in _clients)
                        client.Dispose();
                    _clients.Clear();
                }

                _cts.Dispose();
            }
        }
    }
}
