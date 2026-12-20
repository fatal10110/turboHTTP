using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Retry;

namespace TurboHTTP.Tests.Retry
{
    /// <summary>
    /// Retry-After and Date accept only an RFC 9110 Section 5.6.7 HTTP-date (#460), in any of its three formats.
    /// </summary>
    public class RetryAfterHttpDateFormatTests
    {
        private static readonly DateTimeOffset LocalNow = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

        [TestCase("Sat, 01 Jan 2000 00:00:07 GMT")]
        [TestCase("Saturday, 01-Jan-00 00:00:07 GMT")]
        [TestCase("Sat Jan  1 00:00:07 2000")]
        public void ParseRetryAfter_EachHttpDateFormat_IsMeasuredAgainstDate(string retryAfter)
        {
            var headers = new HttpHeaders();
            headers.Set("Date", "Sat, 01 Jan 2000 00:00:00 GMT");
            headers.Set("Retry-After", retryAfter);

            Assert.AreEqual(TimeSpan.FromSeconds(7), RetryDetectorHandler.ParseRetryAfter(headers, () => LocalNow));
        }

        [TestCase("2000-01-01T00:00:07Z")]
        [TestCase("2000-01-01 00:00:07")]
        [TestCase("01/01/2000 00:00:07")]
        [TestCase("Sat, 01 Jan 2000 00:00:07 UTC")]
        public void ParseRetryAfter_NonHttpDate_IsIgnored(string retryAfter)
        {
            var headers = new HttpHeaders();
            headers.Set("Retry-After", retryAfter);

            Assert.IsNull(RetryDetectorHandler.ParseRetryAfter(headers, () => LocalNow), retryAfter);
        }

        [Test]
        public void ParseRetryAfter_NonHttpDateDate_FallsBackToLocalClock()
        {
            var headers = new HttpHeaders();
            headers.Set("Date", "1999-12-31T23:00:00Z");
            headers.Set("Retry-After", "Sat, 01 Jan 2000 00:00:07 GMT");

            Assert.AreEqual(TimeSpan.FromSeconds(7), RetryDetectorHandler.ParseRetryAfter(headers, () => LocalNow));
        }
    }
}
