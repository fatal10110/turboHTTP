using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;

namespace TurboHTTP.Tests.Cache
{
    // #480 removed the shared-cache s-maxage path: this private cache ignores s-maxage (RFC 9111 section 5.2.2.10),
    // valid or not, and uses max-age / Expires alone.
    [TestFixture]
    public class CachePrivateSharedMaxAgeTests
    {
        private static async Task<int> OriginCallsAfterTwoRequestsAsync(string cacheControl)
        {
            var fixture = new ClockedCacheFixture(
                new CachePolicy { Storage = new MemoryCacheStorage() },
                () => ClockedCacheFixture.Fields("Cache-Control", cacheControl));
            (await fixture.SendAsync()).Response.Dispose();
            (await fixture.SendAsync()).Response.Dispose();
            fixture.Cache.Dispose();
            return fixture.OriginCalls;
        }

        [Test]
        public void SharedMaxAgeAlone_GivesNoFreshness()
        {
            Assert.AreEqual(2, AssertAsync.Run(() => OriginCallsAfterTwoRequestsAsync("s-maxage=3600")));
        }

        [Test]
        public void SharedMaxAge_DoesNotOverrideStaleMaxAge()
        {
            Assert.AreEqual(2, AssertAsync.Run(() => OriginCallsAfterTwoRequestsAsync("max-age=0, s-maxage=3600")));
        }

        [Test]
        public void InvalidSharedMaxAge_DoesNotMakeResponseStale()
        {
            Assert.AreEqual(1, AssertAsync.Run(() => OriginCallsAfterTwoRequestsAsync("s-maxage=soon, max-age=60")));
        }
    }
}
