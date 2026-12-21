using System;
using System.Runtime.InteropServices;
using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    public partial class Http2ConnectionTests
    {
        // CoreCLR (the Unity-free unit job) finalizes every unreachable object in one collection. Unity's Mono and
        // IL2CPP collector scans stacks conservatively, so there a dropped response may be finalized at any time.
        private static readonly bool s_preciseGc =
#if ENABLE_IL2CPP && !UNITY_EDITOR
            false;
#else
            Type.GetType("Mono.Runtime") == null &&
            RuntimeInformation.FrameworkDescription.StartsWith(".NET ", StringComparison.Ordinal);
#endif

        private PoolCounters _poolCountersAtSetUp;
        private long _abandonedArraysAtSetUp;

        // Every test of this fixture fails when it drops an undisposed UHttpStreamingResponse (#366) or leaves a
        // pooled buffer, Http2Stream or parse scratch outstanding (#894).
        [SetUp]
        public void CapturePoolCounters()
        {
            _poolCountersAtSetUp = PoolLeakCheck.Begin();
            _abandonedArraysAtSetUp = ByteArrayPool.GetDiagnostics().AbandonCount;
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
                    AssertNoArrayLeftToTheFinalizer();
                }
            }
        }

        // A response dropped without Dispose passes the check above once its finalizer abandoned the body array, and
        // fails it where the collector still sees a stale reference (#1646, the Linux player). An HTTP/2 connection
        // over a test stream abandons nothing itself, so any abandoned array is such a response.
        private void AssertNoArrayLeftToTheFinalizer()
        {
            if (!s_preciseGc)
                return;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.AreEqual(
                _abandonedArraysAtSetUp,
                ByteArrayPool.GetDiagnostics().AbandonCount,
                "this test dropped a response with a body without Dispose; its finalizer abandoned the pooled array");
        }
    }
}
