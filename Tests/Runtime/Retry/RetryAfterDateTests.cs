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
    /// An HTTP-date <c>Retry-After</c> is measured against the response's <c>Date</c>, not the local
    /// clock (RFC 9110 sections 10.2.3 and 6.6.1, issue #516).
    /// </summary>
    public class RetryAfterDateTests
    {
        private const string ServerDate = "Sat, 01 Jan 2000 00:00:00 GMT";

        // Safety net only: the passing path never waits on it.
        private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

        private static readonly DateTimeOffset ServerTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

        [Test]
        public void RetryAfterDate_IsMeasuredAgainstResponseDate_NotSkewedLocalClock()
        {
            AssertAsync.Run(async () =>
            {
                // The local clock runs one hour ahead of the origin's.
                var delay = await ParseThroughDetectorAsync(
                    ServerTime.AddHours(1),
                    ("Date", ServerDate),
                    ("Retry-After", "Sat, 01 Jan 2000 00:00:05 GMT"));

                Assert.AreEqual(TimeSpan.FromSeconds(5), delay);
            });
        }

        [Test]
        public void RetryAfterDate_WithoutDate_UsesLocalClock()
        {
            AssertAsync.Run(async () =>
            {
                var delay = await ParseThroughDetectorAsync(
                    ServerTime,
                    ("Retry-After", "Sat, 01 Jan 2000 00:00:07 GMT"));

                Assert.AreEqual(TimeSpan.FromSeconds(7), delay);
            });
        }

        [Test]
        public void RetryAfterDate_WithInvalidDate_UsesLocalClock()
        {
            AssertAsync.Run(async () =>
            {
                var delay = await ParseThroughDetectorAsync(
                    ServerTime,
                    ("Date", "not a date"),
                    ("Retry-After", "Sat, 01 Jan 2000 00:00:07 GMT"));

                Assert.AreEqual(TimeSpan.FromSeconds(7), delay);
            });
        }

        [Test]
        public void RetryAfterDate_WithTwoDateFields_UsesLocalClock()
        {
            AssertAsync.Run(async () =>
            {
                // Date is a singleton field (RFC 9110 section 5.3); two values are not trusted.
                var delay = await ParseThroughDetectorAsync(
                    ServerTime,
                    ("Date", "Fri, 31 Dec 1999 23:00:00 GMT"),
                    ("Date", "Fri, 31 Dec 1999 23:30:00 GMT"),
                    ("Retry-After", "Sat, 01 Jan 2000 00:00:07 GMT"));

                Assert.AreEqual(TimeSpan.FromSeconds(7), delay);
            });
        }

        [Test]
        public void RetryAfterDate_BeforeResponseDate_IsZero()
        {
            AssertAsync.Run(async () =>
            {
                // The local clock runs one hour behind; Date still wins.
                var delay = await ParseThroughDetectorAsync(
                    ServerTime.AddHours(-1),
                    ("Date", ServerDate),
                    ("Retry-After", "Fri, 31 Dec 1999 23:59:00 GMT"));

                Assert.AreEqual(TimeSpan.Zero, delay);
            });
        }

        [Test]
        public void RetryAfterDate_HourAfterResponseDate_WithLocalClockAhead_ExceedsMaxDelayAndIsNotRetried()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    int call = Interlocked.Increment(ref callCount);
                    var headers = new HttpHeaders();
                    if (call == 1)
                    {
                        headers.Add("Date", ServerDate);
                        headers.Add("Retry-After", "Sat, 01 Jan 2000 01:00:00 GMT");
                        return Task.FromResult(new UHttpResponse(
                            HttpStatusCode.ServiceUnavailable, headers, new byte[] { 0x42 }, ctx.Elapsed, req));
                    }

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                });

                // The local clock runs two hours ahead of the origin's: measured against it, the
                // Retry-After date is in the past and the request would be retried at once.
                var skewedClock = ServerTime.AddHours(2);
                var interceptor = new RetryInterceptor(
                    new RetryPolicy
                    {
                        MaxRetries = 1,
                        InitialDelay = TimeSpan.FromMilliseconds(1),
                        MaxDelay = TimeSpan.FromSeconds(30),
                        UseJitter = false
                    },
                    null,
                    () => skewedClock);
                var pipeline = new TestInterceptorPipeline(new[] { interceptor }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/retry-after-date"));
                var context = new RequestContext(request);

                using var guard = new CancellationTokenSource(HangGuard);
                using var response = await pipeline.ExecuteAsync(request, context, guard.Token);

                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.AreEqual(1, callCount);
                Assert.IsFalse(context.Timeline.Any(evt => evt.Name == "RetryScheduled"));
                var capped = context.Timeline.Single(evt => evt.Name == "RetryAfterExceedsMaxDelay");
                Assert.AreEqual(3600000d, Convert.ToDouble(capped.Data["retryAfterMs"]));
            });
        }

        private static async Task<TimeSpan?> ParseThroughDetectorAsync(
            DateTimeOffset localClock,
            params (string Name, string Value)[] fields)
        {
            var headers = new HttpHeaders();
            foreach (var field in fields)
                headers.Add(field.Name, field.Value);

            var detector = new RetryDetectorHandler(
                new NullHandler(),
                CancellationToken.None,
                TimeSpan.FromSeconds(2),
                new RetryPolicy { MaxDelay = TimeSpan.FromDays(1) },
                () => localClock);
            detector.Reset(forwardRequestStart: false);

            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/retry-after-date"));
            await detector.OnResponseStartAsync(
                (int)HttpStatusCode.ServiceUnavailable,
                headers,
                null,
                new RequestContext(request));

            Assert.IsTrue(detector.WasRetryable);
            return detector.RetryAfterDelay;
        }

        private sealed class NullHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Assert.Fail("A retryable response must not reach the caller.");
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Assert.Fail($"Unexpected error delivered: {error}");
            }
        }
    }
}
