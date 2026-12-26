using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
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
    /// A 429 with <c>Retry-After</c> (RFC 9110 section 10.2.3, RFC 6585 section 4) pauses the bucket, alone and
    /// together with <see cref="RetryInterceptor"/> (#118).
    /// </summary>
    public class RateLimitRetryAfterTests
    {
        private static readonly TimeSpan FiveSeconds = TimeSpan.FromSeconds(5);

        // The test clock starts at 2000-01-01 00:00:00 UTC.
        private const string InFiveSeconds = "Sat, 01 Jan 2000 00:00:05 GMT";

        [Test]
        public void Seconds_PauseTheBucketOfThatHost_AndTheResponseIsUnchanged()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var transport = Answer(TooMany("5"), Ok(), Ok());
                var pipeline = Pipeline(transport, new RateLimitInterceptor(new RateLimitPolicy(), clock));

                using (var response = await SendAsync(pipeline).ConfigureAwait(false))
                {
                    Assert.AreEqual(429, (int)response.StatusCode);
                    Assert.AreEqual("5", response.Headers.Get("Retry-After"));
                    Assert.AreEqual("slow down", response.GetBodyAsString());
                }

                var error = await RateLimitPolicyTests.CatchAsync(() => SendAsync(pipeline)).ConfigureAwait(false);
                Assert.AreEqual(FiveSeconds, error.RetryAfter);
                (await SendAsync(pipeline, "https://b.test/").ConfigureAwait(false)).Dispose();

                clock.Advance(FiveSeconds);
                (await SendAsync(pipeline).ConfigureAwait(false)).Dispose();
                Assert.AreEqual(3, transport.RequestCount);
            });
        }

        [TestCase("86400")]
        [TestCase("99999999999999999999999999")]
        [TestCase("Sun, 01 Jan 2040 00:00:00 GMT")]
        public void LongRetryAfter_PausesAtMostMaxRetryAfterPause(string retryAfter)
        {
            AssertAsync.Run(async () =>
            {
                var policy = new RateLimitPolicy(maxRetryAfterPause: TimeSpan.FromSeconds(20));
                Assert.AreEqual(TimeSpan.FromSeconds(20), await PauseAfterAsync(policy, TooMany(retryAfter)).ConfigureAwait(false));
            });
        }

        [Test]
        public void ResponsesThatPauseNothing()
        {
            AssertAsync.Run(async () =>
            {
                var policy = new RateLimitPolicy();
                Assert.IsNull(await PauseAfterAsync(policy, TooMany(null)).ConfigureAwait(false));
                Assert.IsNull(await PauseAfterAsync(policy, TooMany("0")).ConfigureAwait(false));
                Assert.IsNull(await PauseAfterAsync(policy, TooMany("-5")).ConfigureAwait(false));
                Assert.IsNull(await PauseAfterAsync(policy, TooMany("soon")).ConfigureAwait(false));
                Assert.IsNull(await PauseAfterAsync(policy, TooMany("Fri, 31 Dec 1999 23:59:59 GMT")).ConfigureAwait(false));
                Assert.IsNull(await PauseAfterAsync(policy, new Reply(503, ("Retry-After", "5"))).ConfigureAwait(false));

                var ignore = new RateLimitPolicy(maxRetryAfterPause: TimeSpan.Zero);
                Assert.IsNull(await PauseAfterAsync(ignore, TooMany("5")).ConfigureAwait(false));
            });
        }

        [Test]
        public void ResponseToAnEvictedBucket_StillPausesItsHost()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var policy = new RateLimitPolicy(10, TimeSpan.FromSeconds(10));
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var transport = new MockTransport(async (request, context, cancellationToken) =>
                {
                    if (request.Uri.Host != "a.test")
                        return Ok().ToResponse(request, context);
                    await release.Task.ConfigureAwait(false);
                    return TooMany("5").ToResponse(request, context);
                });
                var pipeline = Pipeline(transport, new RateLimitInterceptor(policy, clock, maxTrackedBuckets: 1));

                var slow = SendAsync(pipeline);
                clock.Advance(TimeSpan.FromSeconds(10)); // a.test's bucket is full again ...
                (await SendAsync(pipeline, "https://b.test/").ConfigureAwait(false)).Dispose(); // ... and evicted.
                release.SetResult(true);
                (await slow.ConfigureAwait(false)).Dispose();

                var error = await RateLimitPolicyTests.CatchAsync(() => SendAsync(pipeline)).ConfigureAwait(false);
                Assert.AreEqual(FiveSeconds, error.RetryAfter);
            });
        }

        // RetryInterceptor sleeps for the Retry-After of the 429 the limiter saw a moment before. Its timer may fire a
        // little early; the retry must be sent all the same, and not before the pause is over.
        [TestCase(RateLimitBehavior.Reject, 0)]
        [TestCase(RateLimitBehavior.Reject, 17)]
        [TestCase(RateLimitBehavior.Wait, 0)]
        [TestCase(RateLimitBehavior.Wait, 17)]
        public void RetryAfterTheSameHeader_IsSentWhenThePauseEnds(RateLimitBehavior behavior, int earlyMs)
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var early = TimeSpan.FromMilliseconds(earlyMs);
                var sentAt = new List<long>();
                var transport = Answer(() => sentAt.Add(clock.Ticks), TooMany(InFiveSeconds), Ok());
                var limiter = new RateLimitInterceptor(new RateLimitPolicy(behaviorWhenLimited: behavior), clock);
                var pipeline = Pipeline(transport, Retry(clock, () => clock.Advance(FiveSeconds - early)), limiter);

                var sending = SendAsync(pipeline);
                if (earlyMs > 0)
                {
                    // A refused retry ends the request instead; the await below then reports it.
                    await Task.WhenAny(sending, clock.NextDelayAsync()).ConfigureAwait(false);
                    clock.Advance(early);
                }

                using var response = await sending.ConfigureAwait(false);
                Assert.AreEqual(200, (int)response.StatusCode);
                Assert.AreEqual(2, sentAt.Count);
                Assert.AreEqual(FiveSeconds.Ticks, sentAt[1] - sentAt[0]);
            });
        }

        [Test]
        public void RetryThatFindsNoToken_IsRefusedAndNotRetriedAgain()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var transport = Answer(TooMany(InFiveSeconds), Ok());
                var limiter = new RateLimitInterceptor(new RateLimitPolicy(1, TimeSpan.FromSeconds(60)), clock);
                var pipeline = Pipeline(transport, Retry(clock, () => clock.Advance(FiveSeconds)), limiter);

                var error = await RateLimitPolicyTests.CatchAsync(() => SendAsync(pipeline)).ConfigureAwait(false);

                Assert.AreEqual(TimeSpan.FromSeconds(55), error.RetryAfter);
                Assert.AreEqual(1, transport.RequestCount);
            });
        }

        [Test]
        public void EveryAttempt_SpendsAToken()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var transport = Answer(new Reply(503), new Reply(503), Ok());
                var limiter = new RateLimitInterceptor(new RateLimitPolicy(3, TimeSpan.FromMinutes(1)), clock);
                var pipeline = Pipeline(transport, Retry(clock, () => { }), limiter);

                (await SendAsync(pipeline).ConfigureAwait(false)).Dispose();

                Assert.AreEqual(3, transport.RequestCount);
                await RateLimitPolicyTests.CatchAsync(() => SendAsync(pipeline)).ConfigureAwait(false);
            });
        }

        // Both modules parse the field on their own; a difference would let a retry meet a pause it did not wait for.
        [Test]
        public void ParsesLikeTheRetryModule()
        {
            var fields = new[]
            {
                null, "", " ", "0", "5", "007", "+5", "-5", "5.5", "5 ", "922337203685", "922337203686",
                "99999999999999999999999999", InFiveSeconds, "Saturday, 01-Jan-00 00:00:05 GMT",
                "Sat Jan  1 00:00:05 2000", "Fri, 31 Dec 1999 23:59:59 GMT", "2000-01-01", "soon"
            };
            var dates = new[] { null, "Sat, 01 Jan 2000 00:00:02 GMT", "not a date" };
            var clock = new RateLimitTestClock();

            foreach (var field in fields)
            {
                foreach (var date in dates)
                {
                    var headers = new HttpHeaders();
                    if (field != null)
                        headers.Add("Retry-After", field);
                    if (date != null)
                        headers.Add("Date", date);

                    Assert.AreEqual(
                        RetryDetectorHandler.ParseRetryAfter(headers, () => clock.UtcNow),
                        RetryAfterField.Parse(headers, clock),
                        "Retry-After: " + field + ", Date: " + date);
                }
            }

            var several = new HttpHeaders();
            several.Add("Retry-After", "soon");
            several.Add("Retry-After", "7");
            several.Add("Retry-After", "9");
            Assert.AreEqual(TimeSpan.FromSeconds(7), RetryAfterField.Parse(several, clock));
        }

        // The hint of the refusal that follows the reply, or null when the next request is sent.
        private static async Task<TimeSpan?> PauseAfterAsync(RateLimitPolicy policy, Reply reply)
        {
            var pipeline = Pipeline(Answer(reply, Ok()), new RateLimitInterceptor(policy, new RateLimitTestClock()));
            (await SendAsync(pipeline).ConfigureAwait(false)).Dispose();
            try
            {
                (await SendAsync(pipeline).ConfigureAwait(false)).Dispose();
                return null;
            }
            catch (RateLimitExceededException ex)
            {
                return ex.RetryAfter;
            }
        }

        // Its own wall clock is 1 ms before the date in the response, so its real delay is that short. onDelay runs right
        // before the delay and moves the limiter's clock by what the delay stands for.
        private static RetryInterceptor Retry(RateLimitTestClock clock, Action onDelay)
        {
            var policy = new RetryPolicy
            {
                MaxRetries = 3,
                InitialDelay = TimeSpan.Zero,
                MaxDelay = TimeSpan.FromSeconds(30),
                UseJitter = false,
                RetryableStatusCodes = new[] { 429, 503 }
            };
            var utcNow = clock.UtcNow + FiveSeconds - TimeSpan.FromMilliseconds(1);
            return new RetryInterceptor(policy, _ => onDelay(), () => utcNow);
        }

        private static TestInterceptorPipeline Pipeline(IHttpTransport transport, params IHttpInterceptor[] interceptors)
        {
            return new TestInterceptorPipeline(interceptors, transport);
        }

        private static async Task<UHttpResponse> SendAsync(TestInterceptorPipeline pipeline, string uri = "https://a.test/")
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri(uri));
            return await pipeline.ExecuteAsync(request, new RequestContext(request)).ConfigureAwait(false);
        }

        private static Reply Ok() => new Reply(200);

        private static Reply TooMany(string retryAfter)
        {
            return retryAfter == null ? new Reply(429) : new Reply(429, ("Retry-After", retryAfter));
        }

        private static MockTransport Answer(params Reply[] replies) => Answer(() => { }, replies);

        private static MockTransport Answer(Action onRequest, params Reply[] replies)
        {
            int calls = 0;
            return new MockTransport((request, context, cancellationToken) =>
            {
                onRequest();
                var reply = replies[Math.Min(Interlocked.Increment(ref calls), replies.Length) - 1];
                return Task.FromResult(reply.ToResponse(request, context));
            });
        }

        private sealed class Reply
        {
            private readonly int _status;
            private readonly (string Name, string Value)[] _headers;

            internal Reply(int status, params (string Name, string Value)[] headers)
            {
                _status = status;
                _headers = headers;
            }

            internal UHttpResponse ToResponse(UHttpRequest request, RequestContext context)
            {
                var headers = new HttpHeaders();
                foreach (var (name, value) in _headers)
                    headers.Add(name, value);
                var body = _status == 429 ? Encoding.UTF8.GetBytes("slow down") : Array.Empty<byte>();
                return new UHttpResponse((HttpStatusCode)_status, headers, body, context.Elapsed, request);
            }
        }
    }
}
