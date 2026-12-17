using System;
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
    /// <see cref="RetryPolicy.MaxDelay"/> is clamped to the longest delay Task.Delay accepts, so no
    /// accepted policy overflows the delay computation or Task.Delay (issue #1443).
    /// </summary>
    public class RetryMaxDelayLimitTests
    {
        private static readonly TimeSpan TaskDelayLimit = TimeSpan.FromTicks(int.MaxValue * TimeSpan.TicksPerMillisecond);

        // Safety net only: the passing path never waits on it.
        private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

        [Test]
        public void MaxDelay_AboveTaskDelayLimit_IsClampedToLimit()
        {
            var policy = new RetryPolicy { MaxDelay = TimeSpan.MaxValue };
            Assert.AreEqual(TaskDelayLimit, policy.MaxDelay);

            policy.MaxDelay = TimeSpan.FromDays(30);
            Assert.AreEqual(TaskDelayLimit, policy.MaxDelay);

            policy.MaxDelay = TaskDelayLimit;
            Assert.AreEqual(TaskDelayLimit, policy.MaxDelay);

            policy.MaxDelay = TimeSpan.FromDays(24);
            Assert.AreEqual(TimeSpan.FromDays(24), policy.MaxDelay);
        }

        [Test]
        public void MaxDelay_ZeroOrNegative_IsStillRejected()
        {
            var policy = new RetryPolicy();
            Assert.Throws<ArgumentOutOfRangeException>(() => policy.MaxDelay = TimeSpan.Zero);
            Assert.Throws<ArgumentOutOfRangeException>(() => policy.MaxDelay = TimeSpan.FromMilliseconds(-1));
        }

        [Test]
        public void ComputeDelay_WithHugeMaxDelay_IsAcceptedByTaskDelay([Values(false, true)] bool useJitter)
        {
            var policy = new RetryPolicy
            {
                InitialDelay = TimeSpan.FromDays(365),
                BackoffMultiplier = 10,
                MaxDelay = TimeSpan.MaxValue,
                UseJitter = useJitter
            };

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            foreach (var retryAfter in new TimeSpan?[] { null, TimeSpan.FromDays(30), TimeSpan.MaxValue })
            {
                for (int attempt = 1; attempt <= 20; attempt++)
                {
                    var delay = policy.ComputeDelay(attempt, retryAfter);

                    Assert.That(delay, Is.LessThanOrEqualTo(TaskDelayLimit), "attempt " + attempt);
                    // Task.Delay validates the delay before it observes the cancelled token.
                    var wait = Task.Delay(delay, cancelled.Token);
                    Assert.IsTrue(wait.IsCanceled, "attempt " + attempt);
                }
            }
        }

        [Test]
        public void SaturatedRetryAfter_WithMaxDelayTimeSpanMaxValue_ReturnsResponseWithoutOverflow()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    Interlocked.Increment(ref callCount);
                    var headers = new HttpHeaders();
                    // Saturates to TimeSpan.MaxValue (#515); with an unclamped MaxDelay of
                    // TimeSpan.MaxValue it was not above the cap and overflowed ComputeDelay.
                    headers.Set("Retry-After", "99999999999999999999");
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.ServiceUnavailable, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                });

                var interceptor = new RetryInterceptor(new RetryPolicy
                {
                    MaxRetries = 2,
                    InitialDelay = TimeSpan.FromMilliseconds(1),
                    MaxDelay = TimeSpan.MaxValue,
                    UseJitter = false
                });
                var pipeline = new TestInterceptorPipeline(new[] { interceptor }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/max-delay-limit"));
                var context = new RequestContext(request);

                using var guard = new CancellationTokenSource(HangGuard);
                using var response = await pipeline.ExecuteAsync(request, context, guard.Token);

                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.AreEqual(1, callCount);
                var capped = context.Timeline.Single(evt => evt.Name == "RetryAfterExceedsMaxDelay");
                Assert.AreEqual(TaskDelayLimit.TotalMilliseconds, Convert.ToDouble(capped.Data["maxDelayMs"]));
            });
        }
    }
}
