using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;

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
    }
}
