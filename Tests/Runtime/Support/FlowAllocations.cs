#if NETCOREAPP
using System;
using System.Diagnostics;
using System.Threading;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// Exact managed allocations of one logical flow of work across every thread it runs on (#1854), for gates whose
    /// section completes on other threads. <c>GC.GetTotalAllocatedBytes</c> also counts whatever the test host does
    /// meanwhile; this counts a thread only while it runs the flow that called <see cref="Start"/>.
    /// </summary>
    /// <remarks>
    /// The flow is the <see cref="ExecutionContext"/>: awaits, <c>Task.Run</c>, token callbacks and
    /// <c>SocketAsyncEventArgs</c> completions carry it, and the runtime reports each thread that enters or leaves
    /// it. Work queued without the context (<c>ThreadPool.UnsafeQueueUserWorkItem</c>, <c>SuppressFlow</c>) is not
    /// counted, so a gate over such code needs a test that an allocation there is seen.
    /// </remarks>
    internal sealed class FlowAllocations
    {
        private static readonly TimeSpan SettleBound = TimeSpan.FromSeconds(30);
        private static readonly AsyncLocal<FlowAllocations> s_current = new AsyncLocal<FlowAllocations>(OnFlowChanged);

        // The thread's allocation counter when it entered its current flow, or at that flow's last reading.
        [ThreadStatic]
        private static long t_mark;

        // Interlocked: the bytes of finished visits, and the threads inside the flow now.
        private long _bytes;
        private int _threads;

        private FlowAllocations()
        {
        }

        /// <summary>
        /// Starts counting the calling flow. Called in an async method, it covers the rest of that method and
        /// everything it starts, and ends with it.
        /// </summary>
        internal static FlowAllocations Start()
        {
            var flow = new FlowAllocations();
            s_current.Value = flow;
            return flow;
        }

        /// <summary>
        /// Bytes the flow allocated so far. Called inside the flow, once the work to count has ended; first waits
        /// until every other thread left the flow, because a thread adds its bytes when it leaves.
        /// </summary>
        internal long Read()
        {
            if (!ReferenceEquals(s_current.Value, this))
                throw new InvalidOperationException("Read runs inside the flow it measures.");

            var spin = new SpinWait();
            long started = Stopwatch.GetTimestamp();
            while (Volatile.Read(ref _threads) != 1)
            {
                if (Stopwatch.GetElapsedTime(started) > SettleBound)
                    throw new TimeoutException("Another thread still runs the measured flow.");
                spin.SpinOnce();
            }

            Commit();
            return Interlocked.Read(ref _bytes);
        }

        private static void OnFlowChanged(AsyncLocalValueChangedArgs<FlowAllocations> change)
        {
            change.PreviousValue?.Leave();
            change.CurrentValue?.Enter();
        }

        private void Enter()
        {
            Interlocked.Increment(ref _threads);
            // The reference first: a thread's first access may allocate its static storage.
            ref long mark = ref t_mark;
            mark = GC.GetAllocatedBytesForCurrentThread();
        }

        private void Leave()
        {
            Commit();
            Interlocked.Decrement(ref _threads);
        }

        private void Commit()
        {
            long now = GC.GetAllocatedBytesForCurrentThread();
            Interlocked.Add(ref _bytes, now - t_mark);
            t_mark = now;
        }
    }
}
#endif
