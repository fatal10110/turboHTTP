using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.RateLimit;
using TurboHTTP.Retry;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>Defaults and validation of <see cref="RateLimitPolicy"/>, and adding it to client options (#118).</summary>
    public class RateLimitPolicyTests
    {
        [Test]
        public void Defaults_Are60PerMinuteAndHost_Rejecting()
        {
            var policy = new RateLimitPolicy();

            Assert.AreEqual(60, policy.MaxRequests);
            Assert.AreEqual(TimeSpan.FromMinutes(1), policy.TimeWindow);
            Assert.IsTrue(policy.PerHost);
            Assert.AreEqual(RateLimitBehavior.Reject, policy.BehaviorWhenLimited);
            Assert.IsNull(policy.KeySelector);
        }

        [Test]
        public void InvalidValues_AreRejectedByTheConstructor()
        {
            var tooLong = TimeSpan.FromMilliseconds(int.MaxValue) + TimeSpan.FromTicks(1);

            AssertInvalid("maxRequests", () => new RateLimitPolicy(maxRequests: -1));
            AssertInvalid("timeWindow", () => new RateLimitPolicy(timeWindow: TimeSpan.Zero));
            AssertInvalid("timeWindow", () => new RateLimitPolicy(timeWindow: TimeSpan.FromSeconds(-1)));
            AssertInvalid("timeWindow", () => new RateLimitPolicy(timeWindow: tooLong));
            AssertInvalid("behaviorWhenLimited", () => new RateLimitPolicy(behaviorWhenLimited: (RateLimitBehavior)2));
            AssertInvalid("maxWaitTime", () => new RateLimitPolicy(maxWaitTime: TimeSpan.FromTicks(-1)));
            AssertInvalid("maxWaitTime", () => new RateLimitPolicy(maxWaitTime: tooLong));
            AssertInvalid("maxRetryAfterPause", () => new RateLimitPolicy(maxRetryAfterPause: TimeSpan.FromTicks(-1)));
            AssertInvalid("maxRetryAfterPause", () => new RateLimitPolicy(maxRetryAfterPause: tooLong));
        }

        [Test]
        public void WithRateLimit_GoesBetweenRetryAndConcurrency()
        {
            using var concurrency = new ConcurrencyInterceptor();
            var options = new UHttpClientOptions();
            options.Interceptors.Add(new RetryInterceptor());
            options.Interceptors.Add(concurrency);

            Assert.AreSame(options, options.WithRateLimit(5, TimeSpan.FromSeconds(1)));

            CollectionAssert.AreEqual(
                new[] { typeof(RetryInterceptor), typeof(RateLimitInterceptor), typeof(ConcurrencyInterceptor) },
                options.Interceptors.Select(i => i.GetType()));
        }

        [Test]
        public void WithRateLimit_WithoutConcurrency_GoesLast()
        {
            var options = new UHttpClientOptions();
            options.Interceptors.Add(new RetryInterceptor());

            options.WithRateLimit(new RateLimitPolicy());

            Assert.IsInstanceOf<RateLimitInterceptor>(options.Interceptors.Last());
        }

        [Test]
        public void Client_ThrowsTheRejection_WithItsHint()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport();
                using var client = new UHttpClient(new UHttpClientOptions { Transport = transport }
                    .WithRateLimit(1, TimeSpan.FromDays(1)));

                using (await client.Get("https://a.test/").SendBufferedAsync().ConfigureAwait(false))
                {
                }

                var error = await CatchAsync(async () =>
                    await client.Get("https://a.test/").SendBufferedAsync().ConfigureAwait(false)).ConfigureAwait(false);

                Assert.AreEqual(UHttpErrorType.LimitExceeded, error.HttpError.Type);
                Assert.IsFalse(error.HttpError.IsRetryable());
                Assert.That(error.RetryAfter, Is.GreaterThan(TimeSpan.FromHours(23)));
                Assert.AreEqual(1, transport.RequestCount);
            });
        }

        internal static async Task<RateLimitExceededException> CatchAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (RateLimitExceededException ex)
            {
                return ex;
            }

            throw new AssertionException("The request was not refused.");
        }

        private static void AssertInvalid(string parameter, Func<RateLimitPolicy> create)
        {
            var error = Assert.Throws<ArgumentOutOfRangeException>(() => create());
            Assert.AreEqual(parameter, error.ParamName);
        }
    }
}
