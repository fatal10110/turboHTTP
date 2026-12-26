using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// Slot reservation and the FIFO wait without a connection (#713; RFC 9113 Section 5.1.2). GOAWAY, drain and
    /// SETTINGS on top of it are in Http2ConnectionTests.ConnectionManagement, .ConcurrencyLimitAtAck and
    /// .AdmissionCancellation.
    /// </summary>
    [TestFixture]
    public sealed class Http2AdmissionQueueTests
    {
        private readonly object _lock = new object();
        private Host _host;
        private Http2AdmissionQueue _queue;

        [SetUp]
        public void SetUp()
        {
            _host = new Host();
            _queue = new Http2AdmissionQueue(_lock, _host);
        }

        [Test]
        public void OpenAndReservedStreams_ShareTheLimit()
        {
            _host.Open = 1;
            Assert.IsNull(Enter(limit: 3));
            Assert.IsNull(Enter(limit: 3));

            Assert.AreEqual(2, _queue.ReservedCount);
            Assert.IsNotNull(Enter(limit: 3), "one open and two reserved streams reach the limit");
            Assert.AreEqual(1, _queue.QueuedCount);
        }

        [Test]
        public void OpenedStream_TakesOverItsReservation()
        {
            Assert.IsNull(Enter(limit: 2));
            lock (_lock)
            {
                Assert.IsTrue(_queue.HasRequestsLocked);
                _host.Open++;
                _queue.EndReservationLocked();
                Assert.IsFalse(_queue.HasRequestsLocked);
                Assert.IsTrue(_queue.HasFreeSlotLocked(2));
                Assert.IsFalse(_queue.HasFreeSlotLocked(1));
            }
        }

        [Test]
        public void Waiters_AreAdmittedInOrder_OnePerFreeSlot()
        {
            AssertAsync.Run(async () =>
            {
                _host.Open = 1;
                var first = Enter(limit: 1);
                var second = Enter(limit: 1);

                Pump(accepting: true, limit: 2);

                Assert.IsTrue(await first);
                Assert.IsFalse(second.IsCompleted);
                Assert.AreEqual(1, _queue.ReservedCount);

                _host.Open = 0;
                Pump(accepting: true, limit: 2);
                Assert.IsTrue(await second);
                Assert.IsFalse(_queue.HasWaiters);
            });
        }

        [Test]
        public void FreeSlot_IsNotTakenPastAWaiter()
        {
            _host.Open = 1;
            var waiting = Enter(limit: 1);
            _host.Open = 0;

            lock (_lock)
                Assert.IsFalse(_queue.HasFreeSlotLocked(1));
            Assert.IsNotNull(Enter(limit: 1), "a later request waits behind it");
            Assert.IsFalse(waiting.IsCompleted);
        }

        [Test]
        public void LoweredLimit_AdmitsNobody()
        {
            _host.Open = 3;
            var waiting = Enter(limit: 3);

            Pump(accepting: true, limit: 1);

            Assert.IsFalse(waiting.IsCompleted);
            Assert.AreEqual(1, _queue.QueuedCount);
        }

        [Test]
        public void ConnectionThatStopsAccepting_RefusesEveryWaiter()
        {
            AssertAsync.Run(async () =>
            {
                _host.Open = 1;
                var first = Enter(limit: 1);
                var second = Enter(limit: 1);

                Pump(accepting: false, limit: 100);

                Assert.IsFalse(await first);
                Assert.IsFalse(await second);
                Assert.AreEqual(0, _queue.ReservedCount, "a refused request holds no slot");
                Assert.AreEqual(0, _queue.QueuedCount);
            });
        }

        [Test]
        public void CancelledWaiter_LeavesTheQueue_AndTheOthersKeepTheirOrder()
        {
            AssertAsync.Run(async () =>
            {
                _host.Open = 1;
                using var cts = new CancellationTokenSource();
                var cancelled = EnterQueued(cts.Token);
                var next = Enter(limit: 1);
                using (Http2AdmissionQueue.RegisterCancellation(cancelled))
                    cts.Cancel();

                Assert.IsTrue(cancelled.Value.Task.IsCanceled);
                Assert.AreEqual(1, _queue.QueuedCount);

                _host.Open = 0;
                Pump(accepting: true, limit: 1);
                Assert.IsTrue(await next);
            });
        }

        [Test]
        public void CancellationAfterAdmission_KeepsTheReservation()
        {
            AssertAsync.Run(async () =>
            {
                _host.Open = 1;
                using var cts = new CancellationTokenSource();
                var node = EnterQueued(cts.Token);
                using (Http2AdmissionQueue.RegisterCancellation(node))
                {
                    _host.Open = 0;
                    Pump(accepting: true, limit: 1);
                    cts.Cancel();
                }

                Assert.IsTrue(await node.Value.Task, "the caller owns the slot and gives it back itself");
                Assert.AreEqual(1, _queue.ReservedCount);
                Assert.AreEqual(0, _queue.QueuedCount);
            });
        }

        [Test]
        public void CancelledToken_IsNotQueued()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            _host.Open = 1;

            Assert.Throws<OperationCanceledException>(() => EnterQueued(cts.Token));
            Assert.AreEqual(0, _queue.QueuedCount);
            Assert.IsFalse(_queue.HasWaiters);
        }

        /// <summary>
        /// The handshake with a stream removal, which lowers the open count and then looks for waiters without the
        /// lock: a request must be visible as a waiter before it reads that count.
        /// </summary>
        [Test]
        public void Request_IsVisibleAsAWaiter_BeforeItReadsTheOpenStreams()
        {
            bool? visible = null;
            _host.OnRead = () => visible = _queue.HasWaiters;

            Assert.IsNull(Enter(limit: 1));

            Assert.AreEqual(true, visible);
            Assert.IsFalse(_queue.HasWaiters, "it got its slot at once");
        }

        /// <summary>The wait for a slot, or null when one was reserved at once.</summary>
        private Task<bool> Enter(int limit)
        {
            lock (_lock)
                return _queue.ReserveOrEnqueueLocked(limit, CancellationToken.None)?.Value.Task;
        }

        private LinkedListNode<Http2AdmissionQueue.Waiter> EnterQueued(CancellationToken ct)
        {
            lock (_lock)
                return _queue.ReserveOrEnqueueLocked(1, ct);
        }

        private void Pump(bool accepting, int limit)
        {
            lock (_lock)
                _queue.PumpLocked(accepting, limit);
        }

        private sealed class Host : Http2AdmissionQueue.IHost
        {
            internal int Open { get; set; }
            internal Action OnRead { get; set; }

            public int OpenStreamCount
            {
                get
                {
                    OnRead?.Invoke();
                    return Open;
                }
            }
        }
    }
}
