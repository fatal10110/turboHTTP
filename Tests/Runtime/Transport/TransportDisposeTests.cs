using System;
using System.Collections.Generic;
using System.IO;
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
    /// #858: disposing <see cref="TcpConnectionPool"/> or <see cref="RawSocketTransport"/> fences the work in
    /// flight: permit waiters complete with <see cref="ObjectDisposedException"/>, outstanding leases lose
    /// their connection, and in-flight HTTP/1.1 exchanges fail promptly with a network error.
    /// </summary>
    [TestFixture]
    public class TransportDisposeTests
    {
        // A failure bound only: every awaited event is driven by the test, never by elapsed time.
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Test]
        public void PoolDispose_CompletesPermitWaiterWithObjectDisposedException()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new SilentServer();
                var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                var lease = await pool.GetConnectionAsync("127.0.0.1", server.Port, false, CancellationToken.None);

                var waiter = pool.GetConnectionAsync("127.0.0.1", server.Port, false, CancellationToken.None).AsTask();
                Assert.IsFalse(waiter.IsCompleted, "the second acquire did not wait for the per-host permit");

                pool.Dispose();

                var error = await AwaitFailureAsync(waiter);
                Assert.IsInstanceOf<ObjectDisposedException>(error, error.ToString());
                Assert.DoesNotThrow(() => lease.Dispose());
            });
        }

        [Test]
        public void PoolDispose_ClosesOutstandingLeaseConnections()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new SilentServer();
                var pool = new TcpConnectionPool();
                var lease = await pool.GetConnectionAsync("127.0.0.1", server.Port, false, CancellationToken.None);
                Assert.IsTrue(lease.Connection.IsAlive);
                Assert.AreEqual(1, pool.ActiveLeaseCountForTest);

                pool.Dispose();

                Assert.IsFalse(lease.Connection.IsAlive, "the outstanding lease kept its connection open");
                Assert.AreEqual(0, pool.ActiveLeaseCountForTest);
                Assert.DoesNotThrow(() => lease.ReturnToPool());
                Assert.DoesNotThrow(() => lease.Dispose());
            });
        }

        [Test]
        public void PoolLease_ReturnedOrDisposed_IsNoLongerTracked()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new SilentServer();
                using var pool = new TcpConnectionPool();
                var returned = await pool.GetConnectionAsync("127.0.0.1", server.Port, false, CancellationToken.None);
                var disposed = await pool.GetNewConnectionAsync("127.0.0.1", server.Port, false, CancellationToken.None);
                Assert.AreEqual(2, pool.ActiveLeaseCountForTest);

                returned.ReturnToPool();
                returned.Dispose();
                disposed.Dispose();

                Assert.AreEqual(0, pool.ActiveLeaseCountForTest);
            });
        }

        [Test]
        public void TransportDispose_FailsInFlightHttp11RequestPromptlyWithNetworkError()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new SilentServer();
                var transport = new RawSocketTransport();
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    AllowCleartext = true,
                    Transport = transport,
                    DisposeTransport = false
                });

                // The deadline is far beyond the bound: only the Dispose can end the request in time.
                var send = client.Get($"http://127.0.0.1:{server.Port}/hang")
                    .WithTimeout(TimeSpan.FromMinutes(5))
                    .SendBufferedAsync()
                    .AsTask();
                await server.WaitForRequestHeadAsync(Bound);

                transport.Dispose();

                var error = await AwaitFailureAsync(send);
                Assert.IsInstanceOf<UHttpException>(error, error.ToString());
                Assert.AreEqual(UHttpErrorType.NetworkError, ((UHttpException)error).HttpError.Type, error.ToString());
            });
        }

        [Test]
        public void TransportDispose_FailsBufferedRequestMidBodyWithNetworkError()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new SilentServer(
                    "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\nConnection: keep-alive\r\n\r\nx");
                var transport = new RawSocketTransport();
                var request = TestHelpers.AllowLoopbackCleartext(new UHttpRequest(
                        HttpMethod.GET,
                        new Uri($"http://127.0.0.1:{server.Port}/partial"))
                    .WithTimeout(TimeSpan.FromMinutes(5)));
                var handler = new BodyReadingHandler();

                var dispatch = transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None);
                // The head was parsed and the first body byte consumed: only the handler's body read, inside
                // the dispatch, can observe the Dispose now (the phase before the head is covered above).
                await handler.WaitForFirstBodyByteAsync(Bound);

                transport.Dispose();

                // DispatchAsync reports a mapped failure through OnResponseError, as the buffering handler sees it.
                var winner = await Task.WhenAny(dispatch, Task.Delay(Bound));
                Assert.AreSame(dispatch, winner, "the dispatch did not end after Dispose");
                await dispatch;
                Assert.IsTrue(handler.BodyReadFailed, "the dispatch did not fail through the body read");
                var error = handler.Error;
                Assert.IsNotNull(error, "the dispatch failure did not reach OnResponseError");
                Assert.AreEqual(UHttpErrorType.NetworkError, error.HttpError.Type, error.ToString());
            });
        }

        [Test]
        public void TransportDispose_FailsPendingStreamedBodyRead()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new SilentServer(
                    "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\nConnection: keep-alive\r\n\r\nx");
                var transport = new RawSocketTransport();
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    AllowCleartext = true,
                    Transport = transport,
                    DisposeTransport = false
                });

                await using var response = await client.Get($"http://127.0.0.1:{server.Port}/stream")
                    .WithTimeout(TimeSpan.FromMinutes(5))
                    .SendStreamingAsync();
                var buffer = new byte[16];
                Assert.AreEqual(1, await response.Body.ReadAsync(buffer, 0, buffer.Length));

                var pendingRead = response.Body.ReadAsync(buffer, 0, buffer.Length);
                Assert.IsFalse(pendingRead.IsCompleted, "the body read did not wait for the server");

                transport.Dispose();

                var error = await AwaitFailureAsync(pendingRead);
                Assert.IsInstanceOf<UHttpException>(error, error.ToString());
                Assert.AreEqual(UHttpErrorType.NetworkError, ((UHttpException)error).HttpError.Type, error.ToString());
            });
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
        /// Reads the body inside <see cref="IHttpHandler.OnResponseStartAsync"/>, as the buffering handler does,
        /// and signals once the first body byte was consumed.
        /// </summary>
        private sealed class BodyReadingHandler : IHttpHandler
        {
            private readonly TaskCompletionSource<bool> _firstByte =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _bodyReadFailed;

            public bool BodyReadFailed => Volatile.Read(ref _bodyReadFailed) != 0;

            public async Task WaitForFirstBodyByteAsync(TimeSpan bound)
            {
                var winner = await Task.WhenAny(_firstByte.Task, Task.Delay(bound)).ConfigureAwait(false);
                Assert.AreSame(_firstByte.Task, winner, "the handler never received the first body byte");
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                var buffer = new byte[16];
                try
                {
                    int read;
                    do
                    {
                        read = await body.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                        if (read > 0)
                            _firstByte.TrySetResult(true);
                    }
                    while (read > 0);
                }
                catch
                {
                    Volatile.Write(ref _bodyReadFailed, 1);
                    throw;
                }
            }

            public UHttpException Error { get; private set; }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }

        /// <summary>
        /// Loopback server that accepts every connection, reads one request head, optionally writes a fixed
        /// response prefix, and then never writes again.
        /// </summary>
        private sealed class SilentServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly string _responsePrefix;
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly TaskCompletionSource<bool> _requestHead =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _disposed;

            public SilentServer(string responsePrefix = null)
            {
                _responsePrefix = responsePrefix;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = AcceptLoopAsync();
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            public async Task WaitForRequestHeadAsync(TimeSpan bound)
            {
                var winner = await Task.WhenAny(_requestHead.Task, Task.Delay(bound)).ConfigureAwait(false);
                Assert.AreSame(_requestHead.Task, winner, "the server never received the request head");
            }

            private async Task AcceptLoopAsync()
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    lock (_clients)
                    {
                        _clients.Add(client);
                    }

                    _ = ServeAsync(client);
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var head = new StringBuilder();
                    while (head.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
                    {
                        int n = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                        if (n == 0)
                            return;
                        head.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    }

                    if (_responsePrefix != null)
                    {
                        var bytes = Encoding.ASCII.GetBytes(_responsePrefix);
                        await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    }

                    _requestHead.TrySetResult(true);
                }
                catch (Exception)
                {
                    // The client closed the connection.
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                _listener.Stop();
                lock (_clients)
                {
                    foreach (var client in _clients)
                        client.Dispose();
                    _clients.Clear();
                }
            }
        }
    }
}
