using System;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;

namespace TurboHTTP.Tests.Cache
{
    // #1490: the request max-stale directive (RFC 9111 sections 5.2.1.2 and 4.2.4).
    public partial class CacheInterceptorTests
    {
        private static DirectiveFixture CreateMaxStaleFixture(string cacheControl = "max-age=60", CachePolicy policy = null)
        {
            return new DirectiveFixture(
                call => Respond(200, "body-" + call, "Cache-Control", cacheControl, "ETag", "\"v1\""),
                policy: policy);
        }

        private static async Task<DirectiveFixture> StoreThenAgeAsync(
            TimeSpan age,
            string cacheControl = "max-age=60",
            CachePolicy policy = null)
        {
            var fixture = CreateMaxStaleFixture(cacheControl, policy);
            using (await fixture.SendAsync("/max-stale"))
            {
            }

            await fixture.DrainAsync();
            fixture.Advance(age);
            return fixture;
        }

        [Test]
        public void MaxStale_Parse_WithAndWithoutArgument_FirstOccurrenceWins()
        {
            var unlimited = CacheInterceptor.ParseCacheControl(new[] { "max-stale" });
            Assert.IsTrue(unlimited.MaxStaleUnlimited);
            Assert.IsNull(unlimited.MaxStale);

            var limited = CacheInterceptor.ParseCacheControl(new[] { "MAX-STALE=\"30\"" });
            Assert.IsFalse(limited.MaxStaleUnlimited);
            Assert.AreEqual(TimeSpan.FromSeconds(30), limited.MaxStale);

            var first = CacheInterceptor.ParseCacheControl(new[] { "max-stale=5", "max-stale" });
            Assert.IsFalse(first.MaxStaleUnlimited);
            Assert.AreEqual(TimeSpan.FromSeconds(5), first.MaxStale);

            foreach (var invalid in new[] { "max-stale=soon", "max-stale=", "max-stale=-1" })
            {
                var parsed = CacheInterceptor.ParseCacheControl(new[] { invalid });
                Assert.IsFalse(parsed.MaxStaleUnlimited, invalid);
                Assert.IsNull(parsed.MaxStale, invalid);
            }

            var absent = CacheInterceptor.ParseCacheControl(new[] { "max-age=10" });
            Assert.IsFalse(absent.MaxStaleUnlimited);
            Assert.IsNull(absent.MaxStale);
        }

        [Test]
        public void MaxStale_WithinLimit_ServesStaleWithoutNetwork()
        {
            AssertAsync.Run(async () =>
            {
                // max-age=60, aged 70 s: 10 s stale.
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(70));

                using var response = await fixture.SendAsync("/max-stale", "Cache-Control", "max-stale=30");
                Assert.AreEqual("STALE", response.Headers.Get("X-Cache"));
                Assert.AreEqual("body-1", response.GetBodyAsString());
                Assert.AreEqual(1, fixture.Transport.RequestCount, "No network call.");
                Assert.AreEqual(0, fixture.Cache.BackgroundRevalidationCount, "No background revalidation either.");
            });
        }

        [Test]
        public void MaxStale_BeyondLimit_Validates()
        {
            AssertAsync.Run(async () =>
            {
                // max-age=60, aged 120 s: 60 s stale.
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(120));

                using var response = await fixture.SendAsync("/max-stale", "Cache-Control", "max-stale=30");
                Assert.AreNotEqual("STALE", response.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
                Assert.AreEqual("\"v1\"", fixture.LastRequest.Headers.Get("If-None-Match"), "The entry is validated.");
            });
        }

        [Test]
        public void MaxStale_WithoutArgument_AcceptsAnyStaleness()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = await StoreThenAgeAsync(TimeSpan.FromDays(30));

                using var response = await fixture.SendAsync("/max-stale", "Cache-Control", "max-stale");
                Assert.AreEqual("STALE", response.Headers.Get("X-Cache"));
                Assert.AreEqual(1, fixture.Transport.RequestCount);
            });
        }

        [TestCase("max-age=60, must-revalidate")]
        [TestCase("max-age=60, no-cache")]
        [TestCase("no-cache")]
        public void MaxStale_MustRevalidateOrNoCacheEntry_IsNeverServedStale(string cacheControl)
        {
            AssertAsync.Run(async () =>
            {
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(70), cacheControl);

                using var response = await fixture.SendAsync("/max-stale", "Cache-Control", "max-stale");
                Assert.AreNotEqual("STALE", response.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
                Assert.AreEqual("\"v1\"", fixture.LastRequest.Headers.Get("If-None-Match"));
            });
        }

        [Test]
        public void MaxStale_MustRevalidateEntry_WithOnlyIfCached_Returns504()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(70), "max-age=60, must-revalidate");

                using var response = await fixture.SendAsync("/max-stale", "Cache-Control", "only-if-cached, max-stale");
                Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
                Assert.AreEqual(1, fixture.Transport.RequestCount);
            });
        }

        [TestCase("Cache-Control", "no-cache, max-stale")]
        [TestCase("Pragma", "no-cache")]
        public void MaxStale_RequestNoCache_StillValidates(string header, string value)
        {
            AssertAsync.Run(async () =>
            {
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(70));

                using var response = header == "Pragma"
                    ? await fixture.SendAsync("/max-stale", "Cache-Control", "max-stale", header, value)
                    : await fixture.SendAsync("/max-stale", header, value);
                Assert.AreNotEqual("STALE", response.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void MaxStale_WithOnlyIfCached_ServesStaleWithinLimit_And504Beyond()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(70));

                using (var within = await fixture.SendAsync("/max-stale", "Cache-Control", "only-if-cached, max-stale=30"))
                {
                    Assert.AreEqual(HttpStatusCode.OK, within.StatusCode);
                    Assert.AreEqual("STALE", within.Headers.Get("X-Cache"));
                    Assert.AreEqual("body-1", within.GetBodyAsString());
                }

                using var beyond = await fixture.SendAsync("/max-stale", "Cache-Control", "only-if-cached, max-stale=5");
                Assert.AreEqual(HttpStatusCode.GatewayTimeout, beyond.StatusCode);
                Assert.AreEqual(1, fixture.Transport.RequestCount, "only-if-cached never contacts the network.");
            });
        }

        [TestCase("max-stale=soon")]
        [TestCase("max-stale=")]
        [TestCase("max-stale=5, max-stale")]
        public void MaxStale_InvalidOrSmallerFirstArgument_AcceptsNoMoreStaleness(string requestDirective)
        {
            AssertAsync.Run(async () =>
            {
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(70));

                using var response = await fixture.SendAsync("/max-stale", "Cache-Control", requestDirective);
                Assert.AreNotEqual("STALE", response.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void MaxStale_RequestMaxAge_StillBoundsTheAge()
        {
            AssertAsync.Run(async () =>
            {
                // Age 70 s, 10 s stale.
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(70));

                using (var accepted = await fixture.SendAsync("/max-stale", "Cache-Control", "max-age=100, max-stale=30"))
                    Assert.AreEqual("STALE", accepted.Headers.Get("X-Cache"));
                Assert.AreEqual(1, fixture.Transport.RequestCount);

                using var tooOld = await fixture.SendAsync("/max-stale", "Cache-Control", "max-age=65, max-stale=30");
                Assert.AreNotEqual("STALE", tooOld.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void MaxStale_WithMinFresh_IsNotServedStale()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(70));

                using var response = await fixture.SendAsync("/max-stale", "Cache-Control", "min-fresh=0, max-stale");
                Assert.AreNotEqual("STALE", response.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void MaxStale_WithRevalidationDisabled_StillServesStale()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = await StoreThenAgeAsync(
                    TimeSpan.FromSeconds(70),
                    policy: new CachePolicy { EnableRevalidation = false });

                using (var stale = await fixture.SendAsync("/max-stale", "Cache-Control", "max-stale=30"))
                    Assert.AreEqual("STALE", stale.Headers.Get("X-Cache"));
                Assert.AreEqual(1, fixture.Transport.RequestCount);

                using var plain = await fixture.SendAsync("/max-stale");
                Assert.AreNotEqual("STALE", plain.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount, "Without max-stale the stale entry is refetched.");
            });
        }

        [Test]
        public void MaxStale_FreshEntry_IsStillAHit()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = await StoreThenAgeAsync(TimeSpan.FromSeconds(10));

                using var response = await fixture.SendAsync("/max-stale", "Cache-Control", "max-stale=30");
                Assert.AreEqual("HIT", response.Headers.Get("X-Cache"));
                Assert.AreEqual(1, fixture.Transport.RequestCount);
            });
        }
    }
}
