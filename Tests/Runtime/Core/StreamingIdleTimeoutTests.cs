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

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1227: <see cref="StreamingOptions.StreamingResponseIdleTimeoutMs"/> bounds how long one read of a
    /// streamed HTTP/1.1 response body waits for bytes; off (0) by default. The server below sends a
    /// response head and part of the body, then holds the connection open without closing it, so only
    /// the idle timer or the caller's token can end the next read.
    /// </summary>
    [TestFixture]
    public class StreamingIdleTimeoutTests
    {
        private const string Head = "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n";
        private const string FirstBytes = "hello";

        [Test]
        public void Option_DefaultsToOff_AndIsValidated()
        {
            var options = new StreamingOptions();
            Assert.AreEqual(0, options.StreamingResponseIdleTimeoutMs);
            Assert.IsTrue(options.IsDefault());

            options.StreamingResponseIdleTimeoutMs = 250;
            Assert.IsFalse(options.IsDefault(), "a set idle timeout is not the default");
            var clone = options.Clone();
            Assert.AreEqual(250, clone.StreamingResponseIdleTimeoutMs);
            clone.StreamingResponseIdleTimeoutMs = 0;
            Assert.AreEqual(250, options.StreamingResponseIdleTimeoutMs, "the clone is independent");

            Assert.Throws<ArgumentOutOfRangeException>(() => options.StreamingResponseIdleTimeoutMs = -1);
            Assert.AreEqual(250, options.StreamingResponseIdleTimeoutMs);
        }

        [Test]
        public void StalledStreamingBodyRead_WithIdleTimeout_FailsWithTimeout()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new StallingServer();
                using var client = CreateClient(idleTimeoutMs: 200);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

                using var response = await client.SendStreamingAsync(
                    new UHttpRequest(HttpMethod.GET, new Uri($"http://127.0.0.1:{server.Port}/stall")), cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                var buffer = new byte[64];
                Assert.AreEqual(FirstBytes, await ReadExactlyAsync(response, FirstBytes.Length, cts.Token));

                // The server sends nothing more and keeps the connection open.
                var error = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token));
                Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
                StringAssert.Contains("StreamingResponseIdleTimeoutMs", error.Message);
                StringAssert.Contains("200 ms", error.Message);
                Assert.IsFalse(cts.IsCancellationRequested, "the idle timer, not the caller's token, ended the read");
            });
        }

        [Test]
        public void StalledStreamingBodyRead_DefaultOff_WaitsForTheCallersToken()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new StallingServer();
                using var client = CreateClient(idleTimeoutMs: 0);
                using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));

                using var response = await client.SendStreamingAsync(
                    new UHttpRequest(HttpMethod.GET, new Uri($"http://127.0.0.1:{server.Port}/stall")), guard.Token);
                Assert.AreEqual(FirstBytes, await ReadExactlyAsync(response, FirstBytes.Length, guard.Token));

                // Today's behavior: no transport timer ends a stalled streamed read; only the caller does.
                using var readCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                var buffer = new byte[64];
                try
                {
                    await response.Body.ReadAsync(buffer, 0, buffer.Length, readCts.Token);
                    Assert.Fail("the stalled read must not complete");
                }
                catch (OperationCanceledException)
                {
                    Assert.IsTrue(readCts.IsCancellationRequested);
                }
                catch (UHttpException ex)
                {
                    Assert.Fail($"no idle timeout is set, but the read failed with {ex.HttpError.Type}: {ex.Message}");
                }
            });
        }

        [Test]
        public void StreamingBodyRead_WithIdleTimeout_DataKeepsArriving_Completes()
        {
            AssertAsync.Run(async () =>
            {
                // A body that arrives in full reads normally: the timer is disarmed after each read.
                using var server = new StallingServer(completeBody: true);
                using var client = CreateClient(idleTimeoutMs: 5000);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

                using var response = await client.SendStreamingAsync(
                    new UHttpRequest(HttpMethod.GET, new Uri($"http://127.0.0.1:{server.Port}/full")), cts.Token);
                var text = await ReadExactlyAsync(response, 100, cts.Token);
                Assert.AreEqual(FirstBytes + new string('x', 95), text);
                Assert.AreEqual(0, await response.Body.ReadAsync(new byte[8], 0, 8, cts.Token));
            });
        }

        private static UHttpClient CreateClient(int idleTimeoutMs)
        {
            var streaming = new StreamingOptions { StreamingResponseIdleTimeoutMs = idleTimeoutMs };
            return new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = new RawSocketTransport(
                    new TcpConnectionPool(maxConnectionsPerHost: 2),
                    TlsBackend.Auto,
                    new Http2Options(),
                    streaming),
                DisposeTransport = true
            });
        }

        private static async Task<string> ReadExactlyAsync(UHttpStreamingResponse response, int count, CancellationToken ct)
        {
            var buffer = new byte[count];
            int total = 0;
            while (total < count)
            {
                int read = await response.Body.ReadAsync(buffer, total, count - total, ct);
                if (read == 0)
                    break;
                total += read;
            }

            return Encoding.ASCII.GetString(buffer, 0, total);
        }

        /// <summary>
        /// Answers every connection with <see cref="Head"/> and <see cref="FirstBytes"/>, then holds it open
        /// (or, with <c>completeBody</c>, sends the remaining 95 bytes too). Connections close on Dispose.
        /// </summary>
        private sealed class StallingServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly bool _completeBody;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly object _lock = new object();

            public StallingServer(bool completeBody = false)
            {
                _completeBody = completeBody;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = Task.Run(AcceptLoopAsync);
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            private async Task AcceptLoopAsync()
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The listener stopped (Dispose).
                        return;
                    }
                    catch (SocketException)
                    {
                        // The listener stopped (Dispose).
                        return;
                    }
                    catch (InvalidOperationException)
                    {
                        // The listener stopped (Dispose).
                        return;
                    }

                    lock (_lock)
                        _clients.Add(client);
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

                    var reply = Head + FirstBytes + (_completeBody ? new string('x', 95) : string.Empty);
                    var bytes = Encoding.ASCII.GetBytes(reply);
                    await stream.WriteAsync(bytes, 0, bytes.Length, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
                catch (Exception ex) when (ex is System.IO.IOException ||
                                           ex is ObjectDisposedException ||
                                           ex is OperationCanceledException ||
                                           ex is SocketException)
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
