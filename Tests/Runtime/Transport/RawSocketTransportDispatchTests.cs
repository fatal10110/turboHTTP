using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// RawSocketTransport.DispatchAsync contracts: the transport's wire copies never replace
    /// context.Request (#667), a handler whose OnResponseError throws gets no second error callback (#668),
    /// the HTTP/2 options are the transport's own copy and the options factory checks its arguments (#820),
    /// and an invalid request fails before a connection is dialed or leased (#626).
    /// </summary>
    [TestFixture]
    public class RawSocketTransportDispatchTests
    {
        private static readonly byte[] Payload = Encoding.ASCII.GetBytes("payload");

        // ---- #667 ----

        [Test]
        public void AutoInjectedExpect_IsSent_ButContextRequestStaysTheCallersRequest()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new LoopbackServer(reject417: false);
                using var transport = CreateTransport(autoExpectThreshold: 4);
                var request = Post(server.Port);
                var context = new RequestContext(request);
                var handler = new RecordingHandler();

                await transport.DispatchAsync(request, handler, context, CancellationToken.None);

                Assert.IsNull(handler.Error, handler.Error?.ToString());
                Assert.AreEqual(200, handler.StatusCode);
                Assert.AreEqual("100-continue", handler.SentExpect, "OnRequestStart sees the request as sent");
                Assert.AreEqual(new[] { "100-continue" }, server.ExpectValues.ToArray(), "the expectation went out");
                Assert.AreSame(request, handler.ContextRequestAtResponseStart, "during the dispatch");
                Assert.AreSame(request, context.Request, "after the dispatch");
                Assert.IsFalse(request.Headers.Contains("Expect"), "the caller's request is never modified");
            });
        }

        [Test]
        public void ExpectationFailedRepeat_ContextRequestStaysTheCallersRequest()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new LoopbackServer(reject417: true);
                using var transport = CreateTransport(autoExpectThreshold: 4);
                var request = Post(server.Port);
                var context = new RequestContext(request);
                var handler = new RecordingHandler();

                await transport.DispatchAsync(request, handler, context, CancellationToken.None);

                Assert.IsNull(handler.Error, handler.Error?.ToString());
                Assert.AreEqual(200, handler.StatusCode, "the 417 is repeated without the expectation");
                Assert.AreEqual(new[] { "100-continue", null }, server.ExpectValues.ToArray());
                Assert.AreSame(request, handler.ContextRequestAtResponseStart);
                Assert.AreSame(request, context.Request);
                Assert.IsFalse(context.Request.Headers.Contains("Expect"));
            });
        }

        // ---- #668 ----

        [Test]
        public void HandlerOnResponseErrorThrowingUHttpException_IsCalledOnce_AndItsExceptionSurfaces()
        {
            using var server = new LoopbackServer(reject417: false);
            using var transport = CreateTransport(autoExpectThreshold: null);
            var request = TestHelpers.AllowLoopbackCleartext(
                new UHttpRequest(HttpMethod.GET, new Uri($"http://127.0.0.1:{server.Port}/")));
            var context = new RequestContext(request);
            var handler = new RethrowingErrorHandler();

            var thrown = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                await transport.DispatchAsync(request, handler, context, CancellationToken.None));

            Assert.AreEqual(1, handler.ErrorCallbacks, "OnResponseError runs at most once per request");
            Assert.AreSame(handler.FirstError, thrown, "the handler's own exception surfaces unchanged");
            StringAssert.Contains(RethrowingErrorHandler.StartFailure, thrown.ToString());
            Assert.AreEqual(1, context.Timeline.Count(e => e.Name == "RequestFailed"));
        }

        // ---- #820 ----

        [Test]
        public void Http2Options_ChangedAfterConstruction_HaveNoEffect()
        {
            var options = new Http2Options { MaxConcurrentStreams = 7 };
            using var transport = new RawSocketTransport(null, TlsBackend.Auto, options);

            options.MaxConcurrentStreams = 1;
            options.EnableHttp2ThroughConnectTunnels = true;

            var managerOptions = ManagerOptions(transport);
            Assert.AreNotSame(options, managerOptions, "connections are created from the transport's own copy");
            Assert.AreEqual(7, managerOptions.MaxConcurrentStreams);
            Assert.IsFalse(managerOptions.EnableHttp2ThroughConnectTunnels);
            Assert.AreSame(AlpnProtocols.Http11Only, transport.ConnectTunnelAlpnProtocols);
        }

        [Test]
        public void OptionsFactory_NullArguments_ThrowArgumentNullException()
        {
            var ex = Assert.Throws<ArgumentNullException>(() =>
                RawSocketTransport.Registration.WithOptions(TlsBackend.Auto, null, new Http2Options(), new StreamingOptions()));
            Assert.AreEqual("poolOptions", ex.ParamName);

            ex = Assert.Throws<ArgumentNullException>(() =>
                RawSocketTransport.Registration.WithOptions(TlsBackend.Auto, new ConnectionPoolOptions(), null, new StreamingOptions()));
            Assert.AreEqual("http2Options", ex.ParamName);

            ex = Assert.Throws<ArgumentNullException>(() =>
                RawSocketTransport.Registration.WithOptions(TlsBackend.Auto, new ConnectionPoolOptions(), new Http2Options(), null));
            Assert.AreEqual("streamingOptions", ex.ParamName);
        }

        // ---- #626 ----

        [Test]
        public void InvalidHeader_FailsWithInvalidRequest_WithoutDialing()
        {
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    using var transport = CreateTransport(autoExpectThreshold: 4);
                    // A body over the threshold: the Expect-injected copy is what gets validated (#667).
                    var request = Post(port);
                    request.Headers.AddUnvalidatedForTesting("Authorization", "Bearer secret-value\n");
                    var context = new RequestContext(request);
                    var handler = new RecordingHandler();

                    await transport.DispatchAsync(request, handler, context, CancellationToken.None);

                    AssertInvalidRequest<ArgumentException>(handler);
                    Assert.IsFalse(listener.Pending(), "no connection is opened for an invalid request");
                    Assert.IsFalse(context.Timeline.Any(e => e.Name == "TransportConnecting"));
                    Assert.AreSame(request, context.Request);
                    StringAssert.DoesNotContain("secret-value", handler.Error.Message, "the value never reaches the message");
                }
                finally
                {
                    listener.Stop();
                }
            });
        }

        [Test]
        public void InvalidHeader_LeavesTheIdlePooledConnectionPooled()
        {
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var tcp = new TcpClient();
                try
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                    using var transport = new RawSocketTransport(pool);

                    await tcp.ConnectAsync(IPAddress.Loopback, port);
                    using var serverSide = await listener.AcceptTcpClientAsync();
                    var pooled = new PooledConnection(tcp.Client, new HoldingNetworkStream(tcp.Client), "127.0.0.1", port, false);
                    var idle = IdleQueue(pool, $"127.0.0.1:{port}:");
                    idle.Enqueue(pooled);

                    var request = TestHelpers.AllowLoopbackCleartext(
                        new UHttpRequest(HttpMethod.GET, new Uri($"http://127.0.0.1:{port}/")));
                    request.Headers.AddUnvalidatedForTesting("X-Bad", "a\u0001b");
                    var handler = new RecordingHandler();

                    await transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None);

                    AssertInvalidRequest<ArgumentException>(handler);
                    Assert.AreEqual(1, idle.Count, "the idle connection is neither taken nor destroyed");
                    Assert.IsTrue(idle.TryPeek(out var stillIdle) && ReferenceEquals(pooled, stillIdle));
                    Assert.IsFalse(listener.Pending(), "no new connection is opened");
                }
                finally
                {
                    tcp.Dispose();
                    listener.Stop();
                }
            });
        }

        [Test]
        public void TrailersOnKnownLengthHttpBody_FailWithInvalidRequest_WithoutDialing()
        {
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    using var transport = CreateTransport(autoExpectThreshold: null);
                    var request = Post(port).WithRequestTrailers(new[] { "X-Checksum" }, () => new HttpHeaders());
                    var handler = new RecordingHandler();

                    await transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None);

                    AssertInvalidRequest<Http11RequestException>(handler);
                    Assert.IsFalse(listener.Pending(), "HTTP/1.1 cannot send it: no connection is opened");
                }
                finally
                {
                    listener.Stop();
                }
            });
        }

        [Test]
        public void TrailersOnKnownLengthHttpsBody_AreLeftToTheNegotiatedProtocol()
        {
            // HTTP/2 sends trailers with any body (RFC 9113 Section 8.1); only ALPN decides.
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/"), body: Payload)
                .WithRequestTrailers(new[] { "X-Checksum" }, () => new HttpHeaders());

            Assert.DoesNotThrow(() => RawSocketTransport.ValidateRequestBeforeConnect(request, secure: true));
            Assert.Throws<UHttpException>(() => RawSocketTransport.ValidateRequestBeforeConnect(request, secure: false));
        }

        // ---- helpers ----

        private static RawSocketTransport CreateTransport(long? autoExpectThreshold)
        {
            return new RawSocketTransport(
                pool: null,
                tlsBackend: TlsBackend.Auto,
                http2Options: new Http2Options(),
                streamingOptions: new StreamingOptions
                {
                    AutoExpectContinueThresholdBytes = autoExpectThreshold,
                    ExpectContinueTimeoutMs = 5000
                });
        }

        private static UHttpRequest Post(int port) =>
            TestHelpers.AllowLoopbackCleartext(new UHttpRequest(
                HttpMethod.POST,
                new Uri($"http://127.0.0.1:{port}/upload"),
                body: Payload));

        private static void AssertInvalidRequest<TInner>(RecordingHandler handler) where TInner : Exception
        {
            Assert.IsNotNull(handler.Error, "the failure reaches OnResponseError");
            Assert.AreEqual(1, handler.ErrorCallbacks);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, handler.Error.HttpError.Type, handler.Error.ToString());
            Assert.IsFalse(handler.Error.HttpError.IsRetryable());
            Assert.IsInstanceOf<TInner>(handler.Error.InnerException, handler.Error.ToString());
        }

        private static Http2Options ManagerOptions(RawSocketTransport transport)
        {
            var manager = (Http2ConnectionManager)typeof(RawSocketTransport)
                .GetField("_h2Manager", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(transport);
            return (Http2Options)typeof(Http2ConnectionManager)
                .GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(manager);
        }

        private static ConcurrentQueue<PooledConnection> IdleQueue(TcpConnectionPool pool, string key)
        {
            var idle = (ConcurrentDictionary<string, ConcurrentQueue<PooledConnection>>)typeof(TcpConnectionPool)
                .GetField("_idleConnections", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(pool);
            return idle.GetOrAdd(key, _ => new ConcurrentQueue<PooledConnection>());
        }

        private sealed class RecordingHandler : IHttpHandler
        {
            private int _errorCallbacks;

            public string SentExpect { get; private set; }
            public int StatusCode { get; private set; }
            public UHttpRequest ContextRequestAtResponseStart { get; private set; }
            public UHttpException Error { get; private set; }
            public int ErrorCallbacks => Volatile.Read(ref _errorCallbacks);

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                SentExpect = request.Headers.Get("Expect");
            }

            public ValueTask OnResponseStartAsync(int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                StatusCode = statusCode;
                ContextRequestAtResponseStart = context.Request;
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Interlocked.Increment(ref _errorCallbacks);
                Error = error;
            }
        }

        /// <summary>Fails in OnResponseStart, then rethrows the error it is given from OnResponseError.</summary>
        private sealed class RethrowingErrorHandler : IHttpHandler
        {
            public const string StartFailure = "handler-start-failure";
            private int _errorCallbacks;

            public UHttpException FirstError { get; private set; }
            public int ErrorCallbacks => Volatile.Read(ref _errorCallbacks);

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                throw new InvalidOperationException(StartFailure);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                if (Interlocked.Increment(ref _errorCallbacks) == 1)
                    FirstError = error;
                throw error;
            }
        }

        /// <summary>
        /// Loopback HTTP/1.1 server: records each request's Expect value, answers an expectation with
        /// 100 Continue (or a 417 and close when <c>reject417</c>), reads the body by Content-Length and
        /// answers 200 with Connection: close.
        /// </summary>
        private sealed class LoopbackServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly bool _reject417;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();

            public LoopbackServer(bool reject417)
            {
                _reject417 = reject417;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = Task.Run(AcceptLoopAsync);
            }

            public int Port { get; }
            public ConcurrentQueue<string> ExpectValues { get; } = new ConcurrentQueue<string>();

            public void Dispose()
            {
                _cts.Cancel();
                _listener.Stop();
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
                    catch (Exception) when (_cts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (SocketException)
                    {
                        continue;
                    }

                    _ = Task.Run(() => ServeAsync(client));
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var head = await ReadHeadAsync(stream).ConfigureAwait(false);
                        if (head == null)
                            return;

                        string expect = HeaderValue(head, "Expect");
                        ExpectValues.Enqueue(expect);
                        if (expect != null)
                        {
                            if (_reject417)
                            {
                                await WriteAsync(stream, "HTTP/1.1 417 Expectation Failed\r\nContent-Length: 4\r\nConnection: close\r\n\r\nnope")
                                    .ConfigureAwait(false);
                                return;
                            }

                            await WriteAsync(stream, "HTTP/1.1 100 Continue\r\n\r\n").ConfigureAwait(false);
                        }

                        var length = HeaderValue(head, "Content-Length");
                        int remaining = length == null ? 0 : int.Parse(length);
                        var buffer = new byte[256];
                        while (remaining > 0)
                        {
                            int read = await stream.ReadAsync(buffer, 0, Math.Min(buffer.Length, remaining)).ConfigureAwait(false);
                            if (read <= 0)
                                return;
                            remaining -= read;
                        }

                        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok")
                            .ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            private static async Task<string> ReadHeadAsync(NetworkStream stream)
            {
                var head = new StringBuilder();
                var one = new byte[1];
                while (head.Length < 16 * 1024)
                {
                    int read = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);
                    if (read <= 0)
                        return null;
                    head.Append((char)one[0]);
                    if (head.Length >= 4 && head.ToString(head.Length - 4, 4) == "\r\n\r\n")
                        return head.ToString();
                }

                return null;
            }

            private static string HeaderValue(string head, string name)
            {
                foreach (var line in head.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0 && string.Equals(line.Substring(0, colon), name, StringComparison.OrdinalIgnoreCase))
                        return line.Substring(colon + 1).Trim();
                }

                return null;
            }

            private static Task WriteAsync(NetworkStream stream, string text)
            {
                var bytes = Encoding.ASCII.GetBytes(text);
                return stream.WriteAsync(bytes, 0, bytes.Length);
            }
        }
    }
}
