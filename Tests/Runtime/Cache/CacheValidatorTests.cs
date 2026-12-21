using System;
using System.Linq;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// #1631: a stored Last-Modified is a validator only when it is an HTTP-date (RFC 9110 sections 5.6.7 and 13.1.3),
    /// so an entry with no ETag and any other Last-Modified has nothing to revalidate with (RFC 9111 section 4.3.1).
    /// </summary>
    [TestFixture]
    public class CacheValidatorTests
    {
        private const string Imf = "Mon, 01 Dec 2025 00:00:00 GMT";
        private const string Rfc850 = "Monday, 01-Dec-25 00:00:00 GMT";
        private const string Asctime = "Mon Dec  1 00:00:00 2025";

        [TestCase(null, null, false)]
        [TestCase("", "", false)]
        [TestCase(null, "not a date", false)]
        [TestCase(null, "2025-12-01T00:00:00Z", false)]
        [TestCase(null, Imf, true)]
        [TestCase(null, Rfc850, true)]
        [TestCase(null, Asctime, true)]
        [TestCase("\"v1\"", null, true)]
        [TestCase("\"v1\"", "not a date", true)]
        public void CacheEntry_CanRevalidate_NeedsAnETagOrAnHttpDate(string eTag, string lastModified, bool expected)
        {
            var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var entry = new CacheEntry(
                key: "k",
                statusCode: HttpStatusCode.OK,
                headers: new HttpHeaders(),
                body: Encoding.UTF8.GetBytes("payload"),
                cachedAtUtc: now.AddSeconds(-20),
                expiresAtUtc: now.AddSeconds(-10),
                eTag: eTag,
                lastModified: lastModified,
                responseUrl: new Uri("https://cache.test/k"),
                varyHeaders: null,
                varyKey: null,
                staleWhileRevalidate: TimeSpan.FromSeconds(60),
                mustRevalidate: false,
                trailers: null);

            Assert.AreEqual(expected, entry.CanRevalidate());
            Assert.AreEqual(expected, entry.IsStaleWhileRevalidate(now), "Inside the stale-while-revalidate window.");
        }

        [TestCase("not a date", "max-age=10")]
        [TestCase("2025-12-01T00:00:00Z", "max-age=10")]
        [TestCase("not a date", "max-age=10, stale-while-revalidate=600")]
        [TestCase("2025-12-01T00:00:00Z", "max-age=10, stale-while-revalidate=600")]
        public void StaleEntry_LastModifiedIsNotAnHttpDate_IsAMiss(string lastModified, string cacheControl)
        {
            AssertAsync.Run(async () =>
            {
                using var storage = new MemoryCacheStorage();
                var fixture = CreateFixture(new CachePolicy { Storage = storage }, lastModified, cacheControl);
                using var cache = fixture.Cache;
                using (var first = (await fixture.SendAsync()).Response)
                    Assert.AreEqual(1, await storage.GetCountAsync(), "The fresh response was not stored.");

                Advance(fixture, TimeSpan.FromSeconds(20));
                var (response, context) = await fixture.SendAsync();
                using (response)
                {
                    Assert.IsTrue(HasEvent(context, "CacheMiss"));
                    Assert.IsFalse(HasEvent(context, "CacheHit"), "The stale entry was reused.");
                    Assert.IsFalse(HasEvent(context, "CacheRevalidate"), "The entry was revalidated without a validator.");
                    Assert.AreEqual(2, fixture.OriginCalls);
                }
            });
        }

        [TestCase(Imf)]
        [TestCase(Rfc850)]
        [TestCase(Asctime)]
        public void StaleEntry_LastModifiedIsAnHttpDate_IsRevalidated(string lastModified)
        {
            AssertAsync.Run(async () =>
            {
                using var storage = new MemoryCacheStorage();
                var fixture = CreateFixture(new CachePolicy { Storage = storage }, lastModified, "max-age=10");
                using var cache = fixture.Cache;
                using (var first = (await fixture.SendAsync()).Response)
                    Assert.AreEqual(1, await storage.GetCountAsync(), "The fresh response was not stored.");

                Advance(fixture, TimeSpan.FromSeconds(20));
                var (response, context) = await fixture.SendAsync();
                using (response)
                {
                    Assert.IsTrue(HasEvent(context, "CacheRevalidate"));
                    Assert.IsFalse(HasEvent(context, "CacheMiss"));
                    Assert.AreEqual(2, fixture.OriginCalls);
                }
            });
        }

        // Without a freshness lifetime such a response could only be reused after a revalidation, which it does not
        // allow, so it is not stored.
        [TestCase("not a date", "no-cache", true, 0)]
        [TestCase("not a date", "must-revalidate", true, 0)]
        [TestCase("not a date", "public", false, 0)]
        [TestCase(Rfc850, "no-cache", true, 1)]
        [TestCase(Asctime, "must-revalidate", true, 1)]
        [TestCase(Imf, "public", false, 1)]
        public void ResponseWithoutFreshness_IsStoredOnlyWithAValidator(
            string lastModified,
            string cacheControl,
            bool doNotCacheWithoutFreshness,
            int expectedCount)
        {
            AssertAsync.Run(async () =>
            {
                using var storage = new MemoryCacheStorage();
                var policy = new CachePolicy
                {
                    Storage = storage,
                    DoNotCacheWithoutFreshness = doNotCacheWithoutFreshness
                };
                var fixture = CreateFixture(policy, lastModified, cacheControl);
                using var cache = fixture.Cache;
                using var response = (await fixture.SendAsync()).Response;

                Assert.AreEqual(expectedCount, await storage.GetCountAsync());
            });
        }

        private static ClockedCacheFixture CreateFixture(CachePolicy policy, string lastModified, string cacheControl)
        {
            return new ClockedCacheFixture(
                policy,
                () => ClockedCacheFixture.Fields("Cache-Control", cacheControl, "Last-Modified", lastModified));
        }

        private static void Advance(ClockedCacheFixture fixture, TimeSpan by)
        {
            fixture.SetWall(fixture.WallNow + by);
            fixture.AdvanceMonotonic(by);
        }

        private static bool HasEvent(RequestContext context, string name)
        {
            return context.Timeline.Any(evt => evt.Name == name);
        }
    }
}
