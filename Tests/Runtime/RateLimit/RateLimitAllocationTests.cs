#if NETCOREAPP
using System;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>Finding the bucket of a request and taking a free token allocates nothing (#118).</summary>
    [TestFixture]
    public sealed class RateLimitAllocationTests
    {
        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        public void FreeToken_AllocatesNothing(bool perHost, bool perRoute)
        {
            var policy = new RateLimitPolicy(
                int.MaxValue, TimeSpan.FromMinutes(1), perHost, keySelector: perRoute ? _ => "route" : (Func<UHttpRequest, string>)null);
            var store = new TokenBucketStore(policy, RateLimitClock.System);
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://a.test:8443/path"));
            using var caller = new CancellationTokenSource();

            var bytes = ThreadAllocations.PerRun(() =>
            {
                TokenBucketStore.Key.TryCreate(policy, request, out var key);
                var entry = store.Pin(key);
                var pending = entry.Bucket.AcquireAsync(TimeSpan.FromSeconds(1), caller.Token);
                store.Unpin(entry);
                if (!pending.IsCompletedSuccessfully || !pending.Result.Acquired)
                    throw new AssertionException("No token was free.");
            });

            Assert.AreEqual(0, bytes);
        }
    }
}
#endif
