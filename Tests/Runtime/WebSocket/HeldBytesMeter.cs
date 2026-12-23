#if NETCOREAPP
using System;
using System.Buffers;
using System.Diagnostics.Tracing;
using System.Threading;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Bytes one thread holds at once (#1096): arrays rented from the shared pool and not returned, from the pool's own
    /// events, plus every heap byte the thread has allocated since <see cref="StartOnThisThread"/>, as if the collector
    /// never ran. An array that is not pooled therefore counts from its allocation to the end, object header included.
    /// </summary>
    /// <remarks>
    /// A disturbance only adds to the numbers: an array the pool has to allocate or drops is in both counts, and a
    /// collection adds the unused rest of the thread's allocation block to the heap counter. So one run of a
    /// deterministic section within a bound proves the bound; a test repeats the section until then.
    /// </remarks>
    internal sealed class HeldBytesMeter : EventListener
    {
        private const int BufferRented = 1;
        private const int BufferReturned = 3;
        private const int CalibrationRounds = 20;

        private int _threadId;
        private long _allocatedAtStart;
        private long _eventCost;
        private long _rentCost;
        private long _returnCost;
        private long _rented;

        /// <summary>Most bytes rented and allocated at once.</summary>
        public long Peak { get; private set; }

        /// <summary>Heap bytes allocated until <see cref="Stop"/>.</summary>
        public long Allocated { get; private set; }

        public int Rents { get; private set; }

        public void StartOnThisThread()
        {
            Volatile.Write(ref _threadId, Environment.CurrentManagedThreadId);
            if (_rentCost == 0)
                Calibrate();

            _rented = 0;
            _eventCost = 0;
            Peak = 0;
            Rents = 0;
            _allocatedAtStart = GC.GetAllocatedBytesForCurrentThread();
        }

        /// <summary>Takes a sample; the pool's returns take one by themselves, before the array goes.</summary>
        public void Sample()
        {
            Allocated = GC.GetAllocatedBytesForCurrentThread() - _allocatedAtStart - _eventCost;
            Peak = Math.Max(Peak, _rented + Allocated);
        }

        public void Stop()
        {
            Sample();
            Volatile.Write(ref _threadId, 0);
        }

        // Reporting an event allocates its arguments on the thread that rents or returns, the same for every event of
        // a kind: measured here, subtracted in each sample.
        private void Calibrate()
        {
            _rentCost = long.MaxValue;
            _returnCost = long.MaxValue;
            for (int i = 0; i < CalibrationRounds; i++)
            {
                long start = GC.GetAllocatedBytesForCurrentThread();
                var array = ArrayPool<byte>.Shared.Rent(64);
                long rented = GC.GetAllocatedBytesForCurrentThread();
                ArrayPool<byte>.Shared.Return(array);
                long returned = GC.GetAllocatedBytesForCurrentThread();
                _rentCost = Math.Min(_rentCost, rented - start);
                _returnCost = Math.Min(_returnCost, returned - rented);
            }
        }

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Buffers.ArrayPoolEventSource")
                EnableEvents(source, EventLevel.Verbose);
        }

        // Runs on the thread that rents or returns.
        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (Environment.CurrentManagedThreadId != Volatile.Read(ref _threadId))
                return;

            if (e.EventId == BufferRented)
            {
                _eventCost += _rentCost;
                _rented += (int)e.Payload[1];
                Rents++;
            }
            else if (e.EventId == BufferReturned)
            {
                _eventCost += _returnCost;
                Sample();
                _rented -= (int)e.Payload[1];
            }
        }
    }
}
#endif
