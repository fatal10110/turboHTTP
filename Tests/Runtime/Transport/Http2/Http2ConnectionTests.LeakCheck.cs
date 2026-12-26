using System;
using System.Runtime.ExceptionServices;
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
            _poolCountersAtSetUp = PoolLeakCheck.BeginRecordingRents();
        }

        // One [TearDown] (NUnit does not order two of one class): first dispose every connection the test
        // created, on every path (#889), then compare the counters.
        [TearDown]
        public void DisposeConnectionsAndAssertNoLeak()
        {
            // Kept apart: the leak check's failure replaced this one, which may be its cause (#1719).
            ExceptionDispatchInfo disposeFailure = null;
            try
            {
                _connectionScopes.DisposeAll();
            }
            catch (Exception ex)
            {
                disposeFailure = ExceptionDispatchInfo.Capture(ex);
            }

            if (TestContext.CurrentContext.Test.Properties.ContainsKey(PoolLeakCheck.KnownLeakProperty))
            {
                PoolLeakCheck.EndRecording();
            }
            else
            {
                PoolLeakCheck.AssertNoLeakSince(_poolCountersAtSetUp, describeHolders: () =>
                    _connectionScopes.DescribeDisposed()
                    + (disposeFailure == null ? "" : "\nDispose failed: " + disposeFailure.SourceException));
                // An HTTP/2 connection over a test stream abandons nothing itself, so any abandoned array is a
                // response this test dropped.
                PoolLeakCheck.AssertNoArrayAbandonedSince(_poolCountersAtSetUp);
            }

            disposeFailure?.Throw();
        }
    }
}
