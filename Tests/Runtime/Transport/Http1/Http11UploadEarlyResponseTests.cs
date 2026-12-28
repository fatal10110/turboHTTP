using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Tls;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// The early final response check of the HTTP/1.1 upload (RFC 9112 Section 9.5): the plaintext peek
    /// leaves the status line to the parser (#1511), large buffered bodies and TLS connections stop
    /// too (#1470), and an HTTP/1.0 peer's connection never carries a chunked request (#627).
    /// </summary>
    [TestFixture]
    public class Http11UploadEarlyResponseTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        // Far more than the loopback socket buffers hold: without the early stop, the whole body is sent.
        private const long LargeBodyBytes = 64L * 1024 * 1024;

        private const string EarlyRejection = "HTTP/1.1 413 Content Too Large\r\nContent-Length: 0\r\n\r\n";
        private const string Ok = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";

        // --- #1511: the peek must not consume the status line ---

        [Test]
        public void EarlyResponseProbe_LeavesStatusLineForTheParser()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new UploadServer(async socket =>
                {
                    await SendAsciiAsync(socket, EarlyRejection);
                    await DrainAsync(socket, long.MaxValue);
                });
                using var client = await server.ConnectAsync();
                WaitForReceived(client, EarlyRejection.Length);

                // Twice: a probe that consumed what it looked at would fail the second time (Mono's
                // Receive(Span<byte>, SocketFlags) receives without the Peek flag).
                Assert.IsTrue(Http11RequestSerializer.HasEarlyFinalNonSuccessResponse(client));
                Assert.IsTrue(Http11RequestSerializer.HasEarlyFinalNonSuccessResponse(client));

                var received = new byte[EarlyRejection.Length];
                int total = 0;
                while (total < received.Length)
                {
                    int read = client.Receive(received, total, received.Length - total, SocketFlags.None);
                    Assert.Greater(read, 0, "the response ended early");
                    total += read;
                }

                Assert.AreEqual(EarlyRejection, Encoding.ASCII.GetString(received));
            }, Guard);
        }

        // --- #1470: a large buffered body on cleartext ---

        [Test]
        public void OneShot_EarlyFinalResponse_StopsLargeBufferedBody()
        {
            AssertAsync.Run(async () =>
            {
                const int bodyBytes = 8 * 1024 * 1024;
                var responseSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var server = new UploadServer(async socket =>
                {
                    await ReadHeadAsync(socket);
                    // Rejects once the body started, so the check before the first slice sees nothing.
                    await DrainAsync(socket, 1);
                    await SendAsciiAsync(socket, EarlyRejection);
                    responseSent.TrySetResult(true);
                    await DrainAsync(socket, long.MaxValue);
                });
                using var client = await server.ConnectAsync();

                using var request = new UHttpRequest(HttpMethod.POST, new Uri(server.Url("/upload")))
                    .WithBody(new byte[bodyBytes]);
                var writeState = new Http11RequestWriteState();
                var context = new RequestContext(request);
                // Write 1 is the head, write 2 the first slice; write 3 waits until the response is in the
                // socket, so the check before the slice after it sees the response. A body written in one
                // write never gets there.
                using var stream = new GatedWriteStream(
                    new NetworkStream(client, ownsSocket: false),
                    gatedWrite: 3,
                    gate: () => WaitForResponseAsync(responseSent.Task, client, EarlyRejection.Length));

                using var head = await Http11ExchangeRunner.SendAsync(
                    stream,
                    new BufferedStreamReader(stream),
                    request,
                    new Http11ExchangeOptions(new StreamingOptions(), earlyResponseSocket: client),
                    context,
                    writeState,
                    CancellationToken.None);

                Assert.AreEqual((int)HttpStatusCode.RequestEntityTooLarge, head.StatusCode);
                Assert.IsFalse(head.KeepAlive, "the request on the wire is incomplete: the connection closes");
                Assert.IsTrue(writeState.StoppedForEarlyResponse);
                Assert.IsFalse(writeState.HasWrittenCompleteMessage);
                Assert.Less(writeState.BodyBytesWritten, bodyBytes, "the body writer stopped before the end of the body");
                Assert.IsTrue(HasEvent(context, "TransportEarlyResponse"));
            }, Guard);
        }

        // --- #1470: TLS ---

        [Test]
        public void OneShotOverTls_EarlyFinalResponse_StopsBodyAndReturnsHeadWithoutKeepAlive()
        {
            using var certificate = LocalTlsTestServer.TryCreateLocalhostCertificate();
            if (certificate == null)
            {
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
                return;
            }

            AssertAsync.Run(async () =>
            {
                var responseSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var server = new TlsUploadServer(certificate, async tls =>
                {
                    await ReadHeadAsync(tls);
                    await tls.WriteAsync(Encoding.ASCII.GetBytes(EarlyRejection), 0, EarlyRejection.Length);
                    await tls.FlushAsync();
                    responseSent.TrySetResult(true);
                    await DrainAsync(tls);
                });
                using var client = await server.ConnectAsync();

                var body = new GatedZeroStream(LargeBodyBytes, responseSent.Task);
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://localhost:" + server.Port + "/upload"))
                    .WithBodyFactory(_ => new ValueTask<Stream>(body), LargeBodyBytes);
                var writeState = new Http11RequestWriteState();
                var context = new RequestContext(request);

                using var head = await Http11ExchangeRunner.SendAsync(
                    client.Tls,
                    new BufferedStreamReader(client.Tls),
                    request,
                    new Http11ExchangeOptions(
                        new StreamingOptions(), earlyResponseSocket: client.Socket, earlyResponseOverTls: true),
                    context,
                    writeState,
                    CancellationToken.None);

                Assert.AreEqual((int)HttpStatusCode.RequestEntityTooLarge, head.StatusCode);
                Assert.IsFalse(head.KeepAlive, "the request on the wire is incomplete: the connection closes");
                Assert.IsTrue(writeState.StoppedForEarlyResponse);
                Assert.IsFalse(writeState.HasWrittenCompleteMessage);
                Assert.Less(body.Produced, LargeBodyBytes, "the body writer stopped before the end of the body");
                Assert.IsTrue(HasEvent(context, "TransportEarlyResponse"));
            }, Guard);
        }

        [Test]
        public void OneShotOverTls_RecordsWithoutPlaintext_UploadFullBody()
        {
            AssertAsync.Run(async () =>
            {
                const long bodyBytes = 1024 * 1024;
                const int ticketBytes = 16;
                var ticketSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var server = new UploadServer(async socket =>
                {
                    await ReadHeadAsync(socket);
                    // Stands in for a TLS 1.3 session ticket: bytes on the socket that the TLS stream
                    // consumes without producing plaintext. A byte array, not new string('\0', n): under the
                    // Boehm GC (Unity) that string holds leftover heap text instead of NULs (#1511).
                    await SendBytesAsync(socket, new byte[ticketBytes]);
                    ticketSent.TrySetResult(true);
                    await DrainAsync(socket, bodyBytes);
                    await SendAsciiAsync(socket, Ok);
                    await DrainAsync(socket, long.MaxValue);
                });
                using var client = await server.ConnectAsync();

                using var stream = new TicketSwallowingStream(new NetworkStream(client, ownsSocket: false));
                var body = new GatedZeroStream(bodyBytes, WaitForTicketAsync(ticketSent.Task, client, stream));
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://localhost/upload"))
                    .WithBodyFactory(_ => new ValueTask<Stream>(body), bodyBytes);
                stream.Body = body;
                var writeState = new Http11RequestWriteState();

                using var head = await Http11ExchangeRunner.SendAsync(
                    stream,
                    new BufferedStreamReader(stream),
                    request,
                    new Http11ExchangeOptions(new StreamingOptions(), earlyResponseSocket: client, earlyResponseOverTls: true),
                    new RequestContext(request),
                    writeState,
                    CancellationToken.None);

                Assert.AreEqual((int)HttpStatusCode.OK, head.StatusCode);
                Assert.IsTrue(head.KeepAlive);
                Assert.IsFalse(writeState.StoppedForEarlyResponse);
                Assert.IsTrue(writeState.HasWrittenCompleteMessage);
                Assert.AreEqual(bodyBytes, body.Produced, "a record without plaintext does not stop the upload");
                Assert.AreEqual(ticketBytes, stream.Swallowed);
                Assert.Less(stream.ProducedAtFirstRead, bodyBytes, "received bytes started the response read during the upload");
            }, Guard);
        }

        [Test]
        public void OneShotOverTls_InterimResponseDuringUpload_SatisfiesFirstByteWatchdog()
        {
            AssertAsync.Run(async () =>
            {
                const long bodyBytes = 1024 * 1024;
                var firstByteTimeout = TimeSpan.FromMilliseconds(100);
                var interimSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var watchdogAborted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var server = new UploadServer(async socket =>
                {
                    await ReadHeadAsync(socket);
                    // RFC 9110 Section 15.2: a client accepts an interim response at any time.
                    await SendAsciiAsync(socket, "HTTP/1.1 103 Early Hints\r\nLink: </a.css>; rel=preload\r\n\r\n");
                    interimSent.TrySetResult(true);
                    await DrainAsync(socket, bodyBytes);
                    // The final head follows the watchdog's abort, so a watchdog that waits for the final
                    // head fails the exchange; without an abort it follows a bound far past the expiry.
                    await Task.WhenAny(watchdogAborted.Task, Task.Delay(TimeSpan.FromTicks(firstByteTimeout.Ticks * 20)));
                    await SendAsciiAsync(socket, Ok);
                    await DrainAsync(socket, long.MaxValue);
                });
                using var client = await server.ConnectAsync();

                using var stream = new TicketSwallowingStream(new NetworkStream(client, ownsSocket: false));
                var body = new GatedZeroStream(bodyBytes, WaitForResponseBytesAsync(interimSent.Task, client, stream));
                using var request = new UHttpRequest(HttpMethod.PUT, new Uri("https://localhost/upload"))
                    .WithBodyFactory(_ => new ValueTask<Stream>(body), bodyBytes);
                stream.Body = body;
                var writeState = new Http11RequestWriteState();

                using var deadline = new RequestDeadline(
                    Timeout.InfiniteTimeSpan, CancellationToken.None, CancellationToken.None);

                // A reused connection: the first-byte watchdog is armed; its abort only records the call.
                using var head = await Http11ExchangeRunner.SendAsync(
                    stream,
                    new BufferedStreamReader(stream),
                    request,
                    new Http11ExchangeOptions(
                        new StreamingOptions(),
                        firstByteTimeout,
                        _ => watchdogAborted.TrySetResult(true),
                        connectionState: null,
                        earlyResponseSocket: client,
                        earlyResponseOverTls: true,
                        deadline: deadline),
                    new RequestContext(request),
                    writeState,
                    deadline.Token);

                Assert.AreEqual((int)HttpStatusCode.OK, head.StatusCode);
                Assert.IsFalse(watchdogAborted.Task.IsCompleted, "the interim response was the reused connection's first byte");
                Assert.IsTrue(writeState.HasWrittenCompleteMessage);
                Assert.Less(stream.ProducedAtFirstRead, bodyBytes, "the interim response started the head read during the upload");
            }, Guard);
        }

        // --- #627: chunked requests and HTTP/1.0 peers ---

        [TestCase("HTTP/1.0", 2)]
        [TestCase("HTTP/1.1", 1)]
        public void Transport_ChunkedRequestAfterResponse_UsesConnectionOnlyForHttp11Peer(string version, int connections)
        {
            AssertAsync.Run(async () =>
            {
                int chunkedOnReusedConnection = 0;
                int chunkedRequests = 0;
                using var server = new UploadServer(async socket =>
                {
                    int served = 0;
                    while (true)
                    {
                        var head = await ReadHeadAsync(socket);
                        if (head == null)
                            return;

                        if (head.StartsWith("POST", StringComparison.Ordinal))
                        {
                            StringAssert.Contains("Transfer-Encoding: chunked\r\n", head);
                            Interlocked.Increment(ref chunkedRequests);
                            if (served > 0)
                                Interlocked.Increment(ref chunkedOnReusedConnection);
                            // "5\r\nhello\r\n0\r\n\r\n": the body ends with the first empty line.
                            await ReadHeadAsync(socket);
                            await SendAsciiAsync(socket, version + " 200 OK\r\nConnection: keep-alive\r\nContent-Length: 0\r\n\r\n");
                        }
                        else
                        {
                            await SendAsciiAsync(socket, version + " 200 OK\r\nConnection: keep-alive\r\nContent-Length: 2\r\n\r\nok");
                        }

                        served++;
                    }
                });
                using var client = CreateClient();

                using (var first = await client.Get(server.Url("/first")).SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);

                using (var upload = await client.Post(server.Url("/upload"))
                           .WithBodyFactory(_ => new ValueTask<Stream>(new MemoryStream(Encoding.ASCII.GetBytes("hello"), writable: false)))
                           .SendBufferedAsync())
                {
                    Assert.AreEqual(HttpStatusCode.OK, upload.StatusCode);
                }

                Assert.AreEqual(1, Volatile.Read(ref chunkedRequests));
                Assert.AreEqual(connections, server.Accepted);
                Assert.AreEqual(connections == 1 ? 1 : 0, Volatile.Read(ref chunkedOnReusedConnection),
                    "a chunked request goes on a reused connection only when its peer answered HTTP/1.1");
            }, Guard);
        }

        // --- helpers ---

        private static UHttpClient CreateClient()
        {
            return new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = new RawSocketTransport(new TcpConnectionPool(maxConnectionsPerHost: 1)),
                DisposeTransport = true
            });
        }

        private static bool HasEvent(RequestContext context, string name) => FindEvent(context, name) != null;

        private static TimelineEvent FindEvent(RequestContext context, string name)
        {
            foreach (var evt in context.Timeline)
            {
                if (evt.Name == name)
                    return evt;
            }

            return null;
        }

        /// <summary>Reads a request or response head byte by byte, so no body byte is consumed; null at EOF.</summary>
        private static async Task<string> ReadHeadAsync(Socket socket)
        {
            var builder = new StringBuilder();
            var one = new byte[1];
            while (true)
            {
                int read;
                try
                {
                    read = await socket.ReceiveAsync(new ArraySegment<byte>(one), SocketFlags.None);
                }
                catch (SocketException)
                {
                    return null;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }

                if (read == 0)
                    return null;

                builder.Append((char)one[0]);
                if (builder.Length >= 4 && builder[builder.Length - 1] == '\n' && builder[builder.Length - 2] == '\r' &&
                    builder[builder.Length - 3] == '\n' && builder[builder.Length - 4] == '\r')
                {
                    return builder.ToString();
                }
            }
        }

        /// <summary>Reads up to <paramref name="limit"/> bytes or to EOF (or a reset).</summary>
        private static async Task<long> DrainAsync(Socket socket, long limit)
        {
            var buffer = new byte[64 * 1024];
            long total = 0;
            while (total < limit)
            {
                int toRead = (int)Math.Min(buffer.Length, limit - total);
                int read;
                try
                {
                    read = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, 0, toRead), SocketFlags.None);
                }
                catch (SocketException)
                {
                    return total;
                }
                catch (ObjectDisposedException)
                {
                    return total;
                }

                if (read == 0)
                    return total;
                total += read;
            }

            return total;
        }

        private static Task SendAsciiAsync(Socket socket, string text) =>
            SendBytesAsync(socket, Encoding.ASCII.GetBytes(text));

        private static async Task SendBytesAsync(Socket socket, byte[] bytes)
        {
            int sent = 0;
            while (sent < bytes.Length)
                sent += await socket.SendAsync(new ArraySegment<byte>(bytes, sent, bytes.Length - sent), SocketFlags.None);
        }

        /// <summary>
        /// A request body of zeros. The second read waits for <c>gate</c> (the server's early response is
        /// on the wire), so the response arrives while the upload is still in progress.
        /// </summary>
        private sealed class GatedZeroStream : Stream
        {
            private readonly long _length;
            private readonly Task _gate;
            private long _produced;
            private int _reads;

            internal GatedZeroStream(long length, Task gate)
            {
                _length = length;
                _gate = gate;
            }

            internal long Produced => Interlocked.Read(ref _produced);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref _reads) == 2)
                    await _gate.ConfigureAwait(false);

                long left = _length - Interlocked.Read(ref _produced);
                int count = (int)Math.Min(buffer.Length, left);
                if (count <= 0)
                    return 0;

                buffer.Span.Slice(0, count).Clear();
                Interlocked.Add(ref _produced, count);
                return count;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>A loopback server that runs <c>handler</c> for every accepted connection and counts them.</summary>
        private sealed class UploadServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly Func<Socket, Task> _handler;
            private readonly List<Socket> _sockets = new List<Socket>();
            private readonly object _lock = new object();
            private int _accepted;
            private int _disposed;

            internal UploadServer(Func<Socket, Task> handler)
            {
                _handler = handler;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = AcceptLoopAsync();
            }

            internal int Accepted => Volatile.Read(ref _accepted);

            private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            internal string Url(string path) => "http://127.0.0.1:" + Port + path;

            internal async Task<Socket> ConnectAsync()
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, Port);
                return socket;
            }

            private async Task AcceptLoopAsync()
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    Socket socket;
                    try
                    {
                        socket = await _listener.AcceptSocketAsync();
                    }
                    catch (Exception) when (Volatile.Read(ref _disposed) != 0)
                    {
                        return;
                    }
                    catch (SocketException)
                    {
                        continue;
                    }

                    Interlocked.Increment(ref _accepted);
                    lock (_lock)
                        _sockets.Add(socket);
                    _ = Task.Run(() => HandleAsync(socket));
                }
            }

            private async Task HandleAsync(Socket socket)
            {
                try
                {
                    await _handler(socket);
                }
                catch (Exception)
                {
                    // The test asserts on the client side; a server-side failure shows up there.
                }
                finally
                {
                    socket.Dispose();
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                _listener.Stop();
                lock (_lock)
                {
                    foreach (var socket in _sockets)
                        socket.Dispose();
                    _sockets.Clear();
                }
            }
        }

        /// <summary>Waits until <paramref name="socket"/> holds at least <paramref name="bytes"/> received bytes.</summary>
        private static void WaitForReceived(Socket socket, int bytes)
        {
            while (socket.Available < bytes)
                socket.Poll(1000, SelectMode.SelectRead);
        }

        private static async Task WaitForResponseAsync(Task responseSent, Socket socket, int bytes)
        {
            await responseSent.ConfigureAwait(false);
            WaitForReceived(socket, bytes);
        }

        private static async Task WaitForTicketAsync(Task ticketSent, Socket socket, TicketSwallowingStream stream)
        {
            await ticketSent.ConfigureAwait(false);
            // The early-response check may already have started the read that swallows the ticket.
            while (socket.Available == 0 && stream.Swallowed == 0)
                socket.Poll(1000, SelectMode.SelectRead);
        }

        private static async Task WaitForResponseBytesAsync(Task responseSent, Socket socket, TicketSwallowingStream stream)
        {
            await responseSent.ConfigureAwait(false);
            // The early-response check may already have started the read that took the bytes.
            while (socket.Available == 0 && stream.ProducedAtFirstRead < 0)
                socket.Poll(1000, SelectMode.SelectRead);
        }

        private static async Task<string> ReadHeadAsync(Stream stream)
        {
            var builder = new StringBuilder();
            var one = new byte[1];
            while (true)
            {
                int read = await stream.ReadAsync(one, 0, 1);
                if (read == 0)
                    return null;

                builder.Append((char)one[0]);
                if (builder.Length >= 4 && builder.ToString(builder.Length - 4, 4) == "\r\n\r\n")
                    return builder.ToString();
            }
        }

        private static async Task DrainAsync(Stream stream)
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (await stream.ReadAsync(buffer, 0, buffer.Length) > 0)
                {
                }
            }
            catch (IOException)
            {
                // The client closed the connection.
            }
            catch (ObjectDisposedException)
            {
                // The test ended.
            }
        }

        /// <summary>A stream whose <c>gatedWrite</c>-th write first awaits <c>gate</c>.</summary>
        private sealed class GatedWriteStream : Stream
        {
            private readonly Stream _inner;
            private readonly int _gatedWrite;
            private readonly Func<Task> _gate;
            private int _writes;

            internal GatedWriteStream(Stream inner, int gatedWrite, Func<Task> gate)
            {
                _inner = inner;
                _gatedWrite = gatedWrite;
                _gate = gate;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref _writes) == _gatedWrite)
                    await _gate().ConfigureAwait(false);
                await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                _inner.ReadAsync(buffer, cancellationToken);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// Stands in for a TLS stream that receives a record without plaintext: NUL bytes are consumed
        /// and dropped, and a read that got only those keeps reading.
        /// </summary>
        private sealed class TicketSwallowingStream : Stream
        {
            private readonly Stream _inner;
            private long _swallowed;
            private long _producedAtFirstRead = -1;

            internal TicketSwallowingStream(Stream inner)
            {
                _inner = inner;
            }

            internal GatedZeroStream Body { get; set; }
            internal long Swallowed => Interlocked.Read(ref _swallowed);
            internal long ProducedAtFirstRead => Interlocked.Read(ref _producedAtFirstRead);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Interlocked.CompareExchange(ref _producedAtFirstRead, Body?.Produced ?? 0, -1);
                while (true)
                {
                    int read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        return 0;

                    int kept = RemoveNuls(buffer.Span, read);
                    Interlocked.Add(ref _swallowed, read - kept);
                    if (kept > 0)
                        return kept;
                }
            }

            private static int RemoveNuls(Span<byte> span, int count)
            {
                int kept = 0;
                for (int i = 0; i < count; i++)
                {
                    if (span[i] != 0)
                        span[kept++] = span[i];
                }

                return kept;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                _inner.WriteAsync(buffer, cancellationToken);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.WriteAsync(buffer, offset, count, cancellationToken);

            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>A loopback TLS server (TLS 1.2) for one connection; the client pins its certificate.</summary>
        private sealed class TlsUploadServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly X509Certificate2 _certificate;
            private readonly Task _serve;
            private SslStream _serverTls;

            internal TlsUploadServer(X509Certificate2 certificate, Func<SslStream, Task> handler)
            {
                _certificate = certificate;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _serve = ServeAsync(handler);
            }

            internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            internal async Task<TlsClient> ConnectAsync()
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, Port);
                string pinned = _certificate.GetCertHashString();
                var tls = new SslStream(
                    new NetworkStream(socket, ownsSocket: false),
                    leaveInnerStreamOpen: false,
                    (sender, certificate, chain, errors) =>
                        certificate != null && certificate.GetCertHashString() == pinned);
                await tls.AuthenticateAsClientAsync("localhost", null, SslProtocols.Tls12, checkCertificateRevocation: false);
                return new TlsClient(socket, tls);
            }

            private async Task ServeAsync(Func<SslStream, Task> handler)
            {
                try
                {
                    var socket = await _listener.AcceptSocketAsync().ConfigureAwait(false);
                    var tls = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
                    Volatile.Write(ref _serverTls, tls);
                    await tls.AuthenticateAsServerAsync(
                        _certificate,
                        clientCertificateRequired: false,
                        enabledSslProtocols: SslProtocols.Tls12,
                        checkCertificateRevocation: false).ConfigureAwait(false);
                    await handler(tls).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The test asserts on the client side; a server-side failure shows up there.
                }
            }

            public void Dispose()
            {
                _listener.Stop();
                Volatile.Read(ref _serverTls)?.Dispose();
                _ = _serve.Exception;
            }
        }

        private sealed class TlsClient : IDisposable
        {
            internal TlsClient(Socket socket, SslStream tls)
            {
                Socket = socket;
                Tls = tls;
            }

            internal Socket Socket { get; }
            internal SslStream Tls { get; }

            public void Dispose()
            {
                Tls.Dispose();
                Socket.Dispose();
            }
        }
    }
}
