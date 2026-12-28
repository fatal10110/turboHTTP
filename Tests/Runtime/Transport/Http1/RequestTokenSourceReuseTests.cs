using System;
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
    /// The HTTP/1.1 path reuses the request's token source: a buffered body read makes no second linked source
    /// for the caller token the request token already covers (#642), and the first-byte watchdog, which
    /// borrows that source and its timer (#823), never reports the caller's cancel as a silent connection (#674).
    /// </summary>
    [TestFixture]
    public class RequestTokenSourceReuseTests
    {
        // Guard only: never synchronizes a test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);
        // A request timeout that fires, but not before the request head reached the server on a loaded machine.
        private static readonly TimeSpan HeadArrives = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan NeverFires = TimeSpan.FromMinutes(10);

        [Test]
        public void BodyRead_LinkedCallerToken_CallerCancel_IsACancellationWithoutASecondSource()
        {
            AssertAsync.Run(async () =>
            {
                using var caller = new CancellationTokenSource();
                using var request = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
                var stream = new AbandonedReadStream();
                await using var source = NewSource(stream, request.Token, caller.Token);

                var read = source.ReadAsync(new byte[100], caller.Token).AsTask();
                await stream.ReadPending;
                Assert.IsFalse(source.HasLinkedReadSourceForTests, "the request token already covers the caller token");
                caller.Cancel();

                Assert.IsInstanceOf<OperationCanceledException>(await CaptureAsync(read));
                stream.EndRead(0);
            }, Guard);
        }

        [Test]
        public void BodyRead_LinkedCallerToken_RequestDeadline_IsATimeoutWithoutASecondSource()
        {
            AssertAsync.Run(async () =>
            {
                using var caller = new CancellationTokenSource();
                using var request = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
                var stream = new AbandonedReadStream();
                await using var source = NewSource(stream, request.Token, caller.Token);

                var read = source.ReadAsync(new byte[100], caller.Token).AsTask();
                await stream.ReadPending;
                Assert.IsFalse(source.HasLinkedReadSourceForTests, "the request token already covers the caller token");
                request.Cancel(); // what the request's timer does

                AssertTimeout(await CaptureAsync(read));
                stream.EndRead(0);
            }, Guard);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BodyRead_OtherToken_ObservesBothTokens(bool cancelRead)
        {
            AssertAsync.Run(async () =>
            {
                using var caller = new CancellationTokenSource();
                using var request = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
                using var other = new CancellationTokenSource();
                var stream = new AbandonedReadStream();
                await using var source = NewSource(stream, request.Token, caller.Token);

                var read = source.ReadAsync(new byte[100], other.Token).AsTask();
                await stream.ReadPending;
                (cancelRead ? other : request).Cancel();

                var failure = await CaptureAsync(read);
                if (cancelRead)
                    Assert.IsInstanceOf<OperationCanceledException>(failure);
                else
                    AssertTimeout(failure);
                stream.EndRead(0);
            }, Guard);
        }

        [Test]
        public void BodyRead_AfterTheDispatchEnded_CallerCancelStillEndsTheRead()
        {
            AssertAsync.Run(async () =>
            {
                using var caller = new CancellationTokenSource();
                var request = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
                var stream = new AbandonedReadStream();
                await using var source = NewSource(stream, request.Token, caller.Token);
                source.EndRequestScope();
                request.Dispose(); // cuts the link from the caller's token

                var read = source.ReadAsync(new byte[100], caller.Token).AsTask();
                await stream.ReadPending;
                caller.Cancel();

                Assert.IsInstanceOf<OperationCanceledException>(await CaptureAsync(read));
                stream.EndRead(0);
            }, Guard);
        }

        [Test]
        public void BufferedClientRequest_ReadsTheBodyWithoutASecondSource()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new OneConnectionServer();
                bool? linkedAfterRead = null;
                using var client = CreateClient(
                    NeverFires,
                    async (body, ct) =>
                    {
                        // The first half is in, the body is not complete: a source it made is still held.
                        int read = await body.ReadAsync(new byte[2], ct);
                        Assert.Greater(read, 0);
                        linkedAfterRead = ((Http11ResponseBodySource)body).HasLinkedReadSourceForTests;
                        await server.SendAsync("cd");
                    });
                using var caller = new CancellationTokenSource();

                var responseTask = client.Get(server.Url).SendBufferedAsync(caller.Token);
                await server.ReadRequestAsync();
                await server.SendAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nab");
                using var response = await responseTask;

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(false, linkedAfterRead, "the transport must name the caller token its own token covers");
            }, Guard);
        }

        [Test]
        public void RawDispatch_ReadLeftPendingPastTheDispatch_CallerCancelStillEndsIt()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new OneConnectionServer();
                using var transport = new RawSocketTransport(new TcpConnectionPool());
                using var caller = new CancellationTokenSource();
                using var request = new UHttpRequest(HttpMethod.GET, new Uri(server.Url))
                    .WithMetadata(RequestMetadataKeys.AllowCleartext, true);
                Task<int> read = null;
                IResponseBodySource kept = null;
                var handler = new BodyTapHandler(null, body =>
                {
                    kept = body;
                    read = body.ReadAsync(new byte[4], caller.Token).AsTask();
                    return Task.CompletedTask;
                });

                var dispatch = transport.DispatchAsync(request, handler, new RequestContext(request), caller.Token);
                await server.ReadRequestAsync();
                await server.SendAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\n");
                await dispatch;
                Assert.IsNotNull(read, "the response reached the handler");
                Assert.IsFalse(read.IsCompleted);
                caller.Cancel();

                Assert.IsInstanceOf<OperationCanceledException>(await CaptureAsync(read));
                await kept.DisposeAsync();
            }, Guard);
        }

        [Test]
        public void FirstByteWatchdog_CallerCancel_IsNotAWatchdogTimeout()
        {
            AssertAsync.Run(async () =>
            {
                using var caller = new CancellationTokenSource();
                var stream = new Http11ExchangeTests.ScriptedDuplexStream();
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("http://example.test/"));
                using var deadline = new RequestDeadline(
                    Timeout.InfiniteTimeSpan, caller.Token, CancellationToken.None);

                var exchange = Http11ExchangeRunner.SendAsync(
                    stream,
                    new BufferedStreamReader(stream),
                    request,
                    new Http11ExchangeOptions(
                        new StreamingOptions(),
                        NeverFires,
                        static state => ((Http11ExchangeTests.ScriptedDuplexStream)state).AbortFromCallback(state),
                        stream,
                        deadline: deadline),
                    null,
                    new Http11RequestWriteState(),
                    deadline.Token);
                // The stream completes every write synchronously, so the exchange is at the watchdog's wait.
                StringAssert.StartsWith("GET / HTTP/1.1", stream.WrittenText);
                Assert.IsFalse(exchange.IsCompleted);
                caller.Cancel();

                var failure = await CaptureAsync(exchange);
                Assert.IsInstanceOf<OperationCanceledException>(failure);
                Assert.IsFalse(Http11Failure.IsConnectionFailure(failure), "the stale-connection retry must not see it");
                Assert.AreEqual(0, stream.AbortCallbacks, "the caller's cancel is not the watchdog's expiry");
                stream.Abort(); // ends the abandoned read
            }, Guard);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SilentReusedConnection_CallerCancelOrRequestTimeout_KeepsItsErrorAndIsNotRetried(bool callerCancels)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new OneConnectionServer();
                using var client = CreateClient(NeverFires);
                using var caller = new CancellationTokenSource();

                var first = client.Get(server.Url).SendBufferedAsync(caller.Token);
                await server.ReadRequestAsync();
                await server.SendAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
                using (var response = await first)
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                // The same connection, so the watchdog is armed; it gets no answer.
                var second = client.Get(server.Url)
                    .WithTimeout(callerCancels ? NeverFires : HeadArrives)
                    .SendBufferedAsync(caller.Token)
                    .AsTask();
                await server.ReadRequestAsync();
                if (callerCancels)
                    caller.Cancel();

                var failure = await CaptureAsync(second);
                if (callerCancels)
                    Assert.IsInstanceOf<OperationCanceledException>(failure);
                else
                    AssertTimeout(failure);
                Assert.IsFalse(server.HasPendingConnection, "a cancelled request is not sent again");
            }, Guard);
        }

        private static Http11ResponseBodySource NewSource(
            Stream stream, CancellationToken requestToken, CancellationToken linkedCallerToken)
        {
            var reader = new BufferedStreamReader(stream);
            reader.BeginBody();
            var head = new ParsedResponseHead(reader)
            {
                StatusCode = 200,
                Headers = HttpHeaders.Empty,
                KeepAlive = false,
                BodyKind = Http11ResponseBodyKind.ContentLength,
                ContentLength = 100
            };
            return new Http11ResponseBodySource(
                head, null, null, requestToken, TimeSpan.FromSeconds(30), linkedCallerToken: linkedCallerToken);
        }

        private static UHttpClient CreateClient(TimeSpan firstByteTimeout, Func<IResponseBodySource, CancellationToken, Task> onBody = null)
        {
            var options = new UHttpClientOptions
            {
                AllowCleartext = true,
                Transport = new RawSocketTransport(new TcpConnectionPool(
                    maxConnectionsPerHost: 1, reusedConnectionFirstByteTimeout: firstByteTimeout)),
                DisposeTransport = true
            };
            if (onBody != null)
                options.Interceptors.Add(new BodyTapInterceptor(onBody));
            return new UHttpClient(options);
        }

        private static void AssertTimeout(Exception failure)
        {
            Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
            Assert.AreEqual(UHttpErrorType.Timeout, ((UHttpException)failure).HttpError.Type);
        }

        private static async Task<Exception> CaptureAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>Taps the response body of each dispatch with the dispatch's own token.</summary>
        private sealed class BodyTapInterceptor : IHttpInterceptor
        {
            private readonly Func<IResponseBodySource, CancellationToken, Task> _onBody;

            internal BodyTapInterceptor(Func<IResponseBodySource, CancellationToken, Task> onBody) => _onBody = onBody;

            public DispatchFunc Wrap(DispatchFunc next) => (request, handler, context, ct) =>
                next(request, new BodyTapHandler(handler, body => _onBody(body, ct)), context, ct);
        }

        /// <summary>Runs <c>onBody</c> on the body the transport passed, then forwards to <c>inner</c> (or nobody).</summary>
        private sealed class BodyTapHandler : IHttpHandler
        {
            private readonly IHttpHandler _inner;
            private readonly Func<IResponseBodySource, Task> _onBody;

            internal BodyTapHandler(IHttpHandler inner, Func<IResponseBodySource, Task> onBody)
            {
                _inner = inner;
                _onBody = onBody;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context) =>
                _inner?.OnRequestStart(request, context);

            public async ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                await _onBody(body);
                if (_inner != null)
                    await _inner.OnResponseStartAsync(statusCode, headers, body, context);
            }

            public void OnResponseError(UHttpException error, RequestContext context) =>
                _inner?.OnResponseError(error, context);
        }

        /// <summary>A loopback peer the test drives: one accepted connection, answers only what it is told.</summary>
        private sealed class OneConnectionServer : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private TcpClient _connection;

            internal OneConnectionServer() => _listener.Start();

            internal string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

            internal bool HasPendingConnection => _listener.Pending();

            internal async Task ReadRequestAsync()
            {
                _connection ??= await _listener.AcceptTcpClientAsync();
                var stream = _connection.GetStream();
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await stream.ReadAsync(one, 0, 1) == 0)
                        throw new IOException("The client closed the connection.");
                    head.Append((char)one[0]);
                }
            }

            internal Task SendAsync(string ascii)
            {
                var bytes = Encoding.ASCII.GetBytes(ascii);
                return _connection.GetStream().WriteAsync(bytes, 0, bytes.Length);
            }

            public void Dispose()
            {
                _connection?.Close();
                _listener.Stop();
            }
        }
    }
}
