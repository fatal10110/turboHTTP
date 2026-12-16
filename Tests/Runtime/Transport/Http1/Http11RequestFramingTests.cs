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

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// HTTP/1.1 request framing: one Host line consistent with the request target (RFC 9112
    /// Section 3.2, #628), no 100-continue expectation without content (RFC 9110 Section 10.1.1,
    /// #629), an empty chunked body sent after Expect counts as a sent message (RFC 9110 Section
    /// 9.2.2, #665), and a failed body send after Expect does not wait for a final response until
    /// the request timeout (#676).
    /// </summary>
    [TestFixture]
    public class Http11RequestFramingTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
        private const string ChunkedTerminator = "0\r\n\r\n";
        private const string Continue = "HTTP/1.1 100 Continue\r\n\r\n";

        // ---- #628: Host ----

        [Test]
        public void Serialize_CallerHost_IsTheOnlyHostLineAndFirst()
        {
            AssertAsync.Run(async () =>
            {
                var headers = new HttpHeaders();
                headers.Set("X-Before", "1");
                headers.Set("Host", "custom.example.com");
                var request = new UHttpRequest(HttpMethod.GET, new Uri("http://example.com/"), headers);

                var lines = await SerializeHeadLinesAsync(request);

                Assert.AreEqual("Host: custom.example.com", lines[1]);
                Assert.AreEqual(1, CountLines(lines, "Host:"));
            });
        }

        [Test]
        public void Serialize_GeneratedHost_IsFirst()
        {
            AssertAsync.Run(async () =>
            {
                var headers = new HttpHeaders();
                headers.Set("X-Before", "1");
                var request = new UHttpRequest(HttpMethod.GET, new Uri("http://example.com:8080/"), headers);

                var lines = await SerializeHeadLinesAsync(request);

                Assert.AreEqual("Host: example.com:8080", lines[1]);
                Assert.AreEqual(1, CountLines(lines, "Host:"));
            });
        }

        [Test]
        public void Serialize_TwoCallerHostValues_FailsAsInvalidRequest()
        {
            var headers = new HttpHeaders();
            headers.Add("Host", "a.example.com");
            headers.Add("Host", "b.example.com");
            var request = new UHttpRequest(HttpMethod.GET, new Uri("http://example.com/"), headers);

            var ex = AssertAsync.ThrowsAsync<Http11RequestException>(async () => await SerializeHeadLinesAsync(request));

            var mapped = Http11Failure.TryMap(ex);
            Assert.IsNotNull(mapped);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, mapped.HttpError.Type);
        }

        [Test]
        public void Serialize_ProxyAbsoluteForm_TwoCallerHostValues_FailsAsInvalidRequest()
        {
            var headers = new HttpHeaders();
            headers.Add("Host", "a.example.com");
            headers.Add("Host", "b.example.com");
            var metadata = new Dictionary<string, object> { [RequestMetadataKeys.ProxyAbsoluteForm] = true };
            var request = new UHttpRequest(
                HttpMethod.GET,
                new Uri("http://example.com/"),
                headers,
                metadata: metadata);

            var ex = AssertAsync.ThrowsAsync<Http11RequestException>(async () => await SerializeHeadLinesAsync(request));

            var mapped = Http11Failure.TryMap(ex);
            Assert.IsNotNull(mapped);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, mapped.HttpError.Type);
        }

        [Test]
        public void Serialize_ProxyAbsoluteForm_HostIsUriAuthority_WhateverTheCallerSet()
        {
            AssertAsync.Run(async () =>
            {
                var headers = new HttpHeaders();
                headers.Set("Host", "other.example.org");
                var metadata = new Dictionary<string, object> { [RequestMetadataKeys.ProxyAbsoluteForm] = true };
                var request = new UHttpRequest(
                    HttpMethod.GET,
                    new Uri("http://example.com:8080/a?b=1"),
                    headers,
                    metadata: metadata);

                var lines = await SerializeHeadLinesAsync(request);

                Assert.AreEqual("GET http://example.com:8080/a?b=1 HTTP/1.1", lines[0]);
                Assert.AreEqual("Host: example.com:8080", lines[1]);
                Assert.AreEqual(1, CountLines(lines, "Host:"));
            });
        }

        // ---- #629: Expect without content ----

        [Test]
        public void Serialize_EmptyBodyWithExpectContinue_SendsNoExpect()
        {
            AssertAsync.Run(async () =>
            {
                var request = new UHttpRequest(HttpMethod.POST, new Uri("http://example.com/upload"))
                    .WithBody(Array.Empty<byte>())
                    .WithExpectContinue();

                var lines = await SerializeHeadLinesAsync(request);

                Assert.AreEqual(0, CountLines(lines, "Expect:"));
                CollectionAssert.Contains(lines, "Content-Length: 0");
            });
        }

        [Test]
        public void Serialize_EmptyBodyWithMixedExpect_KeepsTheOtherExpectation()
        {
            AssertAsync.Run(async () =>
            {
                var headers = new HttpHeaders();
                headers.Add("Expect", "100-continue, x-custom");
                headers.Add("Expect", "100-Continue");
                var request = new UHttpRequest(HttpMethod.POST, new Uri("http://example.com/upload"), headers);

                var lines = await SerializeHeadLinesAsync(request);

                Assert.AreEqual(1, CountLines(lines, "Expect:"));
                CollectionAssert.Contains(lines, "Expect: x-custom");
            });
        }

        [Test]
        public void SerializeHeaders_BodyWithExpectContinue_KeepsExpect()
        {
            AssertAsync.Run(async () =>
            {
                var request = new UHttpRequest(HttpMethod.POST, new Uri("http://example.com/upload"))
                    .WithBody("abc")
                    .WithExpectContinue();

                using var ms = new MemoryStream();
                await Http11RequestSerializer.SerializeHeadersAsync(request, ms, CancellationToken.None);

                var lines = SplitHead(ms.ToArray());
                CollectionAssert.Contains(lines, "Expect: 100-continue");
            });
        }

        [Test]
        public void EmptyBodyWithExpectContinue_StrictServer_AnswersOk()
        {
            AssertAsync.Run(async () =>
            {
                string head = null;
                using var server = new LoopbackServer(async (stream, index) =>
                {
                    head = await ReadHeadAsync(stream);
                    await WriteAsync(stream, head.IndexOf("\r\nExpect:", StringComparison.OrdinalIgnoreCase) >= 0
                        ? "HTTP/1.1 417 Expectation Failed\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                });

                using var client = CreateClient(new StreamingOptions { ExpectContinueTimeoutMs = 30000 });
                using var response = await client.Post(server.Url("/upload"))
                    .WithBody(Array.Empty<byte>())
                    .WithExpectContinue()
                    .SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                StringAssert.DoesNotContain("Expect:", head);
                Assert.AreEqual(1, server.AcceptCount);
            });
        }

        // ---- #665: an empty chunked body after Expect is a sent message ----

        [Test]
        public void ExpectContinue_EmptyChunkedPost_ServerClosesAfterTerminator_IsNotReplayed()
        {
            AssertAsync.Run(async () =>
            {
                var terminators = new List<string>();
                using var server = new LoopbackServer(async (stream, index) =>
                {
                    if (index == 1)
                    {
                        await ReadHeadAsync(stream);
                        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
                    }

                    // The POST on the reused connection (or its replay): take the empty chunked body,
                    // then close (index 1) or answer (a replay).
                    await ReadHeadAsync(stream);
                    await WriteAsync(stream, Continue);
                    var body = Encoding.ASCII.GetString(await ReadUpToAsync(stream, ChunkedTerminator.Length));
                    lock (terminators)
                        terminators.Add(body);
                    if (index != 1)
                        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                });

                using var client = CreateClient(new StreamingOptions { ExpectContinueTimeoutMs = 30000 });
                using (var warmup = await client.Get(server.Url("/warmup")).SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, warmup.StatusCode);

                var failure = await CaptureFailureAsync(() => client.Post(server.Url("/upload"))
                    .WithStreamBody(new MemoryStream(), contentLength: null)
                    .WithExpectContinue()
                    .SendBufferedAsync());

                Assert.IsInstanceOf<UHttpException>(failure, "the POST must surface the failure, not be replayed");
                Assert.AreEqual(1, server.AcceptCount);
                lock (terminators)
                    CollectionAssert.AreEqual(new[] { ChunkedTerminator }, terminators);
            });
        }

        [Test]
        public void ExpectContinue_EmptyChunkedPut_ServerClosesAfterTerminator_IsStillReplayed()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new LoopbackServer(async (stream, index) =>
                {
                    if (index == 1)
                    {
                        await ReadHeadAsync(stream);
                        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
                    }

                    await ReadHeadAsync(stream);
                    await WriteAsync(stream, Continue);
                    await ReadUpToAsync(stream, ChunkedTerminator.Length);
                    if (index != 1)
                        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                });

                using var client = CreateClient(new StreamingOptions { ExpectContinueTimeoutMs = 30000 });
                using (var warmup = await client.Get(server.Url("/warmup")).SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, warmup.StatusCode);

                using var response = await client.Put(server.Url("/upload"))
                    .WithStreamBody(new MemoryStream(), contentLength: null)
                    .WithExpectContinue()
                    .SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, server.AcceptCount);
            });
        }

        [Test]
        public void ExpectContinue_EmptyChunkedPost_417AfterTerminator_IsNotRepeatedWithoutExpect()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new LoopbackServer(async (stream, index) =>
                {
                    var head = await ReadHeadAsync(stream);
                    if (index == 1)
                    {
                        await WriteAsync(stream, Continue);
                        await ReadUpToAsync(stream, ChunkedTerminator.Length);
                        await WriteAsync(stream,
                            "HTTP/1.1 417 Expectation Failed\r\nContent-Length: 4\r\nConnection: keep-alive\r\n\r\nnope");
                        await ReadUpToAsync(stream, 1);
                        return;
                    }

                    await ReadUpToAsync(stream, ChunkedTerminator.Length);
                    await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                });

                using var client = CreateClient(new StreamingOptions { ExpectContinueTimeoutMs = 30000 });
                using var response = await client.Post(server.Url("/upload"))
                    .WithStreamBody(new MemoryStream(), contentLength: null)
                    .WithExpectContinue()
                    .SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.ExpectationFailed, response.StatusCode);
                Assert.AreEqual(1, server.AcceptCount);
            });
        }

        // ---- #676: a failed body send after Expect does not wait for the request timeout ----

        [Test]
        public void ExpectContinue_BodySourceFailsAfter100_SilentServer_FailsWithinGrace()
        {
            AssertBodySendFailureIsBounded(sendContinue: true);
        }

        [Test]
        public void ExpectContinue_BodySourceFailsAfterWaitTimeout_SilentServer_FailsWithinGrace()
        {
            AssertBodySendFailureIsBounded(sendContinue: false);
        }

        private static void AssertBodySendFailureIsBounded(bool sendContinue)
        {
            AssertAsync.Run(async () =>
            {
                var connectionClosed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var server = new LoopbackServer(async (stream, index) =>
                {
                    await ReadHeadAsync(stream);
                    if (sendContinue)
                        await WriteAsync(stream, Continue);

                    // Silent: no final response; wait for the client to close the connection.
                    var rest = await ReadUpToAsync(stream, 64 * 1024);
                    connectionClosed.TrySetResult(rest.Length);
                });

                using var client = CreateClient(new StreamingOptions { ExpectContinueTimeoutMs = 200 });

                // The request timeout is far beyond the guard: only the grace period can end the wait.
                var failure = await WithGuard(CaptureFailureAsync(() => client.Post(server.Url("/upload"))
                    .WithStreamBody(new FailingStream(), 16)
                    .WithExpectContinue()
                    .WithTimeout(TimeSpan.FromMinutes(5))
                    .SendBufferedAsync()));

                Assert.IsInstanceOf<UHttpException>(failure);
                Assert.AreEqual(UHttpErrorType.InvalidRequest, ((UHttpException)failure).HttpError.Type);
                Assert.AreEqual(0, await WithGuard(connectionClosed.Task), "no body byte; the connection is closed");
                Assert.AreEqual(1, server.AcceptCount);
            });
        }

        // ---- helpers ----

        private static async Task<string[]> SerializeHeadLinesAsync(UHttpRequest request)
        {
            using var ms = new MemoryStream();
            await Http11RequestSerializer.SerializeAsync(request, ms, CancellationToken.None);
            return SplitHead(ms.ToArray());
        }

        private static string[] SplitHead(byte[] bytes)
        {
            var text = Encoding.ASCII.GetString(bytes);
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            Assert.GreaterOrEqual(end, 0, "no end of the header block");
            return text.Substring(0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
        }

        private static int CountLines(string[] lines, string prefix)
        {
            int count = 0;
            foreach (var line in lines)
            {
                if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    count++;
            }

            return count;
        }

        private static async Task<Exception> CaptureFailureAsync(Func<ValueTask<UHttpResponse>> send)
        {
            try
            {
                using var response = await send();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static UHttpClient CreateClient(StreamingOptions streamingOptions)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = new RawSocketTransport(
                    pool: null,
                    tlsBackend: TlsBackend.Auto,
                    http2Options: new Http2Options(),
                    streamingOptions: streamingOptions),
                DisposeTransport = true
            });
        }

        private static async Task<T> WithGuard<T>(Task<T> task)
        {
            var winner = await Task.WhenAny(task, Task.Delay(Guard));
            if (winner != task)
                Assert.Fail("Timed out: the observation did not arrive within the guard.");
            return await task;
        }

        /// <summary>Reads one request head byte by byte.</summary>
        private static async Task<string> ReadHeadAsync(Stream stream)
        {
            var bytes = new List<byte>(256);
            var one = new byte[1];
            while (true)
            {
                int read = await stream.ReadAsync(one, 0, 1);
                if (read == 0)
                    throw new IOException("Connection closed before a request head.");

                bytes.Add(one[0]);
                int n = bytes.Count;
                if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                    return Encoding.ASCII.GetString(bytes.ToArray());
                if (n > 16 * 1024)
                    throw new IOException("Request head too large.");
            }
        }

        /// <summary>Reads until <paramref name="count"/> bytes arrived or the peer closed.</summary>
        private static async Task<byte[]> ReadUpToAsync(Stream stream, int count)
        {
            var buffer = new byte[count];
            int total = 0;
            while (total < count)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, total, count - total);
                }
                catch (IOException)
                {
                    break;
                }

                if (read == 0)
                    break;
                total += read;
            }

            Array.Resize(ref buffer, total);
            return buffer;
        }

        private static async Task WriteAsync(Stream stream, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            await stream.WriteAsync(bytes, 0, bytes.Length);
            await stream.FlushAsync();
        }

        /// <summary>A body source whose every read fails.</summary>
        private sealed class FailingStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) =>
                throw new InvalidOperationException("body source failed");

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>Loopback HTTP/1.1 server; one handler call per accepted connection (1-based index).</summary>
        private sealed class LoopbackServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly Func<NetworkStream, int, Task> _handler;
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly object _lock = new object();
            private int _acceptCount;
            private volatile bool _disposed;

            public LoopbackServer(Func<NetworkStream, int, Task> handler)
            {
                _handler = handler;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = AcceptLoopAsync();
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            public int AcceptCount => Volatile.Read(ref _acceptCount);

            public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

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

                    int index = Interlocked.Increment(ref _acceptCount);
                    _ = Task.Run(() => HandleAsync(client, index));
                }
            }

            private async Task HandleAsync(TcpClient client, int index)
            {
                try
                {
                    await _handler(client.GetStream(), index);
                }
                catch (IOException)
                {
                    // The client closed the connection; the assertions observe the outcome.
                }
                catch (ObjectDisposedException)
                {
                    // Server disposed while the handler ran.
                }
                finally
                {
                    client.Close();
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
