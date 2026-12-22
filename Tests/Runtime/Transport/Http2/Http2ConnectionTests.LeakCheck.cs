using NUnit.Framework;

namespace TurboHTTP.Tests.Transport.Http2
{
    public partial class Http2ConnectionTests
    {
        private PoolCounters _poolCountersAtSetUp;

        // Every test of this fixture fails when it drops an undisposed UHttpStreamingResponse (#366) or leaves a
        // pooled buffer, Http2Stream or parse scratch outstanding (#894).
        [SetUp]
        public void CapturePoolCounters()
        {
            _poolCountersAtSetUp = PoolLeakCheck.Begin();
        }

        // One [TearDown] (NUnit does not order two of one class): first dispose every connection the test
        // created, on every path (#889), then compare the counters.
        [TearDown]
        public void DisposeConnectionsAndAssertNoLeak()
        {
            try
            {
                _connectionScopes.DisposeAll();
            }
            finally
            {
                if (!TestContext.CurrentContext.Test.Properties.ContainsKey(PoolLeakCheck.KnownLeakProperty))
                {
                    PoolLeakCheck.AssertNoLeakSince(_poolCountersAtSetUp);
                    // An HTTP/2 connection over a test stream abandons nothing itself, so any abandoned array is a
                    // response this test dropped.
                    PoolLeakCheck.AssertNoArrayAbandonedSince(_poolCountersAtSetUp);
                }
            }
        }
    }
}
