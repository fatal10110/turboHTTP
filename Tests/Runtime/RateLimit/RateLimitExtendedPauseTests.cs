using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.RateLimit;
using TurboHTTP.Retry;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>
    /// The retry of a 429 meets a pause that the 429 of another request has extended: it waits for the end instead of
    /// being refused, within bounds (#118).
    /// </summary>
    public class RateLimitExtendedPauseTests
    {
        private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan FiveSeconds = TimeSpan.FromSeconds(5);
        private static readonly Uri HostA = new Uri("https://a.test/");
        private static readonly Uri HostB = new Uri("https://b.test/");

        // First 429 at 0 s: pause until 5 s. Second 429 at 1 s: pause until 6 s. The retries reach the limiter at 5 s.
        [TestCase(RateLimitBehavior.Reject)]
        [TestCase(RateLimitBehavior.Wait)]
        public void StaggeredRetryAfters_BothRequestsAreRetriedAndSent(RateLimitBehavior behavior)
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var start = clock.UtcNow;
                var tooMany = new[] { NewSource(), NewSource() };
                var sentAt = new List<TimeSpan>();
                var transport = new MockTransport(async (request, context, cancellationToken) =>
                {
                    int call;
                    lock (sentAt)
                    {
                        call = sentAt.Count;
                        sentAt.Add(clock.UtcNow - start);
                    }

                    if (call >= tooMany.Length)
                        return new UHttpResponse(HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), context.Elapsed, request);

                    await tooMany[call].Task.ConfigureAwait(false);
                    return TooMany(start + TimeSpan.FromSeconds(5 + call), request, context);
                });

                var policy = new RetryPolicy
                {
                    MaxRetries = 1,
                    InitialDelay = TimeSpan.Zero,
                    UseJitter = false,
                    RetryableStatusCodes = new[] { 429 }
                };
                var retryDelay = new RetryDelayInterceptor();
                var pipeline = new TestInterceptorPipeline(
                    new IHttpInterceptor[]
                    {
                        // Its clock is at the later date already, so it does not sleep; retryDelay stands for the sleep.
                        new RetryInterceptor(policy, null, () => start + TimeSpan.FromSeconds(6)),
                        retryDelay,
                        new RateLimitInterceptor(new RateLimitPolicy(behaviorWhenLimited: behavior), clock)
                    },
                    transport);

                var first = SendAsync(pipeline, HostA);
                var second = SendAsync(pipeline, HostA);
                Assert.AreEqual(2, transport.RequestCount);
                tooMany[0].SetResult(true);
                await retryDelay.NextRetryAsync().ConfigureAwait(false);
                clock.Advance(OneSecond);
                tooMany[1].SetResult(true);
                await retryDelay.NextRetryAsync().ConfigureAwait(false);
                clock.Advance(FiveSeconds - OneSecond);
                retryDelay.End();

                // A refused retry ends its request instead; the awaits at the end then report it.
                await Task.WhenAny(first, clock.NextDelayAsync()).ConfigureAwait(false);
                await Task.WhenAny(second, clock.NextDelayAsync()).ConfigureAwait(false);
                clock.Advance(OneSecond);

                using var firstResponse = await first.ConfigureAwait(false);
                using var secondResponse = await second.ConfigureAwait(false);
                Assert.AreEqual(200, (int)firstResponse.StatusCode);
                Assert.AreEqual(200, (int)secondResponse.StatusCode);
                Assert.AreEqual(4, sentAt.Count);
                Assert.AreEqual(TimeSpan.FromSeconds(6), sentAt[2]);
                Assert.AreEqual(TimeSpan.FromSeconds(6), sentAt[3]);
            });
        }

        [Test]
        public void WaitMode_RetryWaitsForThePauseBeyondMaxWaitTime()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var policy = new RateLimitPolicy(behaviorWhenLimited: RateLimitBehavior.Wait, maxWaitTime: OneSecond);
                var pipeline = PausingPipeline(policy, clock);
                var request = new UHttpRequest(HttpMethod.GET, HostA);
                var context = new RequestContext(request);
                (await pipeline.ExecuteAsync(request, context).ConfigureAwait(false)).Dispose();

                var retry = pipeline.ExecuteAsync(request, context);
                Assert.IsFalse(retry.IsCompleted);
                clock.Advance(FiveSeconds);
                (await retry.ConfigureAwait(false)).Dispose();
            });
        }

        [Test]
        public void PauseLongerThanTheRequestTimeout_RefusesTheRetryAtOnce()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var pipeline = PausingPipeline(new RateLimitPolicy(), clock);
                var request = new UHttpRequest(HttpMethod.GET, HostA).WithTimeout(FiveSeconds - TimeSpan.FromTicks(1));
                var context = new RequestContext(request);
                (await pipeline.ExecuteAsync(request, context).ConfigureAwait(false)).Dispose();

                var error = await RateLimitPolicyTests.CatchAsync(() => pipeline.ExecuteAsync(request, context))
                    .ConfigureAwait(false);
                Assert.AreEqual(FiveSeconds, error.RetryAfter);
                Assert.AreEqual(0, clock.Delays.Length);
            });
        }

        // A redirect hop shares the context of the request that got the 429, but it is a first attempt on its host.
        [Test]
        public void PauseOfAnotherBucket_StillRefusesAtOnce()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var pipeline = PausingPipeline(new RateLimitPolicy(), clock);
                (await SendAsync(pipeline, HostB).ConfigureAwait(false)).Dispose();
                var request = new UHttpRequest(HttpMethod.GET, HostA);
                var context = new RequestContext(request);
                (await pipeline.ExecuteAsync(request, context).ConfigureAwait(false)).Dispose();

                var hop = new UHttpRequest(HttpMethod.GET, HostB);
                await RateLimitPolicyTests.CatchAsync(() => pipeline.ExecuteAsync(hop, context)).ConfigureAwait(false);
                Assert.AreEqual(0, clock.Delays.Length);
            });
        }

        // Every answer is a 429 that pauses its bucket for five seconds.
        private static TestInterceptorPipeline PausingPipeline(RateLimitPolicy policy, RateLimitTestClock clock)
        {
            var transport = new MockTransport((request, context, cancellationToken) =>
                Task.FromResult(TooMany(clock.UtcNow + FiveSeconds, request, context)));
            return new TestInterceptorPipeline(new IHttpInterceptor[] { new RateLimitInterceptor(policy, clock) }, transport);
        }

        private static async Task<UHttpResponse> SendAsync(TestInterceptorPipeline pipeline, Uri uri)
        {
            var request = new UHttpRequest(HttpMethod.GET, uri);
            return await pipeline.ExecuteAsync(request, new RequestContext(request)).ConfigureAwait(false);
        }

        private static TaskCompletionSource<bool> NewSource() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private static UHttpResponse TooMany(DateTimeOffset retryAt, UHttpRequest request, RequestContext context)
        {
            var headers = new HttpHeaders();
            headers.Add("Retry-After", retryAt.UtcDateTime.ToString("r"));
            return new UHttpResponse((HttpStatusCode)429, headers, Array.Empty<byte>(), context.Elapsed, request);
        }

        /// <summary>Holds every retry until the test ends the delay.</summary>
        private sealed class RetryDelayInterceptor : IHttpInterceptor
        {
            private readonly SemaphoreSlim _reached = new SemaphoreSlim(0);

            private readonly TaskCompletionSource<bool> _end =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task NextRetryAsync() => _reached.WaitAsync();

            internal void End() => _end.SetResult(true);

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return async (request, handler, context, cancellationToken) =>
                {
                    if (context.GetState("RetryAttempt", 1) > 1)
                    {
                        _reached.Release();
                        await _end.Task.ConfigureAwait(false);
                    }

                    await next(request, handler, context, cancellationToken).ConfigureAwait(false);
                };
            }
        }
    }
}
