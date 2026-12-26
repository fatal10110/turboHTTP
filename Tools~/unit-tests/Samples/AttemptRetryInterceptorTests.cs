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
using TurboHTTP.RateLimit;
using TurboHTTP.Samples.CustomInterceptor;
using TurboHTTP.Tests.PublicApi;

namespace TurboHTTP.Tests.Samples
{
    /// <summary>
    /// Runs <c>Samples~/06-CustomInterceptor</c> (#76): the DLL the shadow build compiled without a friend grant.
    /// </summary>
    [TestFixture]
    public class AttemptRetryInterceptorTests
    {
        private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(7);
        private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(1);

        // A backoff no test waits for: a test that ends in time did not use it.
        private static readonly TimeSpan Never = TimeSpan.FromDays(20);

        [Test]
        public void TimeoutThen503Then200_GivesTheCallerThe200()
        {
            AssertAsync.Run(async () =>
            {
                var payload = new byte[] { 1, 2, 3, 4 };
                var discarded = new ProbeResponseBody(totalBytes: 16);
                var sent = new List<UHttpRequest>();
                using var client = Client(Retry(), async (request, handler, context, ct) =>
                {
                    sent.Add(request);
                    Assert.AreSame(request, context.Request);
                    Assert.IsNull(request.Headers.Get("X-Attempt"), "an attempt sees the headers of an earlier one");
                    request.WithHeader("X-Attempt", sent.Count.ToString());
                    Assert.AreEqual(AttemptTimeout, request.Timeout);
                    Assert.IsTrue(request.TryGetBufferedContent(out var body));
                    CollectionAssert.AreEqual(payload, body.ToArray());

                    handler.OnRequestStart(request, context);
                    if (sent.Count == 1)
                        handler.OnResponseError(TimedOut(), context);
                    else if (sent.Count == 2)
                        await handler.OnResponseStartAsync(503, new HttpHeaders(), discarded, context);
                    else
                        await handler.OnResponseStartAsync(200, new HttpHeaders(), new ProbeResponseBody(), context);
                });

                var callerRequest = client.Put(PublicApiClient.Url).WithBody(payload);
                using var response = await callerRequest.SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(3, sent.Count);
                Assert.AreSame(callerRequest, response.Request);
                Assert.AreEqual(1, discarded.DisposeCount + discarded.AbortCount, "the 503 body is released once");
            });
        }

        [Test]
        public void AttemptTimeout_IsNeverLongerThanTheCallersTimeout()
        {
            AssertAsync.Run(async () =>
            {
                var timeouts = new List<TimeSpan>();
                using var client = Client(Retry(), (request, handler, context, ct) =>
                {
                    timeouts.Add(request.Timeout);
                    return Respond(200, request, handler, context);
                });

                foreach (var timeout in new[] { TimeSpan.FromSeconds(2), TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan })
                    (await client.Get(PublicApiClient.Url).WithTimeout(timeout).SendBufferedAsync()).Dispose();

                CollectionAssert.AreEqual(
                    new[] { TimeSpan.FromSeconds(2), AttemptTimeout, AttemptTimeout }, timeouts);
            });
        }

        [TestCase(500, 3)]
        [TestCase(502, 3)]
        [TestCase(503, 3)]
        [TestCase(504, 3)]
        [TestCase(501, 1)]
        [TestCase(404, 1)]
        [TestCase(200, 1)]
        public void Status_IsRetriedUntilTheLastAttempt_WhichTheCallerGets(int status, int expectedAttempts)
        {
            AssertAsync.Run(async () =>
            {
                var attempts = 0;
                using var client = Client(Retry(), (request, handler, context, ct) =>
                {
                    attempts++;
                    return Respond(status, request, handler, context);
                });

                using var response = await client.Get(PublicApiClient.Url).SendBufferedAsync();

                Assert.AreEqual(status, (int)response.StatusCode);
                Assert.AreEqual(expectedAttempts, attempts);
            });
        }

        [TestCase(UHttpErrorType.Timeout, 3)]
        [TestCase(UHttpErrorType.NetworkError, 3)]
        [TestCase(UHttpErrorType.CertificateError, 1)]
        public void Error_IsRetriedOnlyWhenRetryable_AndTheLastOneReachesTheCaller(UHttpErrorType type, int expectedAttempts)
        {
            AssertAsync.Run(async () =>
            {
                var attempts = 0;
                using var client = Client(Retry(), (request, handler, context, ct) =>
                {
                    attempts++;
                    handler.OnRequestStart(request, context);
                    handler.OnResponseError(new UHttpException(new UHttpError(type, "attempt failed")), context);
                    return Task.CompletedTask;
                });

                UHttpException error = null;
                try
                {
                    (await client.Get(PublicApiClient.Url).SendBufferedAsync()).Dispose();
                }
                catch (UHttpException ex)
                {
                    error = ex;
                }

                Assert.IsNotNull(error);
                Assert.AreEqual(type, error.HttpError.Type);
                Assert.AreEqual(expectedAttempts, attempts);
            });
        }

        // RFC 9110 section 10.2.3. The dates are far in the past: only the Date header makes them a delay.
        [TestCase("0", null, 2)]
        [TestCase("61", null, 1)]
        [TestCase("99999999999999999999", null, 1)]
        [TestCase("Sun, 06 Nov 1994 08:49:37 GMT", "Sun, 06 Nov 1994 08:49:37 GMT", 2)]
        [TestCase("Sun, 06 Nov 1994 09:49:37 GMT", "Sun, 06 Nov 1994 08:49:37 GMT", 1)]
        [TestCase("Sunday, 06-Nov-94 09:49:37 GMT", "Sun, 06 Nov 1994 08:49:37 GMT", 1)]
        public void RetryAfter_ReplacesTheBackoff_OrEndsTheRetriesWhenItIsTooLong(
            string retryAfter, string date, int expectedAttempts)
        {
            AssertAsync.Run(async () =>
            {
                var attempts = 0;
                var interceptor = new AttemptRetryInterceptor(3, AttemptTimeout, MaxDelay, MaxDelay);
                using var client = Client(interceptor, (request, handler, context, ct) =>
                {
                    var headers = new HttpHeaders();
                    headers.Set("Retry-After", retryAfter);
                    if (date != null)
                        headers.Set("Date", date);
                    return Respond(++attempts == 1 ? 503 : 200, request, handler, context, headers);
                });

                using var response = await client.Get(PublicApiClient.Url).SendBufferedAsync();

                Assert.AreEqual(expectedAttempts, attempts);
                Assert.AreEqual(expectedAttempts == 1 ? 503 : 200, (int)response.StatusCode);
            }, TimeSpan.FromSeconds(50)); // below MaxDelay, so waiting for the backoff fails the test
        }

        [Test]
        public void NonIdempotentOrNonReplayableRequest_PassesThroughUnchanged([Values] bool nonReplayable)
        {
            AssertAsync.Run(async () =>
            {
                var sent = new List<UHttpRequest>();
                using var client = Client(Retry(), (request, handler, context, ct) =>
                {
                    sent.Add(request);
                    return Respond(503, request, handler, context);
                });
                using var forwardOnly = new ForwardOnlyStream();
                var callerRequest = nonReplayable
                    ? client.Put(PublicApiClient.Url).WithStreamBody(forwardOnly)
                    : client.Post(PublicApiClient.Url).WithBody(new byte[] { 1 });

                using var response = await callerRequest.SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.AreEqual(1, sent.Count);
                Assert.AreSame(callerRequest, sent[0]);
            });
        }

        [Test]
        public void CancellationDuringTheBackoff_EndsTheSend()
        {
            AssertAsync.Run(async () =>
            {
                var attempts = 0;
                using var cts = new CancellationTokenSource();
                using var client = Client(
                    new AttemptRetryInterceptor(3, AttemptTimeout, Never, Never),
                    (request, handler, context, ct) =>
                    {
                        attempts++;
                        return Respond(503, request, handler, context);
                    });

                // The transport completes synchronously, so the send returns when the backoff has started.
                var send = client.Get(PublicApiClient.Url).SendBufferedAsync(cts.Token).AsTask();
                cts.Cancel();

                var cancelled = false;
                try
                {
                    (await send).Dispose();
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }

                Assert.IsTrue(cancelled);
                Assert.AreEqual(1, attempts);
            });
        }

        [Test]
        public void OneStartPerSend_ReportsTheCallersRequest_WhenTheInnerPipelineStartsTwice()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.GET, new Uri(PublicApiClient.Url));
                var recorder = new StartRecorder();
                var attempts = 0;
                var dispatch = Retry().Wrap(async (sent, handler, context, ct) =>
                {
                    attempts++;
                    handler.OnRequestStart(sent, context); // a 302 hop
                    await Respond(attempts == 1 ? 503 : 200, sent, handler, context);
                });

                await dispatch(request, recorder, new RequestContext(request), CancellationToken.None);

                Assert.AreEqual(2, attempts);
                CollectionAssert.AreEqual(new[] { request }, recorder.Started);
                CollectionAssert.AreEqual(new[] { 200 }, recorder.Statuses);
            });
        }

        [Test]
        public void ZeroBaseDelay_DoesNotOverflowTheBackoffAfterManyAttempts()
        {
            AssertAsync.Run(async () =>
            {
                const int maxAttempts = 1100; // 2^1024 is infinity, and zero times infinity is NaN
                var attempts = 0;
                using var client = Client(
                    new AttemptRetryInterceptor(maxAttempts, AttemptTimeout, TimeSpan.Zero, MaxDelay),
                    (request, handler, context, ct) =>
                    {
                        attempts++;
                        return Respond(503, request, handler, context);
                    });

                using var response = await client.Get(PublicApiClient.Url).SendBufferedAsync();

                Assert.AreEqual(maxAttempts, attempts);
            });
        }

        [Test]
        public void ClientRejectsItInsideAConcurrencyLimiter()
        {
            using var limiter = new ConcurrencyInterceptor(maxConnectionsPerHost: 1, maxTotalConnections: 1);
            var options = new UHttpClientOptions
            {
                Transport = new LambdaTransport((request, handler, context, ct) => Task.CompletedTask),
                DisposeTransport = true
            };
            options.Interceptors.Add(limiter);
            options.Interceptors.Add(Retry());

            Assert.That(() => new UHttpClient(options), Throws.ArgumentException);
        }

        [Test]
        public void Constructor_RejectsOutOfRangeArguments()
        {
            var second = TimeSpan.FromSeconds(1);
            var negative = TimeSpan.FromTicks(-1);
            Assert.Throws<ArgumentOutOfRangeException>(() => new AttemptRetryInterceptor(0, second, second, second));
            Assert.Throws<ArgumentOutOfRangeException>(() => new AttemptRetryInterceptor(1, TimeSpan.Zero, second, second));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new AttemptRetryInterceptor(1, Timeout.InfiniteTimeSpan, second, second));
            Assert.Throws<ArgumentOutOfRangeException>(() => new AttemptRetryInterceptor(1, second, negative, second));
            Assert.Throws<ArgumentOutOfRangeException>(() => new AttemptRetryInterceptor(1, second, second, negative));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new AttemptRetryInterceptor(1, second, second, TimeSpan.FromDays(30)));
        }

        [Test]
        public void OverTheRealTransport_ReplaysAStreamBodyAndReusesTheConnectionOfThe503()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new ScriptedServer(
                    "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 4\r\n\r\nbusy",
                    "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
                var options = new UHttpClientOptions { AllowCleartext = true };
                options.Interceptors.Add(new AttemptRetryInterceptor(
                    2, TimeSpan.FromMinutes(2), TimeSpan.Zero, TimeSpan.Zero));
                using var client = new UHttpClient(options);

                using var response = await client.Put(server.Url)
                    .WithStreamBody(new MemoryStream(Encoding.ASCII.GetBytes("payload")), contentLength: 7)
                    .SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("ok", response.GetBodyAsString());
                CollectionAssert.AreEqual(new[] { "payload", "payload" }, server.Bodies);
                Assert.AreEqual(1, server.Connections);
            });
        }

        private static AttemptRetryInterceptor Retry() =>
            new AttemptRetryInterceptor(3, AttemptTimeout, TimeSpan.Zero, MaxDelay);

        private static UHttpClient Client(IHttpInterceptor interceptor, DispatchFunc transport)
        {
            var options = new UHttpClientOptions
            {
                Transport = new LambdaTransport(transport),
                DisposeTransport = true
            };
            options.Interceptors.Add(interceptor);
            return new UHttpClient(options);
        }

        private static UHttpException TimedOut() =>
            new UHttpException(new UHttpError(UHttpErrorType.Timeout, "attempt timed out"));

        private static Task Respond(
            int status, UHttpRequest request, IHttpHandler handler, RequestContext context, HttpHeaders headers = null)
        {
            handler.OnRequestStart(request, context);
            return handler.OnResponseStartAsync(status, headers ?? new HttpHeaders(), new ProbeResponseBody(), context)
                .AsTask();
        }

        private sealed class StartRecorder : IHttpHandler
        {
            internal List<UHttpRequest> Started { get; } = new List<UHttpRequest>();
            internal List<int> Statuses { get; } = new List<int>();

            public void OnRequestStart(UHttpRequest request, RequestContext context) => Started.Add(request);

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                Statuses.Add(statusCode);
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context) => throw error;
        }

        private sealed class ForwardOnlyStream : MemoryStream
        {
            public override bool CanSeek => false;
        }

        /// <summary>Answers the n-th request with the n-th response; counts connections and records bodies.
        /// Requests must carry Content-Length.</summary>
        private sealed class ScriptedServer : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly string[] _responses;

            internal ScriptedServer(params string[] responses)
            {
                _responses = responses;
                _listener.Start();
                _ = ServeAsync();
            }

            internal string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/items";
            internal List<string> Bodies { get; } = new List<string>();
            internal int Connections { get; private set; }

            public void Dispose() => _listener.Stop();

            // One connection at a time: a client that opens a second one closed the first.
            private async Task ServeAsync()
            {
                try
                {
                    while (Bodies.Count < _responses.Length)
                    {
                        using var client = await _listener.AcceptTcpClientAsync();
                        Connections++;
                        var stream = client.GetStream();
                        while (Bodies.Count < _responses.Length)
                        {
                            var body = await ReadRequestBodyAsync(stream);
                            if (body == null)
                                break;
                            Bodies.Add(body);
                            var response = Encoding.ASCII.GetBytes(_responses[Bodies.Count - 1]);
                            await stream.WriteAsync(response, 0, response.Length);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException)
                {
                    // The client or the test closed the socket.
                }
            }

            private static async Task<string> ReadRequestBodyAsync(Stream stream)
            {
                var text = new StringBuilder();
                var buffer = new byte[1024];
                while (true)
                {
                    var received = text.ToString();
                    var headEnd = received.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headEnd >= 0)
                    {
                        const string lengthField = "Content-Length:";
                        var start = received.IndexOf(lengthField, StringComparison.OrdinalIgnoreCase) + lengthField.Length;
                        var end = received.IndexOf("\r\n", start, StringComparison.Ordinal);
                        var length = int.Parse(received.Substring(start, end - start).Trim());
                        if (received.Length >= headEnd + 4 + length)
                            return received.Substring(headEnd + 4, length);
                    }

                    var read = await stream.ReadAsync(buffer, 0, buffer.Length);
                    if (read == 0)
                        return null;
                    text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
            }
        }
    }
}
