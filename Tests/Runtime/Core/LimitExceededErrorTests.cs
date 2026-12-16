using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Retry;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #540: a body over <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/> is a local limit,
    /// not a network failure: it fails with the non-retryable <see cref="UHttpErrorType.LimitExceeded"/>
    /// and the retry interceptor does not download it again.
    /// </summary>
    [TestFixture]
    public class LimitExceededErrorTests
    {
        private static RetryPolicy FastPolicy()
        {
            return new RetryPolicy
            {
                MaxRetries = 3,
                InitialDelay = TimeSpan.FromMilliseconds(1),
                MaxDelay = TimeSpan.FromMilliseconds(50),
                UseJitter = false
            };
        }

        [Test]
        public void LimitExceeded_IsNotRetryable_AndIsAppendedAfterUnknown()
        {
            Assert.IsFalse(new UHttpError(UHttpErrorType.LimitExceeded, "too large").IsRetryable());
            // Appended, so the numeric values of the existing members do not change.
            Assert.AreEqual((int)UHttpErrorType.Unknown + 1, (int)UHttpErrorType.LimitExceeded);
        }

        [Test]
        public void BufferedBodyOverLimit_FailsWithLimitExceeded_AndIsNotRetried()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport((req, ctx, ct) => Task.FromResult(new UHttpResponse(
                    HttpStatusCode.OK, new HttpHeaders(), new byte[17], ctx.Elapsed, req)));
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    DisposeTransport = true,
                    DisposeInterceptors = true,
                    MaxBufferedResponseBodySize = 16,
                    Interceptors = new List<IHttpInterceptor> { new RetryInterceptor(FastPolicy()) }
                });

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    using var response = await client.Get("https://example.test/large").SendBufferedAsync();
                });

                Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type);
                Assert.IsFalse(ex.HttpError.IsRetryable());
                StringAssert.Contains("MaxBufferedResponseBodySize", ex.HttpError.Message);
                Assert.AreEqual(1, transport.RequestCount);
            });
        }

        [Test]
        public void RetryInterceptor_DoesNotRetry_LimitExceededFailure()
        {
            AssertAsync.Run(async () =>
            {
                int calls = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                        throw new UHttpException(new UHttpError(UHttpErrorType.LimitExceeded, "Response body too large"));

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), ctx.Elapsed, req));
                });
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    DisposeTransport = true,
                    DisposeInterceptors = true,
                    Interceptors = new List<IHttpInterceptor> { new RetryInterceptor(FastPolicy()) }
                });

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    using var response = await client.Get("https://example.test/limit").SendBufferedAsync();
                });

                Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type);
                Assert.AreEqual(1, transport.RequestCount);
            });
        }
    }
}
