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
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #669, #666: HTTP/1.1 failures carry their own types. A response fault has a kind
    /// (ClosedBeforeStatusLine, MalformedResponse, UnsupportedFraming) and a request fault (the caller's
    /// body source or request shape) has its own type; one mapping, <see cref="Http11Failure.TryMap"/>,
    /// serves the dispatch path, the response body source and the CONNECT reply reader. Request faults
    /// are a non-retryable InvalidRequest and never a stale reused connection.
    /// </summary>
    [TestFixture]
    public class Http11FailureMappingTests
    {
        private static readonly UHttpRequest Get = new UHttpRequest(HttpMethod.GET, new Uri("http://example.test/"));

        // --- The shared mapping ---

        [TestCase((int)Http11FailureKind.ClosedBeforeStatusLine, "Empty HTTP status line")]
        [TestCase((int)Http11FailureKind.MalformedResponse, "Malformed HTTP response: x")]
        [TestCase((int)Http11FailureKind.UnsupportedFraming, "Unsupported HTTP response: x")]
        public void SharedMapping_ResponseKind_IsNetworkErrorCarryingTheKind(int kindValue, string expectedMessage)
        {
            var kind = (Http11FailureKind)kindValue;
            var failure = new Http11ResponseException(kind, kind == Http11FailureKind.ClosedBeforeStatusLine ? "Empty HTTP status line" : "x");

            var mapped = Http11Failure.TryMap(failure);

            AssertResponseFailure(mapped, kind);
            Assert.AreEqual(expectedMessage, mapped.HttpError.Message);
        }

        [Test]
        public void SharedMapping_RequestFault_IsNonRetryableInvalidRequest()
        {
            var mapped = Http11Failure.TryMap(new Http11RequestException("bad request shape"));

            Assert.IsNotNull(mapped);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, mapped.HttpError.Type);
            Assert.IsFalse(mapped.HttpError.IsRetryable());
            Assert.IsInstanceOf<Http11RequestException>(mapped.HttpError.InnerException);
        }

        [Test]
        public void StaleConnectionDecision_UsesKindAndType_NotMessage()
        {
            Assert.IsTrue(Http11Failure.IsConnectionFailure(new IOException("reset")));
            Assert.IsTrue(Http11Failure.IsConnectionFailure(new SocketException((int)SocketError.ConnectionReset)));
            Assert.IsTrue(Http11Failure.IsConnectionFailure(
                new Http11ResponseException(Http11FailureKind.ClosedBeforeStatusLine, "any text")));
            Assert.IsFalse(Http11Failure.IsConnectionFailure(Http11ResponseException.Malformed("Empty HTTP status line")));
            Assert.IsFalse(Http11Failure.IsConnectionFailure(Http11ResponseException.UnsupportedFraming("x")));
            Assert.IsFalse(Http11Failure.IsConnectionFailure(
                new Http11RequestException("Request body ended early.", new IOException("short"))));
        }

        [Test]
        public void BodySourceWrap_KeepsCancellation_WrapsEverythingElse()
        {
            var canceled = new OperationCanceledException();
            Assert.AreSame(canceled, Http11RequestException.FromBodySource(canceled));

            var io = new IOException("disk read failed");
            var wrapped = Http11RequestException.FromBodySource(io);
            Assert.IsInstanceOf<Http11RequestException>(wrapped);
            Assert.AreSame(io, wrapped.InnerException);
            Assert.AreSame(wrapped, Http11RequestException.FromBodySource(wrapped));
        }

        // --- Dispatch path ---

        [TestCase((int)Http11FailureKind.ClosedBeforeStatusLine)]
        [TestCase((int)Http11FailureKind.MalformedResponse)]
        [TestCase((int)Http11FailureKind.UnsupportedFraming)]
        public void DispatchPath_ResponseKind_MapsThroughSharedMapping(int kindValue)
        {
            var kind = (Http11FailureKind)kindValue;
            var failure = new Http11ResponseException(kind, "x");

            var mapped = MapDispatch(failure);

            Assert.IsInstanceOf<UHttpException>(mapped);
            AssertResponseFailure((UHttpException)mapped, kind);
            Assert.AreEqual(Http11Failure.TryMap(failure).HttpError.Message, ((UHttpException)mapped).HttpError.Message);
        }

        [Test]
        public void DispatchPath_RequestFault_IsInvalidRequest()
        {
            var mapped = MapDispatch(new Http11RequestException("x", new FormatException("caller stream")));

            Assert.IsInstanceOf<UHttpException>(mapped);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, ((UHttpException)mapped).HttpError.Type);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DispatchPath_BodySourceIOFault_UnderCallerCancel_IsOperationCanceled(bool socketFault)
        {
            Exception io = socketFault ? new SocketException((int)SocketError.OperationAborted) : new IOException("read aborted");
            using var caller = new CancellationTokenSource();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            caller.Cancel();

            var mapped = RawSocketTransport.MapDispatchAttemptFailure(
                Http11RequestException.FromBodySource(io), Get, new RequestContext(Get), timeout, caller.Token);

            Assert.IsInstanceOf<OperationCanceledException>(mapped, "The caller's cancellation is not a caller fault.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DispatchPath_BodySourceIOFault_AfterDeadline_IsTimeout(bool socketFault)
        {
            Exception io = socketFault ? new SocketException((int)SocketError.OperationAborted) : new IOException("read aborted");
            using var caller = new CancellationTokenSource();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            timeout.Cancel();

            var mapped = RawSocketTransport.MapDispatchAttemptFailure(
                Http11RequestException.FromBodySource(io), Get, new RequestContext(Get), timeout, caller.Token);

            Assert.IsInstanceOf<UHttpException>(mapped);
            Assert.AreEqual(UHttpErrorType.Timeout, ((UHttpException)mapped).HttpError.Type);
        }

        [Test]
        public void DispatchPath_BodySourceNonIOFault_UnderCallerCancel_StaysInvalidRequest()
        {
            using var caller = new CancellationTokenSource();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            caller.Cancel();

            var mapped = RawSocketTransport.MapDispatchAttemptFailure(
                new Http11RequestException("short body"), Get, new RequestContext(Get), timeout, caller.Token);

            Assert.IsInstanceOf<UHttpException>(mapped);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, ((UHttpException)mapped).HttpError.Type);
        }

        [Test]
        public void TrailersOnKnownLengthBody_IsInvalidRequest_NotUnknown()
        {
            using var server = new KeepAliveServer();
            using var client = CreateClient();

            var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
            {
                using var response = await client.Post(server.Url("/upload"))
                    .WithBody("hello")
                    .WithRequestTrailers(new[] { "Digest" }, () => new HttpHeaders())
                    .SendBufferedAsync();
            });

            Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
            Assert.IsInstanceOf<Http11RequestException>(ex.HttpError.InnerException);
        }

        [Test]
        public void ShortBodyOnReusedConnection_IsInvalidRequest_AndNotRetriedAsStale()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new KeepAliveServer();
                using var client = CreateClient();
                await WarmUpAsync(client, server);

                int opens = 0;
                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                {
                    using var response = await client.Put(server.Url("/upload"))
                        .WithBodyFactory(
                            _ =>
                            {
                                Interlocked.Increment(ref opens);
                                return new ValueTask<Stream>(new MemoryStream(new byte[50], writable: false));
                            },
                            contentLength: 100)
                        .SendBufferedAsync();
                });

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                Assert.IsFalse(ex.HttpError.IsRetryable());
                StringAssert.Contains("declared Content-Length", ex.HttpError.Message);
                Assert.AreEqual(1, Volatile.Read(ref opens), "A short body is a caller fault, never a stale-connection retry.");
            });
        }

        [Test]
        public void BodySourceIOExceptionOnReusedConnection_IsInvalidRequest_AndNotRetriedAsStale()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new KeepAliveServer();
                using var client = CreateClient();
                await WarmUpAsync(client, server);

                int opens = 0;
                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                {
                    using var response = await client.Put(server.Url("/upload"))
                        .WithBodyFactory(
                            _ =>
                            {
                                Interlocked.Increment(ref opens);
                                return new ValueTask<Stream>(new ThrowingReadStream(() => new IOException("disk read failed")));
                            },
                            contentLength: 100)
                        .SendBufferedAsync();
                });

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                Assert.IsInstanceOf<Http11RequestException>(ex.HttpError.InnerException);
                Assert.IsInstanceOf<IOException>(ex.HttpError.InnerException.InnerException);
                Assert.AreEqual(1, Volatile.Read(ref opens), "The body source must not be read a second time.");
            });
        }

        [Test]
        public void BodyFactoryFailureOnReusedConnection_IsInvalidRequest_AndNotRetriedAsStale()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new KeepAliveServer();
                using var client = CreateClient();
                await WarmUpAsync(client, server);

                int opens = 0;
                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                {
                    using var response = await client.Put(server.Url("/upload"))
                        .WithBodyFactory(
                            _ =>
                            {
                                Interlocked.Increment(ref opens);
                                throw new FileNotFoundException("missing upload file");
                            },
                            contentLength: 100)
                        .SendBufferedAsync();
                });

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                Assert.AreEqual(1, Volatile.Read(ref opens));
            });
        }

        [Test]
        public void ExpectContinueBodyFactoryFailureOnReusedConnection_IsInvalidRequest_AndNotRetriedAsStale()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new KeepAliveServer();
                using var client = CreateClient();
                await WarmUpAsync(client, server);

                int opens = 0;
                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                {
                    using var response = await client.Put(server.Url("/upload"))
                        .WithBodyFactory(
                            _ =>
                            {
                                Interlocked.Increment(ref opens);
                                throw new FileNotFoundException("missing upload file");
                            },
                            contentLength: 100)
                        .WithExpectContinue()
                        .SendBufferedAsync();
                });

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                Assert.IsInstanceOf<Http11RequestException>(ex.HttpError.InnerException);
                Assert.IsInstanceOf<FileNotFoundException>(ex.HttpError.InnerException.InnerException);
                Assert.AreEqual(1, Volatile.Read(ref opens), "The expect-continue body open must not be replayed as stale.");
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BodySourceFormatOrNotSupported_IsInvalidRequest_NotMalformedResponse(bool notSupported)
        {
            using var server = new KeepAliveServer();
            using var client = CreateClient();

            var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
            {
                using var response = await client.Post(server.Url("/upload"))
                    .WithBodyFactory(
                        _ => new ValueTask<Stream>(new ThrowingReadStream(() => notSupported
                            ? new NotSupportedException("caller stream fault")
                            : (Exception)new FormatException("caller stream fault"))))
                    .SendBufferedAsync();
            });

            Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
            StringAssert.DoesNotContain("HTTP response", ex.HttpError.Message);
            Assert.IsInstanceOf(
                notSupported ? typeof(NotSupportedException) : typeof(FormatException),
                ex.HttpError.InnerException.InnerException);
        }

        // --- Response body source ---

        [Test]
        public void BodySourcePath_MalformedChunk_IsMalformedResponse()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new MemoryStream(Encoding.ASCII.GetBytes("zz\r\nA\r\n0\r\n\r\n"), writable: false);
                await using var source = CreateBodySource(stream, Http11ResponseBodyKind.Chunked);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await source.ReadAsync(new byte[16], CancellationToken.None));

                AssertResponseFailure(ex, Http11FailureKind.MalformedResponse);
            });
        }

        [TestCase((int)Http11FailureKind.ClosedBeforeStatusLine)]
        [TestCase((int)Http11FailureKind.MalformedResponse)]
        [TestCase((int)Http11FailureKind.UnsupportedFraming)]
        public void BodySourcePath_ResponseKind_MapsLikeDispatch(int kindValue)
        {
            var kind = (Http11FailureKind)kindValue;
            AssertAsync.Run(async () =>
            {
                var stream = new ThrowingReadStream(() => new Http11ResponseException(kind, "x"));
                await using var source = CreateBodySource(stream, Http11ResponseBodyKind.ContentLength, 10);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await source.ReadAsync(new byte[16], CancellationToken.None));

                AssertResponseFailure(ex, kind);
                var dispatch = (UHttpException)MapDispatch(new Http11ResponseException(kind, "x"));
                Assert.AreEqual(dispatch.HttpError.Type, ex.HttpError.Type);
                Assert.AreEqual(dispatch.HttpError.Message, ex.HttpError.Message);
            });
        }

        // --- CONNECT reply reader ---

        [Test]
        public void ConnectPath_EofBeforeReply_IsClosedBeforeStatusLine()
        {
            var ex = AssertAsync.ThrowsAsync<UHttpException>(
                async () => await ConnectReplyReader.ReadAsync(new MemoryStream(Array.Empty<byte>()), CancellationToken.None));

            AssertResponseFailure(ex, Http11FailureKind.ClosedBeforeStatusLine);
        }

        [Test]
        public void ConnectPath_InvalidStatusLine_IsMalformedResponse()
        {
            var bytes = Encoding.ASCII.GetBytes("garbage\r\n\r\n");

            var ex = AssertAsync.ThrowsAsync<UHttpException>(
                async () => await ConnectReplyReader.ReadAsync(new MemoryStream(bytes), CancellationToken.None));

            AssertResponseFailure(ex, Http11FailureKind.MalformedResponse);
        }

        [Test]
        public void ConnectPath_UnsupportedTransferEncoding_IsUnsupportedFraming()
        {
            var headers = new HttpHeaders();
            headers.Set("Transfer-Encoding", "gzip");
            var reply = new ConnectReply(407, headers);

            var ex = AssertAsync.ThrowsAsync<UHttpException>(
                async () => await ConnectReplyReader.DrainBodyAsync(new MemoryStream(Array.Empty<byte>()), reply, CancellationToken.None));

            AssertResponseFailure(ex, Http11FailureKind.UnsupportedFraming);
        }

        [Test]
        public void ConnectPath_InvalidChunkSize_IsMalformedResponseWithParserCause()
        {
            var headers = new HttpHeaders();
            headers.Set("Transfer-Encoding", "chunked");
            var reply = new ConnectReply(407, headers);
            var body = new MemoryStream(Encoding.ASCII.GetBytes("zz\r\n"));

            var ex = AssertAsync.ThrowsAsync<UHttpException>(
                async () => await ConnectReplyReader.DrainBodyAsync(body, reply, CancellationToken.None));

            AssertResponseFailure(ex, Http11FailureKind.MalformedResponse);
            Assert.IsInstanceOf<Http11ResponseException>(ex.HttpError.InnerException.InnerException);
        }

        // --- Helpers ---

        private static void AssertResponseFailure(UHttpException ex, Http11FailureKind kind)
        {
            Assert.IsNotNull(ex);
            Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
            var inner = ex.HttpError.InnerException as Http11ResponseException;
            Assert.IsNotNull(inner, "The mapped error must carry the typed HTTP/1.1 failure.");
            Assert.AreEqual(kind, inner.Kind);
        }

        private static Exception MapDispatch(Exception ex)
        {
            using var caller = new CancellationTokenSource();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            return RawSocketTransport.MapDispatchAttemptFailure(ex, Get, new RequestContext(Get), timeout, caller.Token);
        }

        private static Http11ResponseBodySource CreateBodySource(
            Stream stream,
            Http11ResponseBodyKind bodyKind,
            long? contentLength = null)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var reader = new BufferedStreamReader(stream);
            reader.BeginBody();
            var head = new ParsedResponseHead(reader)
            {
                StatusCode = 200,
                Headers = HttpHeaders.Empty,
                KeepAlive = false,
                BodyKind = bodyKind,
                ContentLength = contentLength
            };
            var lease = new ConnectionLease(
                null,
                new SemaphoreSlim(0, 1),
                new PooledConnection(socket, stream, "example.test", 80, false));
            return new Http11ResponseBodySource(head, lease, CancellationToken.None, TimeSpan.FromSeconds(30));
        }

        private static UHttpClient CreateClient()
        {
            return new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = new RawSocketTransport(new TcpConnectionPool(maxConnectionsPerHost: 1)),
                DisposeTransport = true
            });
        }

        /// <summary>One keep-alive GET so the next request runs on a reused connection.</summary>
        private static async Task WarmUpAsync(UHttpClient client, KeepAliveServer server)
        {
            using var warm = await client.Get(server.Url("/warm")).SendBufferedAsync();
            Assert.AreEqual(HttpStatusCode.OK, warm.StatusCode);
        }

        /// <summary>A body stream whose every read throws the given exception.</summary>
        private sealed class ThrowingReadStream : Stream
        {
            private readonly Func<Exception> _failure;

            public ThrowingReadStream(Func<Exception> failure)
            {
                _failure = failure;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => throw _failure();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                throw _failure();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                throw _failure();

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>
        /// Answers each GET with an empty keep-alive 200 and reads any other request until the client
        /// closes the connection, without answering.
        /// </summary>
        private sealed class KeepAliveServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly object _lock = new object();
            private volatile bool _disposed;

            public KeepAliveServer()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = AcceptLoopAsync();
            }

            public string Url(string path) => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{path}";

            private async Task AcceptLoopAsync()
            {
                while (!_disposed)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch (SocketException)
                    {
                        if (_disposed)
                            return;
                        continue;
                    }

                    lock (_lock)
                        _clients.Add(client);
                    _ = Task.Run(() => HandleAsync(client));
                }
            }

            private static async Task HandleAsync(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    while (true)
                    {
                        var head = await TryReadHeadAsync(stream);
                        if (head == null)
                            return;

                        if (head.IndexOf("Expect: 100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            // Accept the body, then close without a final response.
                            var continueHead = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                            await stream.WriteAsync(continueHead, 0, continueHead.Length);
                            await stream.FlushAsync();
                            return;
                        }

                        if (!head.StartsWith("GET ", StringComparison.Ordinal))
                        {
                            var sink = new byte[4096];
                            while (await stream.ReadAsync(sink, 0, sink.Length) > 0)
                            {
                                // Discard the request body; the server never answers it.
                            }

                            return;
                        }

                        var response = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n");
                        await stream.WriteAsync(response, 0, response.Length);
                        await stream.FlushAsync();
                    }
                }
                catch (IOException)
                {
                    // The client closed or reset the connection.
                }
                catch (ObjectDisposedException)
                {
                    // Server disposed.
                }
                finally
                {
                    client.Close();
                }
            }

            private static async Task<string> TryReadHeadAsync(Stream stream)
            {
                var bytes = new List<byte>(256);
                var one = new byte[1];
                while (true)
                {
                    if (await stream.ReadAsync(one, 0, 1) == 0)
                        return null;

                    bytes.Add(one[0]);
                    int n = bytes.Count;
                    if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                        return Encoding.ASCII.GetString(bytes.ToArray());
                    if (n > 16 * 1024)
                        throw new IOException("Request head too large.");
                }
            }

            public void Dispose()
            {
                _disposed = true;
                _listener.Stop();
                lock (_lock)
                {
                    foreach (var client in _clients)
                        client.Close();
                    _clients.Clear();
                }
            }
        }
    }
}
