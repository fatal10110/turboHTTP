using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Where the background loops are, for the message of a failed pool leak check (#1719). Test builds only: the
    /// trace methods are partial, so without <c>UNITY_INCLUDE_TESTS</c> the compiler drops them, their calls and
    /// the arguments.
    /// </summary>
    internal partial class Http2Connection
    {
        partial void TraceReadLoop(string at);
        partial void TraceMaintenance(string at, Task waitsFor = null);
        partial void TraceKeepAlive(string at, Task waitsFor = null);

        /// <summary>Registers a callback on the connection token that only records that it ran.</summary>
        partial void TraceCallbacksOf(CancellationToken connectionToken);
        partial void TraceCancelBegins();
        partial void TraceCancelReturned(Exception callbackFailure);

#if UNITY_INCLUDE_TESTS
        private readonly LoopTrace _readLoopTrace = new LoopTrace();
        private readonly LoopTrace _maintenanceTrace = new LoopTrace();
        private readonly LoopTrace _keepAliveTrace = new LoopTrace();

        // Interlocked: Dispose, the read loop and frame writers may cancel at once. A count of returned calls below
        // the count of begun ones means that a callback still runs, or blocks.
        private int _cancelCallsBegun;
        private int _cancelCallsReturned;
        private int _cancelCallbackRan;
        private volatile string _firstCancelCall;
        private volatile Exception _cancelCallbackFailure;

        partial void TraceReadLoop(string at) => _readLoopTrace.Set(at, null);
        partial void TraceMaintenance(string at, Task waitsFor) => _maintenanceTrace.Set(at, waitsFor);
        partial void TraceKeepAlive(string at, Task waitsFor) => _keepAliveTrace.Set(at, waitsFor);

        partial void TraceCallbacksOf(CancellationToken connectionToken) =>
            connectionToken.Register(
                static state => Volatile.Write(ref ((Http2Connection)state)._cancelCallbackRan, 1),
                this,
                useSynchronizationContext: false);

        partial void TraceCancelBegins()
        {
            if (Interlocked.Increment(ref _cancelCallsBegun) != 1)
                return;

            // With a context of its own (the Unity main thread) a continuation is queued to the thread pool, else it
            // runs inside Cancel.
            _firstCancelCall = "thread " + Environment.CurrentManagedThreadId
                + (Thread.CurrentThread.IsThreadPoolThread ? " (pool)" : "")
                + ", context " + (SynchronizationContext.Current?.GetType().Name ?? "none");
        }

        partial void TraceCancelReturned(Exception callbackFailure)
        {
            // Linked token sources nest the failures.
            if (callbackFailure != null)
                _cancelCallbackFailure = (callbackFailure as AggregateException)?.Flatten().InnerException ?? callbackFailure;
            Interlocked.Increment(ref _cancelCallsReturned);
        }

        private string DescribeCancellationForTest() =>
            $"cancel calls returned={Volatile.Read(ref _cancelCallsReturned)}/{Volatile.Read(ref _cancelCallsBegun)} "
            + $"(first: {_firstCancelCall ?? "none"}), token callbacks ran={Volatile.Read(ref _cancelCallbackRan) == 1}"
            + (_cancelCallbackFailure == null ? "" : $", a callback threw {_cancelCallbackFailure}");

        /// <summary>
        /// The last step of one loop. Written by the loop, and by the code that queues it before it starts. Read
        /// without a lock: the fields may be of two neighbouring steps.
        /// </summary>
        private sealed class LoopTrace
        {
            private volatile string _at = "was never started";
            private volatile Task _waitsFor;
            private volatile int _threadId;
            private volatile int _sinceTick;

            internal void Set(string at, Task waitsFor)
            {
                _waitsFor = waitsFor;
                _threadId = Environment.CurrentManagedThreadId;
                _sinceTick = Environment.TickCount;
                _at = at;
            }

            /// <summary>
            /// "waits for its delay: Canceled, ..." says that the token ended the delay and the loop was not resumed;
            /// "WaitingForActivation" there, after every cancel call returned, says that the token did not reach it.
            /// </summary>
            internal string Describe()
            {
                var waitsFor = _waitsFor;
                return _at + (waitsFor == null ? "" : ": " + waitsFor.Status)
                    + ", for " + unchecked(Environment.TickCount - _sinceTick) + " ms, since thread " + _threadId;
            }
        }
#endif
    }
}
