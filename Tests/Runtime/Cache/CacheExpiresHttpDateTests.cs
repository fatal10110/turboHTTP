using System;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// Expires and Date accept only an RFC 9110 Section 5.6.7 HTTP-date (#460): any other value is an invalid
    /// Expires, which RFC 9111 Section 5.3 treats as already expired.
    /// </summary>
    public class CacheExpiresHttpDateTests
    {
        private static readonly DateTime NowUtc = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        private const string OriginDate = "Tue, 01 Dec 2026 12:00:00 GMT";

        [TestCase("2030-01-01")]
        [TestCase("01/02/2030")]
        [TestCase("2030-01-01T00:00:00Z")]
        [TestCase("Tue, 01 Jan 2030 00:00:00 UTC")]
        public void ResolveExpiry_NonHttpDateExpires_IsAlreadyExpired(string expires)
        {
            var expiry = Resolve(expires, OriginDate);

            Assert.IsTrue(expiry.HasValue, expires);
            Assert.Less(expiry.Value, NowUtc, "An invalid Expires MUST be treated as already expired (RFC 9111 section 5.3).");
        }

        [TestCase("Tue, 01 Dec 2026 13:00:00 GMT")]
        [TestCase("Tuesday, 01-Dec-26 13:00:00 GMT")]
        [TestCase("Tue Dec  1 13:00:00 2026")]
        public void ResolveExpiry_EachHttpDateFormat_GivesExpiresMinusDate(string expires)
        {
            var expiry = Resolve(expires, OriginDate);

            Assert.AreEqual(NowUtc.AddHours(1), expiry);
        }

        [Test]
        public void ResolveExpiry_NonHttpDateDate_FallsBackToReceiveTime()
        {
            // A Date that is not an HTTP-date is ignored, so freshness is measured from the receive time.
            var expiry = Resolve("Tue, 01 Dec 2026 13:00:00 GMT", "2026-12-01 11:00:00");

            Assert.AreEqual(NowUtc.AddHours(1), expiry);
            Assert.IsFalse(CacheInterceptor.TryParseHttpDate("2026-12-01 11:00:00", out _));
        }

        private static DateTime? Resolve(string expires, string date)
        {
            var headers = new HttpHeaders();
            headers.Set("Expires", expires);
            headers.Set("Date", date);
            var directives = CacheInterceptor.ParseCacheControl(headers.GetValues("Cache-Control"));
            return CacheInterceptor.ResolveExpiry(NowUtc, directives, headers);
        }
    }
}
