using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading;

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
