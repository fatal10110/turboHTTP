using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Transport;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #584: sync <see cref="UHttpStreamingResponse.Dispose"/> of a body that was not read to the end
    /// hands it to the source's dispose, as <see cref="UHttpStreamingResponse.DisposeAsync"/> does,
    /// instead of aborting it: an HTTP/1.1 body with a small remainder is drained and its keep-alive
    /// connection goes back to the pool (RFC 9112 Section 9.3: reusable once the message is complete).
    /// </summary>
    [TestFixture]
    public class UHttpStreamingResponseUnreadSyncDisposeTests
    {
        [Test]
        public void Dispose_OfAnUnreadBody_DisposesTheSource_InsteadOfAbortingIt()
        {
            var source = new MockResponseBodySource(Encoding.UTF8.GetBytes("payload"), length: 7);
            var response = new UHttpStreamingResponse(HttpStatusCode.NotFound, new HttpHeaders(), source);
            int releaseCount = 0;
            response.AttachRequestRelease(() => Interlocked.Increment(ref releaseCount));

            response.Dispose();

            Assert.AreEqual(1, source.DisposeAsyncCount, "sync Dispose did not hand the unread body to the source's dispose");
            Assert.AreEqual(0, source.AbortCount, "sync Dispose aborted an unread body");
            Assert.AreEqual(1, Volatile.Read(ref releaseCount));
        }

        [Test]
        public void SyncDispose_OfAnUnreadSmallBody_KeepsTheConnection_ForTheNextRequest()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new KeepAliveServer(new string('x', 300));
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    AllowCleartext = true,
                    Transport = new RawSocketTransport(),
                    DisposeTransport = true
                });

                var first = await client.Get($"http://127.0.0.1:{server.Port}/first").SendStreamingAsync();
                Assert.AreEqual(HttpStatusCode.NotFound, first.StatusCode);

                // Released only after the body dispose settled the connection (returned or closed).
                var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                first.AttachRequestRelease(() => released.TrySetResult(true));

                first.Dispose(); // nothing of the 300-byte body was read
                await released.Task.ConfigureAwait(false);

                using var second = await client.Get($"http://127.0.0.1:{server.Port}/second").SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.NotFound, second.StatusCode);
                Assert.AreEqual(2, server.RequestCount);
                Assert.AreEqual(1, server.AcceptCount, "the second request opened a new connection: sync Dispose closed the first one");
            });
        }

        /// <summary>Answers every request on every connection with a 404 and a fixed keep-alive body.</summary>
        private sealed class KeepAliveServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly byte[] _response;
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly object _lock = new object();
            private int _acceptCount;
            private int _requestCount;

            internal KeepAliveServer(string body)
            {
                _response = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 404 Not Found\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n{body}");
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = Task.Run(AcceptLoopAsync);
            }

            internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
            internal int AcceptCount => Volatile.Read(ref _acceptCount);
            internal int RequestCount => Volatile.Read(ref _requestCount);

            public void Dispose()
            {
                _listener.Stop();
                lock (_lock)
                {
                    foreach (var client in _clients)
                        client.Dispose();
                    _clients.Clear();
                }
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
                    catch (Exception ex) when (ex is ObjectDisposedException || ex is SocketException || ex is InvalidOperationException)
                    {
                        return;
                    }

                    Interlocked.Increment(ref _acceptCount);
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
                    var buffer = new byte[4096];
                    int matched = 0; // bytes of "\r\n\r\n" seen in a row
                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                        if (read == 0)
                            return;

                        for (int i = 0; i < read; i++)
                        {
                            byte expected = (matched % 2 == 0) ? (byte)'\r' : (byte)'\n';
                            matched = buffer[i] == expected ? matched + 1 : (buffer[i] == (byte)'\r' ? 1 : 0);
                            if (matched == 4)
                            {
                                matched = 0;
                                Interlocked.Increment(ref _requestCount);
                                await stream.WriteAsync(_response, 0, _response.Length).ConfigureAwait(false);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is ObjectDisposedException || ex is SocketException || ex is System.IO.IOException)
                {
                }
            }
        }
    }
}
