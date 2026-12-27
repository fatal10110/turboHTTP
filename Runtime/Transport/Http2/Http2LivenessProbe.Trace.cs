using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// What a PING cycle that does not end waits for, for the message of a failed pool leak check (#1719). Test builds
    /// only, like Http2Connection.LoopTrace.cs: without <c>UNITY_INCLUDE_TESTS</c> the compiler drops the calls.
    /// </summary>
    internal sealed partial class Http2LivenessProbe
    {
        /// <summary>
        /// A step of <see cref="AwaitProbeAsync"/>. Static like that method, which shipped code must not change for:
        /// the record hangs off the probe's task and is found by the caller's token.
        /// </summary>
        static partial void TraceWait(Task probe, CancellationToken ct, string at, Task waitsFor = null, object cancelled = null);

        /// <summary>The callback of <see cref="AwaitProbeAsync"/> on the caller's token, found by its state.</summary>
        static partial void TraceWaitCallback(object cancelled, bool ends);

        /// <summary>Records the task of one <see cref="AwaitProbeAsync"/> call.</summary>
        partial void TraceWaiter(Task probe, CancellationToken ct, Task wait);

        /// <summary>Enclose the callback that links the deadline of a PING to the connection token.</summary>
        partial void TraceDeadlineRegisters(CancellationToken connectionToken);
        partial void TraceDeadlineRegistered(CancellationToken connectionToken);

#if UNITY_INCLUDE_TESTS
        private static readonly ConditionalWeakTable<object, Http2Connection.CallbackTrace> s_waitCallbacks =
            new ConditionalWeakTable<object, Http2Connection.CallbackTrace>();

        private static readonly ConditionalWeakTable<Task, List<ProbeWait>> s_waitsOfProbe =
            new ConditionalWeakTable<Task, List<ProbeWait>>();

        // Under its own lock: the waits still pending, and the ones that ended since the last call.
        private readonly List<ProbeWait> _waits = new List<ProbeWait>();

        // One probe at a time registers its deadline (GetOrStartProbe).
        private readonly Http2Connection.CallbackTrace _deadlineCallback = new Http2Connection.CallbackTrace();

        static partial void TraceWait(Task probe, CancellationToken ct, string at, Task waitsFor, object cancelled)
        {
            var wait = WaitOf(probe, ct);
            if (cancelled != null)
                wait.Callback = CallbackOf(cancelled);
            wait.Trace.Set(at, waitsFor);
        }

        static partial void TraceWaitCallback(object cancelled, bool ends)
        {
            if (ends)
                CallbackOf(cancelled).Ends();
            else
                CallbackOf(cancelled).Begins();
        }

        partial void TraceWaiter(Task probe, CancellationToken ct, Task wait)
        {
            var traced = WaitOf(probe, ct);
            traced.Task = wait;
            lock (_waits)
            {
                _waits.RemoveAll(other => other == traced || other.Task.IsCompleted);
                _waits.Add(traced);
            }
        }

        partial void TraceDeadlineRegisters(CancellationToken connectionToken) =>
            _deadlineCallback.BeforeRegistration(connectionToken);

        partial void TraceDeadlineRegistered(CancellationToken connectionToken) =>
            _deadlineCallback.AfterRegistration(connectionToken);

        // Whichever comes first creates the record: the callback may run before the wait is traced.
        private static Http2Connection.CallbackTrace CallbackOf(object cancelled) =>
            s_waitCallbacks.GetValue(cancelled, static _ => new Http2Connection.CallbackTrace());

        private static ProbeWait WaitOf(Task probe, CancellationToken ct)
        {
            var waits = s_waitsOfProbe.GetValue(probe, static _ => new List<ProbeWait>());
            lock (waits)
            {
                var wait = waits.Find(other => other.Token == ct);
                if (wait == null)
                    waits.Add(wait = new ProbeWait(probe, ct));
                return wait;
            }
        }

        /// <summary>
        /// The probe in flight or the last one, and every caller's wait for a probe: the awaited probe need not be the
        /// latest.
        /// </summary>
        internal string DescribeForTest()
        {
            string waits;
            lock (_waits)
                waits = string.Join(", ", _waits.Select(wait => wait.Describe()));
            return $"PING cycle {Volatile.Read(ref _activeProbe)?.Status.ToString() ?? "none"}, "
                + $"PING ACK {Volatile.Read(ref _pingAckSignal)?.Task.Status.ToString() ?? "none"}, "
                + $"PING deadline callback {_deadlineCallback.Describe()}, probe waits: {(waits.Length == 0 ? "none" : waits)}";
        }

        /// <summary>One wait in <see cref="AwaitProbeAsync"/>; callers with the same token share it.</summary>
        private sealed class ProbeWait
        {
            internal readonly CancellationToken Token;
            internal readonly Http2Connection.LoopTrace Trace = new Http2Connection.LoopTrace();
            internal volatile Task Task;
            internal volatile Http2Connection.CallbackTrace Callback;
            private readonly Task _probe;

            internal ProbeWait(Task probe, CancellationToken token)
            {
                _probe = probe;
                Token = token;
            }

            internal string Describe() =>
                $"{Task?.Status.ToString() ?? "starting"} [{Trace.Describe()}] for a probe {_probe.Status}"
                + (Callback == null ? "" : ", token callback " + Callback.Describe());
        }
#endif
    }
}
