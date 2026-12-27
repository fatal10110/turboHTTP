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

        /// <summary>After every stream read that <c>Http2TraceExtensions.TraceWait</c> saw waiting.</summary>
        partial void TraceReadEnded();

        /// <summary>Registers a callback on the connection token that only records that it ran.</summary>
        partial void TraceCallbacksOf(CancellationToken connectionToken);

        partial void TraceCancelBegins();
        partial void TraceCancelReturned(Exception callbackFailure);

#if UNITY_INCLUDE_TESTS
        private readonly LoopTrace _readLoopTrace = new LoopTrace();
        private readonly LoopTrace _maintenanceTrace = new LoopTrace();
        private readonly LoopTrace _keepAliveTrace = new LoopTrace();
        private readonly CallbackTrace _maintenanceDelayCallback = new CallbackTrace();
        private readonly CallbackTrace _keepAliveDelayCallback = new CallbackTrace();
        private readonly CallbackTrace _idleCloseDelayCallback = new CallbackTrace();
        private bool _readWaits; // read loop only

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

        internal void TraceReadWaits()
        {
            _readWaits = true;
            _readLoopTrace.SetUntimed("waits for a stream read");
        }

        partial void TraceReadEnded()
        {
            if (!_readWaits)
                return;

            _readWaits = false;
            _readLoopTrace.SetUntimed("reads and handles frames");
        }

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
            + $"(first: {_firstCancelCall ?? "none"}), token callbacks ran={Volatile.Read(ref _cancelCallbackRan) == 1}, "
            + $"delay callbacks: maintenance {_maintenanceDelayCallback.Describe()}, "
            + $"keep-alive {_keepAliveDelayCallback.Describe()}, idle close {_idleCloseDelayCallback.Describe()}"
            + (_cancelCallbackFailure == null ? "" : $", a callback threw {_cancelCallbackFailure}");

        /// <summary>
        /// The last step of one loop. Written by the loop, and by the code that queues it before it starts. Read
        /// without a lock: the fields may be of two neighbouring steps.
        /// </summary>
        internal sealed class LoopTrace
        {
            private volatile string _at = "was never started";
            private volatile Task _waitsFor;
            private volatile int _threadId;
            private volatile int _sinceTick;
            private volatile int _untimedSteps;
            private volatile bool _timed;

            internal void Set(string at, Task waitsFor)
            {
                _waitsFor = waitsFor;
                _threadId = Environment.CurrentManagedThreadId;
                _sinceTick = Environment.TickCount;
                _timed = true;
                _at = at;
            }

            /// <summary>
            /// A step of the read path: numbered instead of timed, because reading the clock made single-byte reads
            /// up to 70 times slower on Android emulators (#2000). The same number in two descriptions means that the
            /// loop did not move in between.
            /// </summary>
            internal void SetUntimed(string at)
            {
                _waitsFor = null;
                _threadId = Environment.CurrentManagedThreadId;
                _untimedSteps = _untimedSteps + 1; // one writer: the loop
                _timed = false;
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
                    + (_timed ? ", for " + unchecked(Environment.TickCount - _sinceTick) + " ms" : ", step " + _untimedSteps)
                    + ", since thread " + _threadId;
            }
        }

        /// <summary>
        /// Begin and end of one callback on the connection token, each with its thread (#1719): a begin without an end
        /// names the callback, or the continuation it runs inline, in which <c>Cancel</c> is still running. What the
        /// runtime registers itself (a delay, a linked source) cannot record that. It gets a token of its own from
        /// <see cref="Enclose"/> instead, which one callback of ours on the connection token cancels: begin and end
        /// then hold in whatever order a runtime runs the callbacks of a token.
        /// Not traced, because they are registered per read or per frame: what the transport stream registers for a
        /// pending read or write, and the wait for the write lock.
        /// </summary>
        internal sealed class CallbackTrace
        {
            // Only the loop (or the probe) that owns the delay touches these two.
            private CancellationTokenRegistration _registration;
            private CancellationTokenSource _enclosed;
            // 0: not reached. Written by the thread that cancels.
            private volatile int _beganOn;
            private volatile int _endedOn;

            /// <summary>
            /// A token that is cancelled inside a traced callback on <paramref name="token"/>, for one delay. It stays
            /// registered after that delay elapsed, until the next call; begin and end then enclose nothing.
            /// </summary>
            internal CancellationToken Enclose(CancellationToken token)
            {
                // The previous delay elapsed. Waits at most for a cancel that reaches no waiting delay any more.
                _registration.Dispose();
                _enclosed?.Dispose();

                var enclosed = new CancellationTokenSource();
                _enclosed = enclosed;
                _registration = token.Register(() => Run(enclosed), useSynchronizationContext: false);
                return enclosed.Token;
            }

            private void Run(CancellationTokenSource enclosed)
            {
                Begins();
                try
                {
                    enclosed.Cancel();
                }
                finally
                {
                    Ends();
                }
            }

            internal void Begins() => _beganOn = Environment.CurrentManagedThreadId;

            internal void Ends() => _endedOn = Environment.CurrentManagedThreadId;

            internal string Describe() => "(begin=" + Thread(_beganOn) + ", end=" + Thread(_endedOn) + ")";

            private static string Thread(int id) => id == 0 ? "none" : "thread " + id;
        }
#endif
    }

#if UNITY_INCLUDE_TESTS
    internal static class Http2TraceExtensions
    {
        /// <summary>The token for a delay on <paramref name="token"/> whose callback <paramref name="trace"/> records.</summary>
        internal static CancellationToken EnclosedBy(this CancellationToken token, Http2Connection.CallbackTrace trace) =>
            trace.Enclose(token);

        /// <summary>
        /// Passes <paramref name="read"/> on and records it only when it has to wait: most reads complete at once, and
        /// a record per read is what #2000 measured.
        /// </summary>
        internal static ValueTask<int> TraceWait(this ValueTask<int> read, Http2Connection connection)
        {
            if (!read.IsCompleted)
                connection.TraceReadWaits();
            return read;
        }
    }
#endif
}
