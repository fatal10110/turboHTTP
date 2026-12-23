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
    /// #663: a <see cref="RawSocketTransport"/> created with <c>ownsPool: false</c> leaves the pool and the
    /// other transports on it working after its Dispose, yet ends its own requests and response bodies and
    /// gives their permits back. Every other constructor still hands the pool over.
    /// </summary>
    [TestFixture]
    public class TransportPoolOwnershipTests
    {
        // A failure bound only: every awaited event is driven by the test, never by elapsed time.
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Test]
        public void SharedPool_SurvivesTheDisposeOfOneTransport()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new PathServer();
                using var pool = new TcpConnectionPool();
                var first = CreateSharing(pool);
                using var second = CreateSharing(pool);
                using var firstClient = CreateClient(first);
                using var secondClient = CreateClient(second);

                using (var response = await firstClient.Get(server.Url("/ok")).SendBufferedAsync())
                    Assert.AreEqual("ok", response.GetBodyAsString());

                first.Dispose();

                using (var response = await secondClient.Get(server.Url("/ok")).SendBufferedAsync())
                    Assert.AreEqual("ok", response.GetBodyAsString());
                Assert.AreEqual(1, server.AcceptedCount, "the idle connection the first transport pooled was closed");
            });
        }

        [Test]
        public void NonOwningDispose_FailsItsRequestInFlight_AndGivesThePermitBack()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new PathServer();
                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                var first = CreateSharing(pool);
                using var second = CreateSharing(pool);
                using var firstClient = CreateClient(first);
                using var secondClient = CreateClient(second);

                var hanging = firstClient.Get(server.Url("/hang"))
                    .WithTimeout(TimeSpan.FromMinutes(5))
                    .SendBufferedAsync()
                    .AsTask();
                await server.WaitForHangAsync(Bound);

                first.Dispose();

                AssertNetworkError(await AwaitFailureAsync(hanging));
                await AssertServedAsync(secondClient, server);
            });
        }

        [Test]
        public void NonOwningDispose_FailsItsPendingStreamedBodyRead_AndLeavesOtherTransportsBodiesOpen()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new PathServer();
                using var pool = new TcpConnectionPool();
                var first = CreateSharing(pool);
                using var second = CreateSharing(pool);
                using var firstClient = CreateClient(first);
                using var secondClient = CreateClient(second);

                await using var ended = await StreamAsync(firstClient, server);
                await using var kept = await StreamAsync(secondClient, server);
                var buffer = new byte[16];
                Assert.AreEqual(1, await ended.Body.ReadAsync(buffer, 0, buffer.Length));
                Assert.AreEqual(1, await kept.Body.ReadAsync(buffer, 0, buffer.Length));
                var endedRead = ended.Body.ReadAsync(buffer, 0, buffer.Length);
                var keptRead = kept.Body.ReadAsync(new byte[16], 0, 16);
                Assert.AreEqual(2, pool.ActiveLeaseCountForTest);

                first.Dispose();

                AssertNetworkError(await AwaitFailureAsync(endedRead));
                Assert.AreEqual(1, pool.ActiveLeaseCountForTest, "only the first transport's lease ends");
                Assert.IsFalse(keptRead.IsCompleted, "the other transport's body read ended");

                pool.Dispose();
                await AwaitFailureAsync(keptRead);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Dispose_FailsAStreamedBodyReadThatStartsLater_WithNetworkError(bool ownsPool)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new PathServer();
                using var pool = new TcpConnectionPool();
                using var transport = new RawSocketTransport(
                    pool, new Http2Options(), new StreamingOptions(), ownsPool);
                using var client = CreateClient(transport);
                await using var response = await StreamAsync(client, server);
                var buffer = new byte[16];
                Assert.AreEqual(1, await response.Body.ReadAsync(buffer, 0, buffer.Length));

                transport.Dispose();

                AssertNetworkError(await AwaitFailureAsync(response.Body.ReadAsync(buffer, 0, buffer.Length)));
            });
        }

        [Test]
        public void NonOwningDispose_ClosesAStreamedBodyNobodyReads_AndGivesThePermitBack()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new PathServer();
                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                var first = CreateSharing(pool);
                using var second = CreateSharing(pool);
                using var firstClient = CreateClient(first);
                using var secondClient = CreateClient(second);

                await using var abandoned = await StreamAsync(firstClient, server);
                Assert.AreEqual(1, pool.ActiveLeaseCountForTest);

                first.Dispose();

                Assert.AreEqual(0, pool.ActiveLeaseCountForTest, "the unread body kept its lease");
                await AssertServedAsync(secondClient, server);
            });
        }

        [Test]
        public void Lease_ClosedByItsLifetimeToken_OnlyWhileItHoldsTheConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new PathServer();
                using var pool = new TcpConnectionPool();
                using var lifetime = new CancellationTokenSource();
                var returned = await pool.GetNewConnectionAsync("127.0.0.1", server.Port, false, CancellationToken.None);
                var held = await pool.GetNewConnectionAsync("127.0.0.1", server.Port, false, CancellationToken.None);
                var late = await pool.GetNewConnectionAsync("127.0.0.1", server.Port, false, CancellationToken.None);
                returned.CloseWhenCancelled(lifetime.Token);
                held.CloseWhenCancelled(lifetime.Token);
                returned.ReturnToPool();

                lifetime.Cancel();

                Assert.IsTrue(returned.Connection.IsAlive, "a connection already pooled was closed");
                Assert.IsFalse(held.Connection.IsAlive, "the held connection stayed open");

                late.CloseWhenCancelled(lifetime.Token);
                Assert.IsFalse(late.Connection.IsAlive, "a token that already fired did not close the connection");
                Assert.AreEqual(0, pool.ActiveLeaseCountForTest);
            });
        }

        [TestCase(false, TestName = "Dispose_ExistingConstructor_DisposesThePassedPool")]
        [TestCase(true, TestName = "Dispose_OwnershipConstructorDefault_DisposesThePassedPool")]
        public void Dispose_ByDefault_DisposesThePassedPool(bool ownershipConstructor)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new PathServer();
                var pool = new TcpConnectionPool();
                var transport = ownershipConstructor
                    ? new RawSocketTransport(pool, new Http2Options(), new StreamingOptions())
                    : new RawSocketTransport(pool);

                transport.Dispose();

                Exception error = null;
                try
                {
                    using var lease = await pool.GetConnectionAsync("127.0.0.1", server.Port, false, CancellationToken.None);
                }
                catch (ObjectDisposedException ex)
                {
                    error = ex;
                }

                Assert.IsNotNull(error, "the pool still hands out connections");
            });
        }

        [Test]
        public void OwnershipConstructor_RejectsNullArguments()
        {
            using var pool = new TcpConnectionPool();

            Assert.AreEqual("pool", Assert.Throws<ArgumentNullException>(
                () => new RawSocketTransport(null, new Http2Options(), new StreamingOptions(), ownsPool: false)).ParamName);
            Assert.AreEqual("http2Options", Assert.Throws<ArgumentNullException>(
                () => new RawSocketTransport(pool, null, new StreamingOptions(), ownsPool: false)).ParamName);
            Assert.AreEqual("streamingOptions", Assert.Throws<ArgumentNullException>(
                () => new RawSocketTransport(pool, new Http2Options(), null, ownsPool: false)).ParamName);
        }

        private static RawSocketTransport CreateSharing(TcpConnectionPool pool) =>
            new RawSocketTransport(pool, new Http2Options(), new StreamingOptions(), ownsPool: false);

        private static UHttpClient CreateClient(RawSocketTransport transport) =>
            new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = transport,
                DisposeTransport = false
            });

        private static async Task<UHttpStreamingResponse> StreamAsync(UHttpClient client, PathServer server) =>
            await client.Get(server.Url("/stream")).WithTimeout(TimeSpan.FromMinutes(5)).SendStreamingAsync();

        // With one connection per host, this completes only when the disposed transport's permit is back.
        private static async Task AssertServedAsync(UHttpClient client, PathServer server)
        {
            using var response = await client.Get(server.Url("/ok")).WithTimeout(Bound).SendBufferedAsync();
            Assert.AreEqual("ok", response.GetBodyAsString());
        }

        private static void AssertNetworkError(Exception error)
        {
            Assert.IsInstanceOf<UHttpException>(error, error.ToString());
            Assert.AreEqual(UHttpErrorType.NetworkError, ((UHttpException)error).HttpError.Type, error.ToString());
        }

        private static async Task<Exception> AwaitFailureAsync(Task task)
        {
            var winner = await Task.WhenAny(task, Task.Delay(Bound)).ConfigureAwait(false);
            Assert.AreSame(task, winner, "the operation did not end after Dispose");
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail("the operation succeeded after Dispose");
            return null;
        }

        /// <summary>
        /// Keep-alive loopback server: <c>/ok</c> gets a complete response, <c>/stream</c> a head and one of
        /// 1000 body bytes, <c>/hang</c> nothing.
        /// </summary>
        private sealed class PathServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly TaskCompletionSource<bool> _hang =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public PathServer()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = AcceptLoopAsync();
            }

            public int Port { get; }

            public int AcceptedCount
            {
                get
                {
                    lock (_clients)
                        return _clients.Count;
                }
            }

            public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

            public async Task WaitForHangAsync(TimeSpan bound)
            {
                var winner = await Task.WhenAny(_hang.Task, Task.Delay(bound)).ConfigureAwait(false);
                Assert.AreSame(_hang.Task, winner, "the server never received the /hang request");
            }

            private async Task AcceptLoopAsync()
            {
                while (true)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        return; // stopped
                    }

                    lock (_clients)
                        _clients.Add(client);
                    _ = ServeAsync(client);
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
                            int n = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                            if (n == 0)
                                return;
                            received.Append(Encoding.ASCII.GetString(buffer, 0, n));
                        }

                        var path = received.ToString().Split(' ')[1];
                        received.Remove(0, end + 4);
                        if (path == "/hang")
                        {
                            _hang.TrySetResult(true);
                            continue;
                        }

                        var response = Encoding.ASCII.GetBytes(path == "/stream"
                            ? "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\nx"
                            : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
                        await stream.WriteAsync(response, 0, response.Length).ConfigureAwait(false);
                    }
                }
                catch (Exception)
                {
                    // The client closed the connection.
                }
            }

            public void Dispose()
            {
                _listener.Stop();
                lock (_clients)
                {
                    foreach (var client in _clients)
                        client.Dispose();
                }
            }
        }
    }
}
