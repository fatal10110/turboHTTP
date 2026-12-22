using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Timeline event representing a stage in request execution.
    /// Used for observability and debugging.
    /// </summary>
    public class TimelineEvent
    {
        /// <summary>Event name.</summary>
        public string Name { get; }
        /// <summary>Time since the request started.</summary>
        public TimeSpan Timestamp { get; }
        /// <summary>Extra event data; may be empty.</summary>
        public Dictionary<string, object> Data { get; }

        /// <summary>Creates an event.</summary>
        public TimelineEvent(string name, TimeSpan timestamp, Dictionary<string, object> data = null)
        {
            Name = name;
            Timestamp = timestamp;
            // Lazy: only allocate dictionary when caller provides data.
            // Most timeline events have no data, saving ~80 bytes per event.
            Data = data;
        }
    }

    /// <summary>
    /// Execution context for a single HTTP request.
    /// Tracks timeline events, metadata, and state across interceptors.
    /// Thread-safe for concurrent access from async continuations.
    /// </summary>
    public class RequestContext
    {
        // The clock (#554): Stopwatch is not thread-safe and its 64-bit fields tear on 32-bit IL2CPP, so the context
        // keeps raw Stopwatch timestamps instead. _clock holds the latest timestamp handed out (>= 0) while the clock
        // runs, and ~stopTimestamp (< 0) once it is stopped; it only moves through Interlocked, so every reader on any
        // thread sees a non-decreasing elapsed time that never passes the stopped value.
        private static readonly double TimeSpanTicksPerTimestamp = (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency;
        private readonly long _startTimestamp;
        private long _clock;
        private readonly List<TimelineEvent> _timeline;
        private readonly Dictionary<string, object> _state;
        private readonly object _lock = new object();
        // 0 = live, 1 = completed by CompleteAfterResponse. Set once with Interlocked.Exchange.
        private int _completed;
        private TimelineEvent[] _timelineSnapshot;
        private bool _timelineSnapshotDirty;
        private IReadOnlyDictionary<string, object> _stateSnapshot;
        private bool _stateSnapshotDirty;
        private volatile UHttpRequest _request;

        /// <summary> Gets the current HTTP request. </summary>
        public UHttpRequest Request => _request;

        /// <summary> Gets a snapshot of the recorded timeline events. </summary>
        public IReadOnlyList<TimelineEvent> Timeline
        {
            get
            {
                lock (_lock)
                {
                    if (_timelineSnapshotDirty)
                    {
                        _timelineSnapshot = _timeline.ToArray();
                        _timelineSnapshotDirty = false;
                    }

                    return _timelineSnapshot;
                }
            }
        }

        /// <summary> Gets a snapshot of the request state dictionary. </summary>
        public IReadOnlyDictionary<string, object> State
        {
            get
            {
                lock (_lock)
                {
                    if (_stateSnapshotDirty)
                    {
                        _stateSnapshot = new ReadOnlyDictionary<string, object>(
                            new Dictionary<string, object>(_state));
                        _stateSnapshotDirty = false;
                    }

                    return _stateSnapshot;
                }
            }
        }

        /// <summary>
        /// Time elapsed since request started.
        /// </summary>
        /// <remarks>
        /// It stops growing once the context is stopped (<see cref="Stop"/>, or the end of the response). Safe to read
        /// from any thread: concurrent reads and a concurrent stop never see a smaller value than an earlier read.
        /// </remarks>
        public TimeSpan Elapsed => ToElapsed(Advance(stop: false));

        /// <summary>Creates the context of <paramref name="request"/> and starts its clock.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        public RequestContext(UHttpRequest request)
        {
            _request = request ?? throw new ArgumentNullException(nameof(request));
            _startTimestamp = Stopwatch.GetTimestamp();
            _clock = _startTimestamp;
            _timeline = new List<TimelineEvent>();
            _state = new Dictionary<string, object>();
            _timelineSnapshot = Array.Empty<TimelineEvent>();
            _timelineSnapshotDirty = false;
            _stateSnapshot = new ReadOnlyDictionary<string, object>(
                new Dictionary<string, object>());
            _stateSnapshotDirty = false;
        }

        internal static RequestContext CreateForBackground(UHttpRequest request)
        {
            return new RequestContext(request);
        }

        /// <summary>
        /// Record a timeline event.
        /// </summary>
        public void RecordEvent(string eventName, Dictionary<string, object> data = null)
        {
            var evt = new TimelineEvent(eventName, Elapsed, data);
            lock (_lock)
            {
                _timeline.Add(evt);
                _timelineSnapshotDirty = true;
            }
        }

        /// <summary>
        /// Update the request (used by interceptors that transform requests).
        /// </summary>
        public void UpdateRequest(UHttpRequest newRequest)
        {
            _request = newRequest ?? throw new ArgumentNullException(nameof(newRequest));
        }

        /// <summary>
        /// Sends <paramref name="derived"/> through <paramref name="next"/> in place of <paramref name="request"/>.
        /// <see cref="Request"/> is the derived request while <paramref name="next"/> runs and
        /// <paramref name="request"/> again afterwards, on success, failure and cancellation. When
        /// <paramref name="next"/> fails, the derived request is disposed. Passing the same instance twice is a
        /// plain call of <paramref name="next"/>.
        /// </summary>
        /// <remarks>
        /// <para>Ownership: after a successful dispatch the caller disposes a <paramref name="derived"/> that has a
        /// body of its own; one that only shares the body of <paramref name="request"/> needs no disposal. Dispose
        /// it only after the returned task has completed, never from a handler callback: the upload can still be
        /// running when the response starts. The body of <paramref name="request"/> is never released here.</para>
        /// <para>Always await the returned task before the interceptor's own task ends, also when the interceptor
        /// fails. The body is only sure to stay readable until the interceptor's own task ends; an upload that is
        /// still running then can send memory that already belongs to another request. To give up on an attempt,
        /// cancel <paramref name="cancellationToken"/> and then await the task; do not just stop waiting for it.</para>
        /// <para>Attempts: call this once per attempt, with a new <see cref="UHttpRequest.CreateDerived()"/> each
        /// time, and await one attempt before the next. Parallel attempts on one context are not supported:
        /// <see cref="Request"/> holds one request, and a body allows one read at a time.</para>
        /// <para><see cref="UHttpResponse.Request"/> is the request that reached the outermost
        /// <see cref="IHttpHandler.OnRequestStart"/>. The response keeps the body of a client-created request until
        /// it is disposed only when that is the client-created request itself; the body behind a derived one may
        /// already be released. An interceptor that derives only to change the timeout should therefore forward
        /// <paramref name="request"/>, not the derived request, to <see cref="IHttpHandler.OnRequestStart"/>.</para>
        /// <para>Threads: handler callbacks and the continuation of the returned task may run on any thread; nothing
        /// here switches to Unity's main thread. <see cref="IHttpInterceptor.Wrap"/> can be called more than once,
        /// so keep per-send state in the dispatch function or the handler, not in the interceptor.</para>
        /// <para>In a plugin, an interceptor that retries this way needs
        /// <see cref="PluginCapabilities.MutateRequests"/>, <see cref="PluginCapabilities.AllowRedispatch"/> and
        /// <see cref="PluginCapabilities.MutateResponses"/>.</para>
        /// </remarks>
        /// <param name="next">The next dispatch function in the pipeline.</param>
        /// <param name="request">The request the interceptor received.</param>
        /// <param name="derived">The request to send, made with <see cref="UHttpRequest.CreateDerived()"/>,
        /// <see cref="UHttpRequest.CreateDerived(TimeSpan)"/> or <see cref="UHttpRequest.Clone"/>.</param>
        /// <param name="handler">Receives the callbacks of this dispatch.</param>
        /// <param name="cancellationToken">Passed to <paramref name="next"/>.</param>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        public Task DispatchDerivedAsync(
            DispatchFunc next,
            UHttpRequest request,
            UHttpRequest derived,
            IHttpHandler handler,
            CancellationToken cancellationToken)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));
            if (request == null)
                throw new ArgumentNullException(nameof(request));
            if (derived == null)
                throw new ArgumentNullException(nameof(derived));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            return RequestRewriteDispatch.DispatchAsync(next, request, derived, handler, this, cancellationToken);
        }

        /// <summary>
        /// Throws away a response body the caller will never see and disposes it. At most 64 KiB are read, within
        /// <paramref name="timeout"/>, so that the connection can be reused; a longer or slower body is aborted.
        /// The built-in transports drain bodies themselves, within their own bounds, and the body is then only
        /// disposed.
        /// A failure of the body itself is swallowed. A null <paramref name="body"/> is a no-op.
        /// </summary>
        /// <remarks>
        /// Call it once per body, from <see cref="IHttpHandler.OnResponseStartAsync"/>, await it before that callback
        /// returns, and do not touch the body afterwards. The body is disposed or aborted on every path except an
        /// out-of-range <paramref name="timeout"/>, which throws before the body is touched.
        /// </remarks>
        /// <param name="body">The body to throw away.</param>
        /// <param name="timeout">Positive and at most <see cref="int.MaxValue"/> milliseconds.</param>
        /// <param name="cancellationToken">The token of the dispatch the body belongs to.</param>
        /// <exception cref="ArgumentOutOfRangeException">The timeout is out of range.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while
        /// the body was being read; the body has been aborted.</exception>
        public ValueTask DiscardResponseBodyAsync(
            IResponseBodySource body,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timeout), "Must be positive and at most Int32.MaxValue milliseconds.");
            }

            return ResponseBodyDiscardHelper.DiscardBoundedAsync(body, this, cancellationToken, timeout);
        }

        /// <summary>
        /// Store data in the context state.
        /// This allows interceptors to communicate with each other.
        /// </summary>
        public void SetState(string key, object value)
        {
            lock (_lock)
            {
                _state[key] = value;
                _stateSnapshotDirty = true;
            }
        }

        /// <summary>
        /// Retrieve data from the context state.
        /// </summary>
        public T GetState<T>(string key, T defaultValue = default)
        {
            lock (_lock)
            {
                if (_state.TryGetValue(key, out var value) && value is T typedValue)
                {
                    return typedValue;
                }
                return defaultValue;
            }
        }

        /// <summary>
        /// Stop the clock and return total elapsed time. Later calls return the same value.
        /// </summary>
        public TimeSpan Stop()
        {
            return ToElapsed(Advance(stop: true));
        }

        /// <summary>
        /// Moves the clock to now (never backwards) and returns the timestamp it shows. With <paramref name="stop"/>
        /// the clock is frozen at that timestamp; a stopped clock keeps returning its stop timestamp.
        /// </summary>
        private long Advance(bool stop)
        {
            while (true)
            {
                var current = Interlocked.Read(ref _clock);
                if (current < 0)
                    return ~current;

                var now = Stopwatch.GetTimestamp();
                if (now < current)
                    now = current;

                var next = stop ? ~now : now;
                if (Interlocked.CompareExchange(ref _clock, next, current) == current)
                    return now;
            }
        }

        private TimeSpan ToElapsed(long timestamp)
        {
            return new TimeSpan((long)((timestamp - _startTimestamp) * TimeSpanTicksPerTimestamp));
        }

        /// <summary>
        /// Stops the clock and clears timeline and state, at most once. A streaming send hands the
        /// context to its <see cref="UHttpStreamingResponse"/> and calls this when the response is
        /// disposed, so handlers that complete at body end (logging, metrics, monitor) still read a
        /// running clock and the request state (#70).
        /// </summary>
        internal void CompleteAfterResponse()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
                return;

            Advance(stop: true);
            Clear();
        }

        /// <summary>
        /// Clear all timeline events and state. Called after request completion
        /// to release references held by event data dictionaries and state values.
        /// </summary>
        internal void Clear()
        {
            lock (_lock)
            {
                _timeline.Clear();
                _timelineSnapshot = Array.Empty<TimelineEvent>();
                _timelineSnapshotDirty = false;
                _state.Clear();
                _stateSnapshot = new ReadOnlyDictionary<string, object>(
                    new Dictionary<string, object>());
                _stateSnapshotDirty = false;
            }
        }
    }
}
