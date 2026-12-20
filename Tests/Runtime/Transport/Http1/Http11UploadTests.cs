using System;
using System.Collections;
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
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// The HTTP/1.1 upload path: an early final response stops the body (RFC 9112 Section 9.5, #1164),
    /// the Trailer header names only fields that can be sent (RFC 9110 Section 6.5.1, #635), the
    /// request-target is visible ASCII before anything is written (RFC 9112 Section 3.2, #636), and a
    /// throwing trailer provider is the caller's non-retryable fault (#1397).
    /// </summary>
    [TestFixture]
    public class Http11UploadTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        // Far more than the loopback socket buffers hold: without the early stop, the whole body is sent.
        private const long LargeBodyBytes = 64L * 1024 * 1024;

        private const string EarlyRejection = "HTTP/1.1 413 Content Too Large\r\nContent-Length: 0\r\n\r\n";
        private const string Ok = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";

        // --- #1164: early final response during a one-shot upload ---

        [Test]
        public void OneShot_EarlyFinalResponse_StopsBodyAndReturnsHeadWithoutKeepAlive()
        {
            AssertAsync.Run(async () =>
            {
                var responseSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var server = new UploadServer(async socket =>
                {
                    await ReadHeadAsync(socket);
                    // The server rejects the upload after the head and keeps draining (no "close").
                    await SendAsciiAsync(socket, EarlyRejection);
                    responseSent.TrySetResult(true);
                    await DrainAsync(socket, long.MaxValue);
                });
                using var client = await server.ConnectAsync();

                var body = new GatedZeroStream(LargeBodyBytes, responseSent.Task);
                using var request = new UHttpRequest(HttpMethod.POST, new Uri(server.Url("/upload")))
                    .WithBodyFactory(_ => new ValueTask<Stream>(body), LargeBodyBytes);
                var writeState = new Http11RequestWriteState();
                var context = new RequestContext(request);
                using var stream = new NetworkStream(client, ownsSocket: false);

                using var head = await Http11Exchange.SendAsync(
                    stream,
                    new Http11ResponseParser.BufferedStreamReader(stream),
                    request,
                    new Http11ExchangeOptions(new StreamingOptions(), earlyResponseSocket: client),
                    context,
                    writeState,
                    CancellationToken.None);

                Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, head.StatusCode);
                Assert.IsFalse(head.KeepAlive, "the request on the wire is incomplete: the connection closes");
                Assert.IsTrue(writeState.StoppedForEarlyResponse);
                Assert.IsFalse(writeState.HasWrittenCompleteMessage);
                Assert.Less(body.Produced, LargeBodyBytes, "the body writer stopped before the end of the body");
                Assert.IsTrue(HasEvent(context, "TransportEarlyResponse"));
            }, Guard);
        }

        [Test]
        public void OneShot_EarlyInterimResponse_DoesNotStopBody()
        {
            AssertAsync.Run(async () =>
            {
                const long bodyBytes = 1024 * 1024;
                var responseSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var server = new UploadServer(async socket =>
                {
                    await ReadHeadAsync(socket);
                    // An unsolicited interim response stays unread during the upload (RFC 9110 Section 15.2).
                    await SendAsciiAsync(socket, "HTTP/1.1 100 Continue\r\n\r\n");
                    responseSent.TrySetResult(true);
                    await DrainAsync(socket, bodyBytes);
                    await SendAsciiAsync(socket, Ok);
                    await DrainAsync(socket, long.MaxValue);
                });
                using var client = await server.ConnectAsync();

                var body = new GatedZeroStream(bodyBytes, responseSent.Task);
                using var request = new UHttpRequest(HttpMethod.POST, new Uri(server.Url("/upload")))
                    .WithBodyFactory(_ => new ValueTask<Stream>(body), bodyBytes);
                var writeState = new Http11RequestWriteState();
                using var stream = new NetworkStream(client, ownsSocket: false);

                using var head = await Http11Exchange.SendAsync(
                    stream,
                    new Http11ResponseParser.BufferedStreamReader(stream),
                    request,
                    new Http11ExchangeOptions(new StreamingOptions(), earlyResponseSocket: client),
                    new RequestContext(request),
                    writeState,
                    CancellationToken.None);

                Assert.AreEqual(HttpStatusCode.OK, head.StatusCode);
                Assert.IsTrue(head.KeepAlive);
                Assert.IsFalse(writeState.StoppedForEarlyResponse);
                Assert.IsTrue(writeState.HasWrittenCompleteMessage);
                Assert.AreEqual(bodyBytes, body.Produced);
            }, Guard);
        }

        [Test]
        public void Transport_EarlyFinalResponse_ReturnsItAndClosesConnection()
        {
            AssertAsync.Run(async () =>
            {
                var responseSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var server = new UploadServer(async socket =>
                {
                    while (true)
                    {
                        var head = await ReadHeadAsync(socket);
                        if (head == null)
                            return;

                        if (head.StartsWith("POST", StringComparison.Ordinal))
                        {
                            await SendAsciiAsync(socket, EarlyRejection);
                            responseSent.TrySetResult(true);
                            await DrainAsync(socket, long.MaxValue);
                            return;
                        }

                        await SendAsciiAsync(socket, Ok);
                    }
                });
                using var client = CreateClient();

                var body = new GatedZeroStream(LargeBodyBytes, responseSent.Task);
                using (var rejected = await client.Post(server.Url("/upload"))
                           .WithBodyFactory(_ => new ValueTask<Stream>(body), LargeBodyBytes)
                           .SendBufferedAsync())
                {
                    Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
                }

                Assert.Less(body.Produced, LargeBodyBytes);

                // One connection per host: the next request only runs once the rejected one was closed.
                using (var next = await client.Get(server.Url("/after")).SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, next.StatusCode);

                Assert.AreEqual(2, server.Accepted, "the connection with the incomplete request was not reused");
            }, Guard);
        }

        [TestCase("HTTP/1.1 413", true)]
        [TestCase("HTTP/1.0 500 Internal", true)]
        [TestCase("HTTP/1.1 301", true)]
        [TestCase("HTTP/1.1 100", false)]
        [TestCase("HTTP/1.1 103", false)]
        [TestCase("HTTP/1.1 200", false)]
        [TestCase("HTTP/1.1 41", false)]
        [TestCase("HTTP/2.0 413", false)]
        [TestCase("XTTP/1.1 413", false)]
        [TestCase("HTTP/1.1 4x3", false)]
        public void EarlyResponseProbe_RecognizesFinalNonSuccessStatusLine(string prefix, bool expected)
        {
            Assert.AreEqual(
                expected,
                Http11RequestSerializer.IsFinalNonSuccessStatusLine(Encoding.ASCII.GetBytes(prefix)));
        }

        [UnityTest]
        public IEnumerator EarlyResponseProbe_WithNoResponseBytes_AllocatesNothing()
        {
            const int probes = 10000;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Socket accepted = null;
            var meter = new AllocationMeter();
            try
            {
                client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                accepted = listener.AcceptSocket();

                yield return meter.Calibrate();
                bool anyStop = Http11RequestSerializer.HasEarlyFinalNonSuccessResponse(client); // warm-up

                yield return null;
                meter.Begin();
                for (int i = 0; i < probes; i++)
                    anyStop |= Http11RequestSerializer.HasEarlyFinalNonSuccessResponse(client);
                meter.End();
                yield return null;

                TestContext.WriteLine($"Allocated {meter.Allocated} bytes for {probes} probes ({meter.Name}).");
                Assert.IsFalse(anyStop);
                // Less than one byte per probe: a per-chunk allocation would be at least an object header each.
                Assert.Less(meter.Allocated, probes);
            }
            finally
            {
                meter.Dispose();
                accepted?.Dispose();
                client.Dispose();
                listener.Stop();
            }
        }

        [UnityTest]
        public IEnumerator EarlyResponseTlsCheck_WithNoReceivedBytes_AllocatesNothing()
        {
            const int probes = 10000;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Socket accepted = null;
            NetworkStream stream = null;
            var meter = new AllocationMeter();
            try
            {
                client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                accepted = listener.AcceptSocket();
                stream = new NetworkStream(client, ownsSocket: false);
                using var reader = new Http11ResponseParser.BufferedStreamReader(stream);
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://localhost/upload"))
                    .WithBody(new byte[1024 * 1024]);
                var check = Http11TlsEarlyResponseRead.CreateFor(
                    reader,
                    request,
                    new Http11ExchangeOptions(new StreamingOptions(), earlyResponseSocket: client, earlyResponseOverTls: true),
                    context: null,
                    new Http11RequestWriteState(),
                    CancellationToken.None);
                Assert.IsNotNull(check, "a large body over TLS arms the check");

                yield return meter.Calibrate();
                bool anyStop = check.HasFinalNonSuccessHead(); // warm-up

                yield return null;
                meter.Begin();
                for (int i = 0; i < probes; i++)
                    anyStop |= check.HasFinalNonSuccessHead();
                meter.End();
                yield return null;

                TestContext.WriteLine($"Allocated {meter.Allocated} bytes for {probes} TLS checks ({meter.Name}).");
                Assert.IsFalse(anyStop);
                Assert.IsNull(check.PendingHead, "no received byte, no response read");
                // Less than one byte per check: a per-chunk allocation would be at least an object header each.
                Assert.Less(meter.Allocated, probes);
            }
            finally
            {
                meter.Dispose();
                stream?.Dispose();
                accepted?.Dispose();
                client.Dispose();
                listener.Stop();
            }
        }

        // --- #635: the Trailer header names only fields that can be sent ---

        [Test]
        public void Serialize_ProhibitedDeclaredTrailer_IsNotAnnouncedNorSent()
        {
            AssertAsync.Run(async () =>
            {
                using var request = ChunkedPost()
                    .WithRequestTrailers(
                        new[] { "X-Checksum", "Content-Length" },
                        () =>
                        {
                            var trailers = new HttpHeaders();
                            trailers.Set("X-Checksum", "abc");
                            trailers.Set("Content-Length", "5");
                            return trailers;
                        });

                var written = await SerializeToTextAsync(request);

                StringAssert.Contains("\r\nTrailer: X-Checksum\r\n", written);
                StringAssert.DoesNotContain("Trailer: X-Checksum,", written);
                StringAssert.EndsWith("5\r\nhello\r\n0\r\nX-Checksum: abc\r\n\r\n", written);
            });
        }

        [Test]
        public void Serialize_OnlyProhibitedDeclaredTrailers_SendsNoTrailerHeader()
        {
            AssertAsync.Run(async () =>
            {
                using var request = ChunkedPost()
                    .WithRequestTrailers(new[] { "Host", "Authorization" }, () => new HttpHeaders());

                var written = await SerializeToTextAsync(request);

                StringAssert.DoesNotContain("\r\nTrailer:", written);
                StringAssert.EndsWith("5\r\nhello\r\n0\r\n\r\n", written);
            });
        }

        [Test]
        public void Transport_ProhibitedDeclaredTrailer_RecordsOmissionEvent()
        {
            using var request = ChunkedPost()
                .WithRequestTrailers(new[] { "X-Checksum", "Content-Length", "TE" }, () => new HttpHeaders());
            var context = new RequestContext(request);

            RawSocketTransport.RecordOmittedRequestTrailers(request, context);

            var omitted = FindEvent(context, "TransportRequestTrailerOmitted");
            Assert.IsNotNull(omitted);
            Assert.AreEqual("Content-Length, TE", omitted.Data["names"]);
        }

        [Test]
        public void Transport_AllowedDeclaredTrailers_RecordNoOmissionEvent()
        {
            using var request = ChunkedPost()
                .WithRequestTrailers(new[] { "X-Checksum" }, () => new HttpHeaders());
            var context = new RequestContext(request);

            RawSocketTransport.RecordOmittedRequestTrailers(request, context);

            Assert.IsNull(FindEvent(context, "TransportRequestTrailerOmitted"));
        }

        // --- #636: the request-target is validated before anything is written ---

        [TestCase("/a", 0x20)]
        [TestCase("/a", 0x09)]
        [TestCase("/a", 0x0D)]
        [TestCase("/a", 0x0A)]
        [TestCase("/a", 0x00)]
        [TestCase("/a", 0x7F)]
        [TestCase("/caf", 0xE9)]
        [TestCase("http://example.test/a", 0x20)]
        public void ValidateRequestTarget_CharacterOutsideVisibleAscii_IsRejected(string prefix, int codePoint)
        {
            // The character is built here so no control character reaches the test name.
            var target = prefix + (char)codePoint + "b";
            Assert.Throws<HttpFieldValidationException>(() => Http11RequestSerializer.ValidateRequestTarget(target));
        }

        [TestCase("http://example.test/a%20b/c?q=x%26y&z=%E2%9C%93", "/a%20b/c?q=x%26y&z=%E2%9C%93")]
        [TestCase("http://example.test/", "/")]
        [TestCase("http://example.test/~user/;p?a=b&c=d!$'()*+,:@", "/~user/;p?a=b&c=d!$'()*+,:@")]
        public void Serialize_PercentEncodedTarget_IsUnchanged(string uri, string expectedTarget)
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.GET, new Uri(uri));
                var written = await SerializeToTextAsync(request);
                StringAssert.StartsWith("GET " + expectedTarget + " HTTP/1.1\r\n", written);
            });
        }

        [Test]
        public void Serialize_AbsoluteFormTarget_IsUnchanged()
        {
            AssertAsync.Run(async () =>
            {
                var metadata = new Dictionary<string, object> { [RequestMetadataKeys.ProxyAbsoluteForm] = true };
                using var request = new UHttpRequest(
                    HttpMethod.GET,
                    new Uri("http://example.test/a%20b?q=%2F"),
                    metadata: metadata);

                var written = await SerializeToTextAsync(request);

                StringAssert.StartsWith("GET http://example.test/a%20b?q=%2F HTTP/1.1\r\n", written);
            });
        }

        [Test]
        public void Serialize_UnescapedUriPathAndQuery_IsRejectedBeforeAnyWrite()
        {
            AssertAsync.Run(async () =>
            {
                // A Uri test double: the obsolete dontEscape constructor keeps the raw characters in
                // PathAndQuery on runtimes that honor it (.NET Framework reference source, Mono). Runtimes
                // that ignore the flag escape them, and the escaped target goes out unchanged.
#pragma warning disable CS0618
                var uri = new Uri("http://example.test/a b?q=1", true);
#pragma warning restore CS0618
                using var request = new UHttpRequest(HttpMethod.GET, uri);
                using var stream = new MemoryStream();

                if (!IsVisibleAscii(uri.PathAndQuery))
                {
                    try
                    {
                        await Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None);
                        Assert.Fail("A request-target with whitespace must be rejected.");
                    }
                    catch (HttpFieldValidationException)
                    {
                    }

                    Assert.AreEqual(0, stream.Length, "nothing was written");
                    using var timeout = new CancellationTokenSource();
                    var mapped = RawSocketTransport.MapDispatchAttemptFailure(
                        new HttpFieldValidationException("probe"),
                        request,
                        new RequestContext(request),
                        timeout,
                        CancellationToken.None) as UHttpException;
                    Assert.IsNotNull(mapped);
                    Assert.AreEqual(UHttpErrorType.InvalidRequest, mapped.HttpError.Type);
                }
                else
                {
                    await Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None);
                    var written = Encoding.ASCII.GetString(stream.ToArray());
                    StringAssert.StartsWith("GET " + uri.PathAndQuery + " HTTP/1.1\r\n", written);
                }
            });
        }

        // --- #1397: a throwing trailer provider is the caller's non-retryable fault ---

        [Test]
        public void Serialize_ThrowingTrailerProvider_IsRequestFaultAndSendsNoTerminalChunk()
        {
            AssertAsync.Run(async () =>
            {
                var boom = new InvalidOperationException("trailer provider boom");
                using var request = ChunkedPost().WithRequestTrailers(new[] { "X-Checksum" }, () => throw boom);
                var writeState = new Http11RequestWriteState();
                using var stream = new MemoryStream();

                Http11RequestException fault = null;
                try
                {
                    await Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None, writeState);
                }
                catch (Http11RequestException ex)
                {
                    fault = ex;
                }

                Assert.IsNotNull(fault);
                Assert.AreSame(boom, fault.InnerException);
                Assert.IsTrue(writeState.BodySourceFailed);
                Assert.IsFalse(writeState.HasWrittenCompleteMessage);
                StringAssert.EndsWith("5\r\nhello\r\n", Encoding.ASCII.GetString(stream.ToArray()));
            });
        }

        [Test]
        public void Serialize_TrailerProviderCancellationAndMappedErrors_PassThrough()
        {
            AssertAsync.Run(async () =>
            {
                var cancelled = new OperationCanceledException("cancelled");
                var mapped = new UHttpException(new UHttpError(UHttpErrorType.Timeout, "mapped"));
                foreach (var thrown in new Exception[] { cancelled, mapped })
                {
                    using var request = ChunkedPost().WithRequestTrailers(new[] { "X-Checksum" }, () => throw thrown);
                    Exception caught = null;
                    try
                    {
                        await Http11RequestSerializer.SerializeAsync(request, new MemoryStream(), CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        caught = ex;
                    }

                    Assert.AreSame(thrown, caught);
                }
            });
        }

        [Test]
        public void Transport_ThrowingTrailerProviderOnReusedConnection_IsInvalidRequest_BodyOpenedOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new UploadServer(async socket =>
                {
                    while (true)
                    {
                        var head = await ReadHeadAsync(socket);
                        if (head == null)
                            return;

                        if (head.StartsWith("POST", StringComparison.Ordinal))
                        {
                            await DrainAsync(socket, long.MaxValue);
                            return;
                        }

                        await SendAsciiAsync(socket, Ok);
                    }
                });
                using var client = CreateClient();
                using (var warm = await client.Get(server.Url("/warm")).SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, warm.StatusCode);

                var boom = new InvalidOperationException("trailer provider boom");
                int opens = 0;
                UHttpException failure = null;
                try
                {
                    using var response = await client.Post(server.Url("/upload"))
                        .WithBodyFactory(_ =>
                        {
                            Interlocked.Increment(ref opens);
                            return new ValueTask<Stream>(new MemoryStream(Encoding.ASCII.GetBytes("hello"), writable: false));
                        })
                        .WithRequestTrailers(new[] { "X-Checksum" }, () => throw boom)
                        .SendBufferedAsync();
                }
                catch (UHttpException ex)
                {
                    failure = ex;
                }

                Assert.IsNotNull(failure);
                Assert.AreEqual(UHttpErrorType.InvalidRequest, failure.HttpError.Type, failure.ToString());
                Assert.IsFalse(failure.HttpError.IsRetryable());
                Assert.IsTrue(ChainContains(failure, boom), "the provider's exception is in the cause chain");
                Assert.AreEqual(1, Volatile.Read(ref opens), "a request fault is never a stale-connection retry");
            }, Guard);
        }

        // --- helpers ---

        private static UHttpRequest ChunkedPost() =>
            new UHttpRequest(HttpMethod.POST, new Uri("http://example.test/upload"))
                .WithBodyFactory(_ => new ValueTask<Stream>(new MemoryStream(Encoding.ASCII.GetBytes("hello"), writable: false)));

        private static async Task<string> SerializeToTextAsync(UHttpRequest request)
        {
            using var stream = new MemoryStream();
            await Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None);
            return Encoding.ASCII.GetString(stream.ToArray());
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

        private static bool IsVisibleAscii(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] < '\u0021' || value[i] > '\u007E')
                    return false;
            }

            return true;
        }

        private static bool ChainContains(Exception root, Exception target)
        {
            for (var current = root; current != null; current = current.InnerException)
            {
                if (ReferenceEquals(current, target))
                    return true;
                if (current is UHttpException uhttp && uhttp.HttpError.InnerException != null &&
                    ChainContains(uhttp.HttpError.InnerException, target))
                {
                    return true;
                }
            }

            return false;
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

        private static async Task SendAsciiAsync(Socket socket, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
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
    }
}
