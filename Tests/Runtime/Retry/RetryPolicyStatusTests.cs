using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Retry;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Retry
{
    /// <summary>
    /// Status-based retries follow <see cref="RetryPolicy.RetryableStatusCodes"/>: 500, 502, 503 and
    /// 504 by default; 501, 505 and 511 do not change on a retry (RFC 9110 section 15.6, #513).
    /// </summary>
    public class RetryPolicyStatusTests
    {
        private static RetryPolicy CreatePolicy(int maxRetries = 3)
        {
            return new RetryPolicy
            {
                MaxRetries = maxRetries,
                InitialDelay = TimeSpan.FromMilliseconds(1),
                MaxDelay = TimeSpan.FromMilliseconds(50),
                UseJitter = false
            };
        }

        // Answers each call with the next status in the list; the last one repeats.
        private static MockTransport StatusSequence(params int[] statuses)
        {
            int calls = 0;
            return new MockTransport((req, ctx, ct) =>
            {
                int call = Interlocked.Increment(ref calls);
                var status = statuses[Math.Min(call, statuses.Length) - 1];
                return Task.FromResult(new UHttpResponse(
                    (HttpStatusCode)status, new HttpHeaders(), Array.Empty<byte>(), ctx.Elapsed, req));
            });
        }

        private static async Task<(UHttpResponse Response, RequestContext Context)> SendAsync(
            RetryPolicy policy,
            IHttpTransport transport)
        {
            var pipeline = new TestInterceptorPipeline(new[] { new RetryInterceptor(policy) }, transport);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/status"));
            var context = new RequestContext(request);
            var response = await pipeline.ExecuteAsync(request, context).ConfigureAwait(false);
            return (response, context);
        }

        [Test]
        public void Default_RetryableStatusCodes_Are500_502_503_504()
        {
            CollectionAssert.AreEqual(new[] { 500, 502, 503, 504 }, new RetryPolicy().RetryableStatusCodes);
            CollectionAssert.AreEqual(new[] { 500, 502, 503, 504 }, RetryPolicy.Default.RetryableStatusCodes);
        }

        [TestCase(501)]
        [TestCase(505)]
        [TestCase(511)]
        public void NonTransient5xx_IsReturnedAfterOneRequest(int status)
        {
            AssertAsync.Run(async () =>
            {
                var transport = StatusSequence(status, 200);

                var (response, context) = await SendAsync(CreatePolicy(), transport);
                using (response)
                {
                    Assert.AreEqual(status, (int)response.StatusCode);
                    Assert.AreEqual(1, transport.RequestCount);
                    Assert.IsFalse(context.Timeline.Any(evt => evt.Name == "RetryScheduled"));
                }
            });
        }

        [Test]
        public void NullPolicy_UsesTheDefaultSet()
        {
            AssertAsync.Run(async () =>
            {
                // RetryInterceptor(null) copies RetryPolicy.Default; a 501 is answered at once.
                var transport = StatusSequence(501, 200);
                var pipeline = new TestInterceptorPipeline(new[] { new RetryInterceptor() }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/default"));
                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.NotImplemented, response.StatusCode);
                Assert.AreEqual(1, transport.RequestCount);
            });
        }

        [TestCase(500)]
        [TestCase(502)]
        [TestCase(503)]
        [TestCase(504)]
        public void Transient5xx_IsRetried(int status)
        {
            AssertAsync.Run(async () =>
            {
                var transport = StatusSequence(status, 200);

                var (response, context) = await SendAsync(CreatePolicy(), transport);
                using (response)
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.AreEqual(2, transport.RequestCount);
                    Assert.IsTrue(context.Timeline.Any(evt => evt.Name == "RetryScheduled"));
                }
            });
        }

        [Test]
        public void TerminalAttempt_501_IsNotReportedAsRetryExhausted()
        {
            AssertAsync.Run(async () =>
            {
                var transport = StatusSequence(503, 501);

                var (response, context) = await SendAsync(CreatePolicy(maxRetries: 1), transport);
                using (response)
                {
                    Assert.AreEqual(HttpStatusCode.NotImplemented, response.StatusCode);
                    Assert.AreEqual(2, transport.RequestCount);
                    Assert.IsFalse(context.Timeline.Any(evt => evt.Name == "RetryExhausted"));
                }
            });
        }

        [Test]
        public void TerminalAttempt_503_IsReportedAsRetryExhausted()
        {
            AssertAsync.Run(async () =>
            {
                var transport = StatusSequence(503);

                var (response, context) = await SendAsync(CreatePolicy(maxRetries: 1), transport);
                using (response)
                {
                    Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                    Assert.AreEqual(2, transport.RequestCount);
                    Assert.IsTrue(context.Timeline.Any(evt => evt.Name == "RetryExhausted"));
                }
            });
        }

        [Test]
        public void CustomSet_RetriesOnlyListedStatuses()
        {
            AssertAsync.Run(async () =>
            {
                var policy = CreatePolicy();
                policy.RetryableStatusCodes = new[] { 501 };

                var retried = StatusSequence(501, 200);
                var (first, _) = await SendAsync(policy, retried);
                using (first)
                {
                    Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
                    Assert.AreEqual(2, retried.RequestCount);
                }

                var notRetried = StatusSequence(503, 200);
                var (second, _) = await SendAsync(policy, notRetried);
                using (second)
                {
                    Assert.AreEqual(HttpStatusCode.ServiceUnavailable, second.StatusCode);
                    Assert.AreEqual(1, notRetried.RequestCount);
                }
            });
        }

        [Test]
        public void EmptySet_DisablesStatusRetries_ButNotErrorRetries()
        {
            AssertAsync.Run(async () =>
            {
                var policy = CreatePolicy();
                policy.RetryableStatusCodes = Array.Empty<int>();

                var transport = StatusSequence(503, 200);
                var (response, _) = await SendAsync(policy, transport);
                using (response)
                {
                    Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                    Assert.AreEqual(1, transport.RequestCount);
                }

                int calls = 0;
                var failing = new MockTransport((req, ctx, ct) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                        throw new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "Connection reset"));

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), ctx.Elapsed, req));
                });
                var (recovered, _) = await SendAsync(policy, failing);
                using (recovered)
                {
                    Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
                    Assert.AreEqual(2, failing.RequestCount);
                }
            });
        }

        [TestCase(501, 1)]
        [TestCase(511, 1)]
        [TestCase(502, 2)]
        public void HttpErrorWithStatus_FollowsTheStatusSet(int status, int expectedRequests)
        {
            AssertAsync.Run(async () =>
            {
                // A failure that carries a status (for example a proxy's reply to CONNECT) follows the
                // same set as a response with that status.
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    throw new UHttpException(new UHttpError(
                        UHttpErrorType.HttpError, "CONNECT tunnel failed.", null, (HttpStatusCode)status));
                });

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/proxy"));
                var context = new RequestContext(request);
                var pipeline = new TestInterceptorPipeline(
                    new[] { new RetryInterceptor(CreatePolicy(maxRetries: 1)) }, transport);

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    await pipeline.ExecuteAsync(request, context).ConfigureAwait(false);
                });

                Assert.AreEqual(status, (int)ex.HttpError.StatusCode.GetValueOrDefault());
                Assert.AreEqual(expectedRequests, transport.RequestCount);
                Assert.AreEqual(expectedRequests > 1, context.Timeline.Any(evt => evt.Name == "RetryExhausted"));
            });
        }

        [Test]
        public void Setter_ValidatesRangeAndNull()
        {
            var policy = new RetryPolicy();

            Assert.Throws<ArgumentNullException>(() => policy.RetryableStatusCodes = null);
            Assert.Throws<ArgumentOutOfRangeException>(() => policy.RetryableStatusCodes = new[] { 503, 499 });
            Assert.Throws<ArgumentOutOfRangeException>(() => policy.RetryableStatusCodes = new[] { 600 });
            Assert.Throws<ArgumentOutOfRangeException>(() => policy.RetryableStatusCodes = new[] { 428 });
            Assert.Throws<ArgumentOutOfRangeException>(() => policy.RetryableStatusCodes = new[] { 404 });
            Assert.Throws<ArgumentOutOfRangeException>(() => policy.RetryableStatusCodes = new[] { 407 });

            CollectionAssert.AreEqual(new[] { 500, 502, 503, 504 }, policy.RetryableStatusCodes,
                "a rejected value leaves the set unchanged");
        }

        [Test]
        public void Setter_Accepts408And429()
        {
            // #512: 408 (RFC 9110 section 15.5.9) and 429 (RFC 6585 section 4) invite a later attempt.
            var policy = new RetryPolicy { RetryableStatusCodes = new[] { 408, 429, 503 } };

            CollectionAssert.AreEqual(new[] { 408, 429, 503 }, policy.RetryableStatusCodes);
        }

        [TestCase(408)]
        [TestCase(429)]
        public void OptedIn4xx_IsRetried_ButNotByDefault(int status)
        {
            AssertAsync.Run(async () =>
            {
                var byDefault = StatusSequence(status, 200);
                var (first, _) = await SendAsync(CreatePolicy(), byDefault);
                using (first)
                {
                    Assert.AreEqual(status, (int)first.StatusCode);
                    Assert.AreEqual(1, byDefault.RequestCount, "408 and 429 are not in the default set");
                }

                var policy = CreatePolicy();
                policy.RetryableStatusCodes = new[] { 408, 429, 500, 502, 503, 504 };
                var optedIn = StatusSequence(status, 200);
                var (second, _) = await SendAsync(policy, optedIn);
                using (second)
                {
                    Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
                    Assert.AreEqual(2, optedIn.RequestCount);
                }
            });
        }

        [Test]
        public void DefaultSet_IsTheCoreClassifierSet()
        {
            // #512: one definition; UHttpError.IsRetryable and the policy default agree code by code.
            var policy = new RetryPolicy();
            for (int code = 100; code < 600; code++)
            {
                var error = new UHttpError(UHttpErrorType.HttpError, "status", null, (HttpStatusCode)code);
                Assert.AreEqual(policy.IsRetryableStatus(code), error.IsRetryable(), "status " + code);
            }
        }

        [Test]
        public void Setter_DeduplicatesAndSnapshotsTheValues()
        {
            var source = new List<int> { 503, 599, 503 };
            var policy = new RetryPolicy { RetryableStatusCodes = source };

            source[0] = 500;
            source.Add(502);

            CollectionAssert.AreEqual(new[] { 503, 599 }, policy.RetryableStatusCodes);
            Assert.IsTrue(((ICollection<int>)policy.RetryableStatusCodes).IsReadOnly);
        }

        [Test]
        public void Interceptor_CopiesTheSet_LaterPolicyChangesHaveNoEffect()
        {
            AssertAsync.Run(async () =>
            {
                var policy = CreatePolicy();
                var interceptor = new RetryInterceptor(policy);
                policy.RetryableStatusCodes = new[] { 501 };

                var transport = StatusSequence(501, 200);
                var pipeline = new TestInterceptorPipeline(new[] { interceptor }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/copy"));
                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.NotImplemented, response.StatusCode);
                Assert.AreEqual(1, transport.RequestCount);
            });
        }
    }
}
