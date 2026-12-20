using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Retry;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Retry
{
    public class RetryInterceptorTests
    {
        [Test]
        public void SuccessOnFirstAttempt_NoRetry()
        {
            AssertAsync.Run(async () =>
            {
                var policy = CreatePolicy(maxRetries: 3);
                var middleware = new RetryInterceptor(policy);
                var transport = new MockTransport();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(1, transport.RequestCount);
                Assert.IsFalse(context.Timeline.Any(evt => evt.Name == "RetrySucceeded"));
            });
        }

        [Test]
        public void ServerError_RetriesUntilSuccess_AndRecordsRetrySucceeded()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    var status = currentCall == 1
                        ? HttpStatusCode.InternalServerError
                        : HttpStatusCode.OK;

                    return Task.FromResult(new UHttpResponse(
                        status,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 3));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);
                Assert.AreEqual(2, context.GetState<int>("RetryAttempt"));
                Assert.IsTrue(context.Timeline.Any(evt => evt.Name == "RetryScheduled"));
                Assert.IsTrue(context.Timeline.Any(evt => evt.Name == "RetrySucceeded"));
                Assert.IsFalse(context.Timeline.Any(evt => evt.Name == "RetryExhausted"));
            });
        }

        [Test]
        public void SuccessfulTerminalAttempt_DoesNotRecordRetryExhausted()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    var status = currentCall <= 2
                        ? HttpStatusCode.InternalServerError
                        : HttpStatusCode.OK;

                    return Task.FromResult(new UHttpResponse(
                        status,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 2));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/final-success"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(3, callCount);
                Assert.IsFalse(context.Timeline.Any(evt => evt.Name == "RetryExhausted"));
                Assert.IsTrue(context.Timeline.Any(evt => evt.Name == "RetrySucceeded"));
            });
        }

        [Test]
        public void RetriesExhausted_ReturnsLastResponse()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(HttpStatusCode.InternalServerError);
                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 2));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
                Assert.AreEqual(3, transport.RequestCount);
                Assert.IsTrue(context.Timeline.Any(evt => evt.Name == "RetryExhausted"));
                Assert.IsFalse(context.Timeline.Any(evt => evt.Name == "RetrySucceeded"));
            });
        }

        [Test]
        public void RetryableTerminalException_RecordsRetryExhausted()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    throw new UHttpException(
                        new UHttpError(UHttpErrorType.NetworkError, "Connection reset"));
                });

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 1));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/error"));
                var context = new RequestContext(request);

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    await pipeline.ExecuteAsync(request, context).ConfigureAwait(false);
                });

                Assert.That(ex.HttpError.Type, Is.EqualTo(UHttpErrorType.NetworkError));
                Assert.AreEqual(2, transport.RequestCount);
                Assert.IsTrue(context.Timeline.Any(evt => evt.Name == "RetryExhausted"));
            });
        }

        [Test]
        public void ClientError_NoRetry()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(HttpStatusCode.BadRequest);
                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 3));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.AreEqual(1, transport.RequestCount);
            });
        }

        [Test]
        public void PostRequest_NotRetriedByDefault()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(HttpStatusCode.InternalServerError);
                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 3));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
                Assert.AreEqual(1, transport.RequestCount);
            });
        }

        [Test]
        public void PostRequest_RetriedWhenConfigured()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    var status = currentCall == 1
                        ? HttpStatusCode.InternalServerError
                        : HttpStatusCode.OK;

                    return Task.FromResult(new UHttpResponse(
                        status,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new RetryInterceptor(CreatePolicy(
                    maxRetries: 3,
                    onlyRetryIdempotent: false));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);
            });
        }

        [Test]
        public void ReplayableFactoryBody_OnIdempotentRequest_Retries()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var payload = Encoding.UTF8.GetBytes("factory-body");
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    var status = currentCall == 1
                        ? HttpStatusCode.InternalServerError
                        : HttpStatusCode.OK;

                    return Task.FromResult(new UHttpResponse(
                        status,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 2));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.PUT, new Uri("https://test.com/factory"))
                    .WithBodyFactory(
                        _ => new ValueTask<Stream>(new MemoryStream(payload, writable: false)),
                        payload.Length);
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);
            });
        }

        [Test]
        public void NonReplayableBody_OnIdempotentRequest_IsNotRetriedOnServerError()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(HttpStatusCode.InternalServerError);
                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 3));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                using var stream = new NonSeekableStream(Encoding.UTF8.GetBytes("once"));
                var request = new UHttpRequest(HttpMethod.PUT, new Uri("https://test.com/non-replayable"))
                    .WithStreamBody(stream, contentLength: 4, leaveOpen: true);
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
                Assert.AreEqual(1, transport.RequestCount);
                Assert.IsFalse(context.Timeline.Any(evt => evt.Name == "RetryScheduled"));
            });
        }

        [Test]
        public void NonReplayableBody_RetryableException_IsNotRetried()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    Interlocked.Increment(ref callCount);
                    throw new UHttpException(
                        new UHttpError(UHttpErrorType.NetworkError, "Connection reset"));
                });

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 3));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                using var stream = new NonSeekableStream(Encoding.UTF8.GetBytes("once"));
                var request = new UHttpRequest(HttpMethod.PUT, new Uri("https://test.com/non-replayable-error"))
                    .WithStreamBody(stream, contentLength: 4, leaveOpen: true);
                var context = new RequestContext(request);

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    await pipeline.ExecuteAsync(request, context).ConfigureAwait(false);
                });

                Assert.That(ex.HttpError.Type, Is.EqualTo(UHttpErrorType.NetworkError));
                Assert.AreEqual(1, callCount);
                Assert.IsFalse(context.Timeline.Any(evt => evt.Name == "RetryScheduled"));
            });
        }

        [Test]
        public void RetryableException_Retries()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    if (currentCall == 1)
                    {
                        throw new UHttpException(
                            new UHttpError(UHttpErrorType.NetworkError, "Connection reset"));
                    }

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 3));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);
            });
        }

        [Test]
        public void Retryable5xxResponse_SelfDrainingTransport_DisposesBodyWithoutReadingBeforeRetry()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                ProbeResponseBodySource probeBody = null;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);

                    if (currentCall == 1)
                    {
                        probeBody = new ProbeResponseBodySource();
                        return handler.OnResponseStartAsync(
                                (int)HttpStatusCode.InternalServerError,
                                new HttpHeaders(),
                                probeBody,
                                ctx)
                            .AsTask();
                    }

                    return handler.OnResponseStartAsync(
                            (int)HttpStatusCode.OK,
                            new HttpHeaders(),
                            new BufferedResponseBodySource(Array.Empty<byte>(), HttpHeaders.Empty),
                            ctx)
                        .AsTask();
                });

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 1));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/drain-before-retry"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);
                Assert.NotNull(probeBody);
                // #514: the transport bounds its own drain on dispose, so the detector reads nothing.
                Assert.AreEqual(0, probeBody.DrainAsyncCount);
                Assert.AreEqual(0, probeBody.ReadAsyncCount);
                Assert.AreEqual(0, probeBody.AbortCount);
                Assert.AreEqual(1, probeBody.DisposeAsyncCount);
            });
        }

        [Test]
        public void Retryable5xxStreamingResponse_NonSelfDrainingTransport_ReadsSmallBodyBeforeRetry()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                StreamingDrainProbeBodySource probeBody = null;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);

                    if (currentCall == 1)
                    {
                        probeBody = new StreamingDrainProbeBodySource(
                            new MockResponseBodySource(
                                new[]
                                {
                                    (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes("pay"),
                                    Encoding.UTF8.GetBytes("load")
                                },
                                length: null,
                                trailers: HttpHeaders.Empty,
                                exposeBufferedData: false));

                        return handler.OnResponseStartAsync(
                                (int)HttpStatusCode.InternalServerError,
                                new HttpHeaders(),
                                probeBody,
                                ctx)
                            .AsTask();
                    }

                    return handler.OnResponseStartAsync(
                            (int)HttpStatusCode.OK,
                            new HttpHeaders(),
                            new BufferedResponseBodySource(Array.Empty<byte>(), HttpHeaders.Empty),
                            ctx)
                        .AsTask();
                }, selfDrainsResponseBody: false);

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 1));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/drain-stream-before-retry"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);
                Assert.NotNull(probeBody);
                Assert.AreEqual(3, probeBody.ReadAsyncCount);
                Assert.AreEqual(0, probeBody.AbortCount);
                Assert.AreEqual(1, probeBody.DisposeAsyncCount);
            });
        }

        [Test]
        public void Retryable5xxResponse_DiscardReadFailure_AbortsBodyBeforeRetry()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                ProbeResponseBodySource probeBody = null;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);

                    if (currentCall == 1)
                    {
                        probeBody = new ProbeResponseBodySource { ThrowOnRead = true };
                        return handler.OnResponseStartAsync(
                                (int)HttpStatusCode.InternalServerError,
                                new HttpHeaders(),
                                probeBody,
                                ctx)
                            .AsTask();
                    }

                    return handler.OnResponseStartAsync(
                            (int)HttpStatusCode.OK,
                            new HttpHeaders(),
                            new BufferedResponseBodySource(Array.Empty<byte>(), HttpHeaders.Empty),
                            ctx)
                        .AsTask();
                }, selfDrainsResponseBody: false);

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 1));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/abort-before-retry"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);
                Assert.NotNull(probeBody);
                Assert.AreEqual(1, probeBody.ReadAsyncCount);
                Assert.AreEqual(1, probeBody.AbortCount);
                Assert.AreEqual(1, probeBody.DisposeAsyncCount);
            });
        }

        [Test]
        public void RetryableException_PostRequest_RetriesWhenConfigured()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    if (currentCall == 1)
                    {
                        throw new UHttpException(
                            new UHttpError(UHttpErrorType.Timeout, "Timed out"));
                    }

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var middleware = new RetryInterceptor(CreatePolicy(
                    maxRetries: 3,
                    onlyRetryIdempotent: false));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/post-error"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);
            });
        }

        [Test]
        public void RetryableErrorAfterResponseStart_IsDeliveredWithoutRetry()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);
                    return handler.OnResponseStartAsync(
                            (int)HttpStatusCode.OK,
                            new HttpHeaders(),
                            new FaultingReadBodySource(
                                new UHttpException(
                                    new UHttpError(UHttpErrorType.NetworkError, "Connection reset"))),
                            ctx)
                        .AsTask();
                });

                var middleware = new RetryInterceptor(CreatePolicy(maxRetries: 3));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/partial"));
                var context = new RequestContext(request);

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    using var _ = await pipeline.ExecuteAsync(request, context).ConfigureAwait(false);
                });

                Assert.That(ex.HttpError.Type, Is.EqualTo(UHttpErrorType.NetworkError));
                Assert.AreEqual(1, callCount);
            });
        }

        [Test]
        public void CancellationDuringRetryDelay_PropagatesOperationCanceledException()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(HttpStatusCode.InternalServerError);
                var middleware = new RetryInterceptor(new RetryPolicy
                {
                    MaxRetries = 3,
                    InitialDelay = TimeSpan.FromMilliseconds(250),
                    UseJitter = false
                });
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/cancel"));
                var context = new RequestContext(request);

                using var cts = new CancellationTokenSource();
                cts.CancelAfter(TimeSpan.FromMilliseconds(25));

                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () =>
                {
                    await pipeline.ExecuteAsync(request, context, cts.Token).ConfigureAwait(false);
                });

                Assert.AreEqual(1, transport.RequestCount);
            });
        }

        [Test]
        public void RetryAfterHeader_OverridesConfiguredDelay()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);

                    if (currentCall == 1)
                    {
                        var headers = new HttpHeaders();
                        // HTTP-date Retry-After values are only second-precision, so schedule
                        // at least one full second ahead to keep the observed delay deterministic.
                        var retryAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 2);
                        headers.Set("Retry-After", retryAt.ToString("R"));
                        return handler.OnResponseStartAsync(
                                (int)HttpStatusCode.ServiceUnavailable,
                                headers,
                                new BufferedResponseBodySource(Array.Empty<byte>(), HttpHeaders.Empty),
                                ctx)
                            .AsTask();
                    }

                    return handler.OnResponseStartAsync(
                            (int)HttpStatusCode.OK,
                            new HttpHeaders(),
                            new BufferedResponseBodySource(Array.Empty<byte>(), HttpHeaders.Empty),
                            ctx)
                        .AsTask();
                });

                var middleware = new RetryInterceptor(new RetryPolicy
                {
                    MaxRetries = 1,
                    InitialDelay = TimeSpan.FromMilliseconds(1),
                    // Retry-After raises the delay only up to MaxDelay (#54), so MaxDelay must exceed it.
                    MaxDelay = TimeSpan.FromSeconds(10),
                    UseJitter = false
                });
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/retry-after"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);

                var retryScheduled = context.Timeline.Single(evt => evt.Name == "RetryScheduled");
                var delayMs = Convert.ToDouble(retryScheduled.Data["delayMs"]);
                Assert.That(delayMs, Is.GreaterThanOrEqualTo(1000d));
            });
        }

        [Test]
        public void RetryAttempts_ForwardOnRequestStartOnlyOnce()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);
                    return handler.OnResponseStartAsync(
                            currentCall == 1
                                ? (int)HttpStatusCode.InternalServerError
                                : (int)HttpStatusCode.OK,
                            new HttpHeaders(),
                            new BufferedResponseBodySource(Array.Empty<byte>(), HttpHeaders.Empty),
                            ctx)
                        .AsTask();
                });

                var middleware = new RetryInterceptor(new RetryPolicy
                {
                    MaxRetries = 2,
                    InitialDelay = TimeSpan.Zero,
                    UseJitter = false
                });
                var pipeline = new InterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/start-once"));
                var context = new RequestContext(request);
                var handler = new CountingHandler();

                await pipeline.Pipeline(request, handler, context, CancellationToken.None).ConfigureAwait(false);

                Assert.AreEqual(2, callCount);
                Assert.AreEqual(1, handler.RequestStartCount);
                Assert.AreEqual(1, handler.ResponseStartCount);
                Assert.AreEqual(1, handler.ResponseEndCount);
            });
        }

        [Test]
        public void StaticPolicies_ReturnIndependentInstances()
        {
            var firstDefault = RetryPolicy.Default;
            firstDefault.MaxRetries = 0;
            firstDefault.UseJitter = false;

            var secondDefault = RetryPolicy.Default;
            Assert.AreEqual(3, secondDefault.MaxRetries);
            Assert.IsTrue(secondDefault.UseJitter);

            var firstNoRetry = RetryPolicy.NoRetry;
            firstNoRetry.MaxRetries = 5;

            var secondNoRetry = RetryPolicy.NoRetry;
            Assert.AreEqual(0, secondNoRetry.MaxRetries);
        }

        [Test]
        public void RetryInterceptor_SnapshotsPolicyAtConstruction()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var policy = CreatePolicy(maxRetries: 1);
                var middleware = new RetryInterceptor(policy);
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    int currentCall = Interlocked.Increment(ref callCount);
                    var status = currentCall == 1
                        ? HttpStatusCode.InternalServerError
                        : HttpStatusCode.OK;

                    return Task.FromResult(new UHttpResponse(
                        status,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                policy.MaxRetries = 0;

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/snapshot"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, callCount);
            });
        }

        [Test]
        public void RetryPolicy_RejectsInvalidConfigurationValues()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy { BackoffMultiplier = 0d });
            Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy { BackoffMultiplier = -1d });
            Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy { MaxRetries = -1 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(-1) });
            Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy { MaxDelay = TimeSpan.Zero });
        }

        [Test]
        public void NoRetryPolicy_PassesThrough()
        {
            AssertAsync.Run(async () =>
            {
                var middleware = new RetryInterceptor(RetryPolicy.NoRetry);
                var transport = new MockTransport(HttpStatusCode.InternalServerError);
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com"));
                var context = new RequestContext(request);

                using var response = await pipeline.ExecuteAsync(request, context);

                Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
                Assert.AreEqual(1, transport.RequestCount);
            });
        }

        private static RetryPolicy CreatePolicy(
            int maxRetries,
            bool onlyRetryIdempotent = true)
        {
            return new RetryPolicy
            {
                MaxRetries = maxRetries,
                InitialDelay = TimeSpan.FromMilliseconds(1),
                OnlyRetryIdempotent = onlyRetryIdempotent,
                UseJitter = false
            };
        }

        private sealed class CallbackTransport : IHttpTransport
        {
            private readonly Func<UHttpRequest, IHttpHandler, RequestContext, CancellationToken, Task> _dispatch;

            private readonly bool _selfDrainsResponseBody;

            internal CallbackTransport(
                Func<UHttpRequest, IHttpHandler, RequestContext, CancellationToken, Task> dispatch,
                bool selfDrainsResponseBody = true)
            {
                _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
                _selfDrainsResponseBody = selfDrainsResponseBody;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                if (_selfDrainsResponseBody)
                    context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);
                return _dispatch(request, handler, context, cancellationToken);
            }

            public ValueTask<UHttpResponse> SendAsync(
                UHttpRequest request,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public void Dispose()
            {
            }
        }

        private sealed class CountingHandler : IHttpHandler
        {
            public int RequestStartCount { get; private set; }
            public int ResponseStartCount { get; private set; }
            public int ResponseEndCount { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                RequestStartCount++;
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                ResponseStartCount++;
                ResponseEndCount++;
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Assert.Fail($"Unexpected error delivered: {error}");
            }
        }

        private sealed class ProbeResponseBodySource : IResponseBodySource
        {
            public bool ThrowOnRead { get; set; }

            public int DrainAsyncCount { get; private set; }

            public int ReadAsyncCount { get; private set; }

            public int AbortCount { get; private set; }

            public int DisposeAsyncCount { get; private set; }

            public long? Length => null;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                ReadAsyncCount++;
                ct.ThrowIfCancellationRequested();

                if (ThrowOnRead)
                    throw new IOException("read failed");

                return new ValueTask<int>(0);
            }

            public ValueTask DrainAsync(CancellationToken ct)
            {
                DrainAsyncCount++;
                return default;
            }

            public void Abort()
            {
                AbortCount++;
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                return new ValueTask<HttpHeaders>(HttpHeaders.Empty);
            }

            public ValueTask DisposeAsync()
            {
                DisposeAsyncCount++;
                return default;
            }
        }

        private sealed class StreamingDrainProbeBodySource : IResponseBodySource
        {
            private readonly MockResponseBodySource _inner;

            internal StreamingDrainProbeBodySource(MockResponseBodySource inner)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            }

            public int ReadAsyncCount { get; private set; }
            public int AbortCount { get; private set; }
            public int DisposeAsyncCount { get; private set; }

            public long? Length => _inner.Length;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                return _inner.TryGetBufferedData(out data);
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                return _inner.TryDetachBufferedBody(out body);
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                ReadAsyncCount++;
                return _inner.ReadAsync(destination, ct);
            }

            public async ValueTask DrainAsync(CancellationToken ct)
            {
                byte[] buffer = new byte[4];
                while (await ReadAsync(buffer, ct).ConfigureAwait(false) != 0)
                {
                }
            }

            public void Abort()
            {
                AbortCount++;
                _inner.Abort();
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                return _inner.GetTrailersAsync(ct);
            }

            public ValueTask DisposeAsync()
            {
                DisposeAsyncCount++;
                return _inner.DisposeAsync();
            }
        }

        private sealed class FaultingReadBodySource : IResponseBodySource
        {
            private readonly Exception _readError;

            public FaultingReadBodySource(Exception readError)
            {
                _readError = readError ?? throw new ArgumentNullException(nameof(readError));
            }

            public long? Length => null;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                throw _readError;
            }

            public ValueTask DrainAsync(CancellationToken ct)
            {
                return default;
            }

            public void Abort()
            {
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                return new ValueTask<HttpHeaders>(HttpHeaders.Empty);
            }

            public ValueTask DisposeAsync()
            {
                return default;
            }
        }

        private sealed class NonSeekableStream : MemoryStream
        {
            public NonSeekableStream(byte[] buffer)
                : base(buffer, writable: false)
            {
            }

            public override bool CanSeek => false;
        }
    }
}
