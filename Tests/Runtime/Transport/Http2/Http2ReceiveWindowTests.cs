using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// The connection receive window without a connection (#713; RFC 9113 Section 6.9). The frames it leads to are
    /// in Http2ConnectionWindowUpdateTests and Http2OptionsFlowControlTests.
    /// </summary>
    [TestFixture]
    public sealed class Http2ReceiveWindowTests
    {
        private const int StreamWindow = Http2Constants.DefaultInitialWindowSize;
        private const int Budget = 100000; // below 1 MiB, so it is the target too

        [TestCase(65535, 16 * 1024 * 1024, 1024 * 1024)]
        [TestCase(4 * 1024 * 1024, 16 * 1024 * 1024, 4 * 1024 * 1024)]
        [TestCase(65535, Budget, Budget)]
        [TestCase(65535, 1000, 65535)]
        public void Target_FollowsTheStreamWindow_WithinTheBudget(int streamWindow, int budget, int expected)
        {
            var window = new Http2ReceiveWindow(streamWindow, budget, new Host());

            Assert.AreEqual(expected, window.Target);
            Assert.AreEqual(budget, window.MaxBufferedBytes);
            Assert.AreEqual(Http2Constants.DefaultInitialWindowSize, window.Available, "nothing is advertised yet");
        }

        [Test]
        public void Update_IsDueBelowHalfTheTarget_AndRefillsTheWindow()
        {
            var host = new Host();
            var window = new Http2ReceiveWindow(StreamWindow, Budget, host);

            window.Debit(window.Available - Budget / 2);
            Assert.IsFalse(window.TryQueueUpdate(), "exactly half is not below half");

            window.Debit(1);
            Assert.IsTrue(window.TryQueueUpdate());
            Assert.IsFalse(window.TryQueueUpdate(), "one update per refill");

            CollectionAssert.AreEqual(new[] { Budget / 2 + 1 }, host.Increments);
            Assert.AreEqual(Budget, window.Available);
        }

        [Test]
        public void Credit_IsCountedBeforeTheFrameIsQueued()
        {
            int availableWhenQueued = 0;
            Http2ReceiveWindow window = null;
            var host = new Host { OnEnqueue = () => availableWhenQueued = window.Available };
            window = new Http2ReceiveWindow(StreamWindow, Budget, host);

            window.Debit(StreamWindow);
            Assert.IsTrue(window.TryQueueUpdate());

            Assert.AreEqual(Budget, availableWhenQueued, "the peer may use the credit once the frame is written");
        }

        [Test]
        public void BytesBufferedOverTheBudget_HoldTheCreditBack()
        {
            var host = new Host();
            var window = new Http2ReceiveWindow(StreamWindow, Budget, host);
            window.Debit(StreamWindow);
            window.OnBuffered(Budget + 1);

            Assert.IsFalse(window.TryQueueUpdate());
            Assert.AreEqual(0, window.Available);

            window.OnFreed(1);
            Assert.AreEqual(Budget, window.BufferedBytes);
            Assert.IsTrue(window.TryQueueUpdate(), "the budget itself is allowed");
            CollectionAssert.AreEqual(new[] { Budget }, host.Increments);
        }

        [Test]
        public void ClosingConnection_LeavesNothingToWrite()
        {
            var window = new Http2ReceiveWindow(StreamWindow, Budget, new Host { Closing = true });
            window.Debit(StreamWindow);

            Assert.IsFalse(window.TryQueueUpdate());
        }

        [Test]
        public void FullControlFrameQueue_ReachesTheCaller()
        {
            var window = new Http2ReceiveWindow(StreamWindow, Budget, new Host
            {
                OnEnqueue = () => throw new Http2ProtocolException(Http2ErrorCode.EnhanceYourCalm, "full")
            });
            window.Debit(StreamWindow);

            var error = Assert.Throws<Http2ProtocolException>(() => window.TryQueueUpdate());
            Assert.AreEqual(Http2ErrorCode.EnhanceYourCalm, error.ErrorCode);
        }

        private sealed class Host : Http2ReceiveWindow.IHost
        {
            internal readonly List<int> Increments = new List<int>();
            internal Action OnEnqueue { get; set; }
            internal bool Closing { get; set; }

            public bool EnqueueConnectionWindowUpdate(int increment)
            {
                OnEnqueue?.Invoke();
                if (Closing)
                    return false;

                Increments.Add(increment);
                return true;
            }
        }
    }
}
