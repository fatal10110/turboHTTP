using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// The redirect interceptor's own total-timeout budget check. The end-to-end redirect test now ends on the
    /// mock transport's request deadline (#1074), so this branch is covered directly.
    /// </summary>
    [TestFixture]
    public class RedirectTimeoutBudgetTests
    {
        [Test]
        public void ExhaustedBudget_ThrowsTimeoutWithBudgetMessage()
        {
            using var request = new UHttpRequest(
                HttpMethod.GET,
                new Uri("https://example.test/next"),
                timeout: TimeSpan.FromSeconds(30));
            var context = new RequestContext(request);

            var ex = Assert.Throws<UHttpException>(() =>
                RedirectInterceptor.ApplyTotalRedirectTimeoutBudget(request, context, TimeSpan.Zero));

            Assert.AreEqual(UHttpErrorType.Timeout, ex.HttpError.Type);
            StringAssert.Contains("Redirect chain exceeded total timeout budget", ex.HttpError.Message);
        }

        [Test]
        public void RemainingBudgetBelowHopTimeout_LowersHopTimeout()
        {
            var hopTimeout = TimeSpan.FromHours(1);
            var budget = TimeSpan.FromMinutes(30);
            using var request = new UHttpRequest(
                HttpMethod.GET,
                new Uri("https://example.test/next"),
                timeout: hopTimeout);
            var context = new RequestContext(request);

            var result = RedirectInterceptor.ApplyTotalRedirectTimeoutBudget(request, context, budget);

            Assert.AreSame(request, result);
            Assert.That(result.Timeout, Is.LessThanOrEqualTo(budget));
            Assert.That(result.Timeout, Is.GreaterThan(TimeSpan.Zero));
            Assert.That(result.Timeout, Is.LessThan(hopTimeout));
        }

        [Test]
        public void RemainingBudgetAboveHopTimeout_KeepsHopTimeout()
        {
            var hopTimeout = TimeSpan.FromSeconds(5);
            using var request = new UHttpRequest(
                HttpMethod.GET,
                new Uri("https://example.test/next"),
                timeout: hopTimeout);
            var context = new RequestContext(request);

            var result = RedirectInterceptor.ApplyTotalRedirectTimeoutBudget(request, context, TimeSpan.FromHours(1));

            Assert.AreEqual(hopTimeout, result.Timeout);
        }

        [Test]
        public void InfiniteBudget_KeepsInfiniteHopTimeout()
        {
            // #1420: Timeout.InfiniteTimeSpan is -1 ms; treated as a budget, "remaining" was always
            // negative and the first hop failed with a Timeout error.
            using var request = new UHttpRequest(
                HttpMethod.GET,
                new Uri("https://example.test/next"),
                timeout: Timeout.InfiniteTimeSpan);
            var context = new RequestContext(request);

            var result = RedirectInterceptor.ApplyTotalRedirectTimeoutBudget(request, context, Timeout.InfiniteTimeSpan);

            Assert.AreSame(request, result);
            Assert.AreEqual(Timeout.InfiniteTimeSpan, result.Timeout);
        }

        [Test]
        public void InfiniteHopTimeoutWithFiniteBudget_TakesRemainingBudget()
        {
            using var request = new UHttpRequest(
                HttpMethod.GET,
                new Uri("https://example.test/next"),
                timeout: Timeout.InfiniteTimeSpan);
            var context = new RequestContext(request);

            var result = RedirectInterceptor.ApplyTotalRedirectTimeoutBudget(request, context, TimeSpan.FromHours(1));

            Assert.That(result.Timeout, Is.GreaterThan(TimeSpan.Zero));
            Assert.That(result.Timeout, Is.LessThanOrEqualTo(TimeSpan.FromHours(1)));
        }

        [Test]
        public void InfiniteRequestTimeout_FollowsRedirectWithInfiniteHopTimeout()
        {
            AssertAsync.Run(async () =>
            {
                var hopTimeouts = new List<TimeSpan>();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    hopTimeouts.Add(req.Timeout);
                    if (req.Uri.AbsolutePath == "/start")
                    {
                        var headers = new HttpHeaders();
                        headers.Set("Location", "https://example.test/final");
                        return Task.FromResult(new UHttpResponse(
                            HttpStatusCode.Found, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                    }

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), ctx.Elapsed, req));
                });

                // EnforceRedirectTotalTimeout is on by default.
                var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { new RedirectInterceptor() }, transport);
                using var request = new UHttpRequest(
                    HttpMethod.GET,
                    new Uri("https://example.test/start"),
                    timeout: Timeout.InfiniteTimeSpan);

                using (var response = await pipeline.ExecuteAsync(request, new RequestContext(request)))
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                CollectionAssert.AreEqual(new[] { Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan }, hopTimeouts);
            });
        }
    }
}
