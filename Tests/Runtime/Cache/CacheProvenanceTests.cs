using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;

namespace TurboHTTP.Tests.Cache
{
    // #489: an origin's X-Cache is never replaced, the header can be turned off, and the provenance is always in the
    // request context.
    [TestFixture]
    public class CacheProvenanceTests
    {
        [Test]
        public void OriginXCacheField_IsNotOverwritten()
        {
            Task.Run(async () =>
            {
                var fixture = new ClockedCacheFixture(
                    new CachePolicy { Storage = new MemoryCacheStorage() },
                    () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60", "X-Cache", "Hit from cdn"));
                (await fixture.SendAsync()).Response.Dispose();

                var (response, context) = await fixture.SendAsync();
                using (response)
                {
                    Assert.AreEqual(1, fixture.OriginCalls);
                    Assert.AreEqual("Hit from cdn", response.Headers.Get("X-Cache"));
                    Assert.AreEqual(1, response.Headers.GetValues("X-Cache").Count);
                    Assert.AreEqual("HIT", context.GetState<string>(CacheInterceptor.ProvenanceStateKey));
                }

                fixture.Cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void XCacheHeaderTurnedOff_ProvenanceStaysInContext()
        {
            Task.Run(async () =>
            {
                var fixture = new ClockedCacheFixture(
                    new CachePolicy { Storage = new MemoryCacheStorage(), AddXCacheHeader = false },
                    () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60"));
                var (first, firstContext) = await fixture.SendAsync();
                using (first)
                {
                    Assert.IsNull(firstContext.GetState<string>(CacheInterceptor.ProvenanceStateKey), "a network response has no cache provenance");
                }

                var (response, context) = await fixture.SendAsync();
                using (response)
                {
                    Assert.AreEqual(1, fixture.OriginCalls);
                    Assert.IsFalse(response.Headers.Contains("X-Cache"));
                    Assert.AreEqual("HIT", context.GetState<string>(CacheInterceptor.ProvenanceStateKey));
                }

                fixture.Cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void OnlyIfCachedGatewayTimeout_ReportsMiss()
        {
            Task.Run(async () =>
            {
                var fixture = new ClockedCacheFixture(
                    new CachePolicy { Storage = new MemoryCacheStorage(), AddXCacheHeader = false },
                    () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60"));

                var (response, context) = await fixture.SendAsync("/absent", "Cache-Control", "only-if-cached");
                using (response)
                {
                    Assert.AreEqual(504, (int)response.StatusCode);
                    Assert.AreEqual(0, fixture.OriginCalls);
                    Assert.IsFalse(response.Headers.Contains("X-Cache"));
                    Assert.AreEqual("MISS", context.GetState<string>(CacheInterceptor.ProvenanceStateKey));
                }

                fixture.Cache.Dispose();
            }).GetAwaiter().GetResult();
        }
    }
}
