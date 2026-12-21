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

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #808: the per-host connection cap of the default pools comes from its own constant,
    /// <see cref="PlatformConfig.RecommendedMaxConnectionsPerHost"/> (16 in the Editor and on desktop, 8 on
    /// iOS/Android players), and a fan-out of 20 requests to one HTTP/1.1 origin never opens more connections.
    /// </summary>
    [TestFixture]
    public class TcpConnectionPoolPerHostLimitTests
    {
        private const int RequestCount = 20;

        [Test]
        public void ConnectionPoolOptions_DefaultsToThePerHostConstant()
        {
            Assert.AreEqual(
                PlatformConfig.RecommendedMaxConnectionsPerHost,
                new ConnectionPoolOptions().MaxConnectionsPerHost);
        }

        [TestCase(false, TestName = "FanOut_DefaultTransportPool_OpensNoMoreThanThePerHostLimit")]
        [TestCase(true, TestName = "FanOut_DefaultPoolOptionsTransport_OpensNoMoreThanThePerHostLimit")]
        public void FanOut_OpensNoMoreThanThePerHostLimit(bool fromPoolOptions)
        {
            int limit = PlatformConfig.RecommendedMaxConnectionsPerHost;
            Assert.That(limit, Is.LessThan(RequestCount), "The fan-out must exceed the per-host limit.");

            AssertAsync.Run(async () =>
            {
                using var server = new HoldingServer();
                using var transport = fromPoolOptions
                    ? (RawSocketTransport)RawSocketTransport.Registration.CreateWithOptions(
                        TlsBackend.Auto, new ConnectionPoolOptions(), new Http2Options(), new StreamingOptions())
                    : new RawSocketTransport();

                var handlers = new BufferedResponseCollectorHandler[RequestCount];
                var dispatches = new Task[RequestCount];
                for (int i = 0; i < RequestCount; i++)
                {
                    var request = TestHelpers.AllowLoopbackCleartext(new UHttpRequest(
                            HttpMethod.GET,
                            new Uri($"http://127.0.0.1:{server.Port}/r{i}"))
                        .WithTimeout(TimeSpan.FromMinutes(5)));
                    var context = new RequestContext(request);
                    handlers[i] = new BufferedResponseCollectorHandler(request, context, CancellationToken.None);
                    dispatches[i] = transport.DispatchAsync(request, handlers[i], context, CancellationToken.None);
                }

                // A direct cleartext dispatch reaches the pool's per-host permit before DispatchAsync returns:
                // the first `limit` requests took a permit, every later one is counted as a waiter (#1333).
                Assert.AreEqual(RequestCount - limit, transport.Pool.PermitWaiterCount,
                    "The pool did not hold the requests above the per-host limit at the permit.");

                // The server answers nothing yet, so every permit stays held by a connection with a request on it.
                await server.WaitForHeadCountAsync(limit);
                Assert.AreEqual(limit, server.AcceptCount, "More connections were opened than the per-host limit.");
                Assert.AreEqual(limit, server.HeadCount);
                Assert.AreEqual(RequestCount - limit, transport.Pool.PermitWaiterCount);

                server.ReleaseResponses();
                await Task.WhenAll(dispatches);

                for (int i = 0; i < RequestCount; i++)
                {
                    handlers[i].EnsureCompleted();
                    using var response = await handlers[i].ResponseTask;
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "request " + i);
                }

                Assert.AreEqual(RequestCount, server.HeadCount);
                // The waiting requests reused the kept-alive connections: none opened one of its own.
                Assert.That(server.AcceptCount, Is.LessThanOrEqualTo(limit),
                    "The fan-out opened more connections than the per-host limit.");
            });
        }

        /// <summary>
        /// Loopback HTTP/1.1 server that counts accepted connections and request heads, and holds every
        /// response until <see cref="ReleaseResponses"/>; then it answers each head with a kept-alive 200.
        /// </summary>
        private sealed class HoldingServer : IDisposable
        {
            private static readonly byte[] Response =
                Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: keep-alive\r\n\r\nok");

            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly TaskCompletionSource<bool> _release =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly object _lock = new object();
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly List<KeyValuePair<int, TaskCompletionSource<bool>>> _headWaiters =
                new List<KeyValuePair<int, TaskCompletionSource<bool>>>();
            private int _acceptCount;
            private int _headCount;

            public HoldingServer()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = Task.Run(AcceptLoopAsync);
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
            public int AcceptCount => Volatile.Read(ref _acceptCount);
            public int HeadCount => Volatile.Read(ref _headCount);

            public void ReleaseResponses() => _release.TrySetResult(true);

            /// <summary>Completes once <paramref name="count"/> request heads were read, on any connection.</summary>
            public Task WaitForHeadCountAsync(int count)
            {
                lock (_lock)
                {
                    if (_headCount >= count)
                        return Task.CompletedTask;

                    var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _headWaiters.Add(new KeyValuePair<int, TaskCompletionSource<bool>>(count, waiter));
                    return waiter.Task;
                }
            }

            private async Task AcceptLoopAsync()
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException)
                    {
                        if (_cts.IsCancellationRequested)
                            break;
                        continue;
                    }

                    lock (_lock)
                    {
                        _clients.Add(client);
                        Interlocked.Increment(ref _acceptCount);
                    }

                    _ = Task.Run(() => ServeAsync(client));
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    int filled = 0;
                    while (!_cts.IsCancellationRequested)
                    {
                        int end = IndexOfHeadEnd(buffer, filled);
                        if (end < 0)
                        {
                            if (filled == buffer.Length)
                                return;
                            int read = await stream.ReadAsync(buffer, filled, buffer.Length - filled, _cts.Token)
                                .ConfigureAwait(false);
                            if (read == 0)
                                return;
                            filled += read;
                            continue;
                        }

                        // GET requests carry no body: the head ends the request.
                        int consumed = end + 4;
                        Buffer.BlockCopy(buffer, consumed, buffer, 0, filled - consumed);
                        filled -= consumed;
                        OnHead();

                        await _release.Task.ConfigureAwait(false);
                        await stream.WriteAsync(Response, 0, Response.Length, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception)
                {
                    // The client closed the connection or the server is shutting down.
                }
            }

            private void OnHead()
            {
                lock (_lock)
                {
                    int heads = Interlocked.Increment(ref _headCount);
                    for (int i = _headWaiters.Count - 1; i >= 0; i--)
                    {
                        if (_headWaiters[i].Key > heads)
                            continue;
                        _headWaiters[i].Value.TrySetResult(true);
                        _headWaiters.RemoveAt(i);
                    }
                }
            }

            private static int IndexOfHeadEnd(byte[] buffer, int count)
            {
                for (int i = 0; i + 3 < count; i++)
                {
                    if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                        return i;
                }

                return -1;
            }

            public void Dispose()
            {
                _cts.Cancel();
                _release.TrySetResult(true);
                _listener.Stop();
                lock (_lock)
                {
                    foreach (var client in _clients)
                    {
                        try
                        {
                            client.Close();
                        }
                        catch (Exception)
                        {
                            // Already closed.
                        }
                    }

                    _clients.Clear();
                }
            }
        }
    }
}
