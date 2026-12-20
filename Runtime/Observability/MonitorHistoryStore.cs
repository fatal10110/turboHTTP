#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Threading;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Capture storage behind the static <see cref="MonitorInterceptor"/> API (#1057): the history ring,
    /// its byte accounting against <see cref="MonitorSettings.MaxTotalCaptureBytes"/>, and the in-flight
    /// bytes of streamed captures. The ring fields are owned by <see cref="HistoryLock"/>; the in-flight
    /// counter is owned by <see cref="Interlocked"/>.
    /// </summary>
    internal static class MonitorHistoryStore
    {
        private const int DefaultHistoryCapacity = 1000;

        private static readonly object HistoryLock = new object();
        private static HttpMonitorEvent[] _historyBuffer = new HttpMonitorEvent[DefaultHistoryCapacity];
        private static long[] _historySizes = new long[DefaultHistoryCapacity];
        private static long _historyBytes;
        private static int _historyStart;
        private static int _historyCount;
        private static int _historyCapacity = DefaultHistoryCapacity;
        // Bytes streamed-response captures hold before their event is built (#1055); bounded by
        // MaxTotalCaptureBytes through ReserveInFlightCaptureBytes.
        private static long _inFlightCaptureBytes;

        internal static long TotalBytes
        {
            get
            {
                lock (HistoryLock)
                {
                    return _historyBytes;
                }
            }
        }

        internal static int Count
        {
            get
            {
                lock (HistoryLock)
                {
                    return _historyCount;
                }
            }
        }

        internal static int Capacity
        {
            get
            {
                lock (HistoryLock)
                {
                    return _historyCapacity;
                }
            }
            set
            {
                var clamped = Math.Max(1, value);
                lock (HistoryLock)
                {
                    if (_historyCapacity == clamped)
                    {
                        return;
                    }

                    _historyCapacity = clamped;
                    ResizeBufferLocked(clamped);
                }
            }
        }

        /// <summary>Copies the stored events, oldest first, into <paramref name="buffer"/> (cleared first).</summary>
        internal static void CopyTo(List<HttpMonitorEvent> buffer)
        {
            lock (HistoryLock)
            {
                buffer.Clear();
                for (int i = 0; i < _historyCount; i++)
                {
                    var index = (_historyStart + i) % _historyBuffer.Length;
                    var evt = _historyBuffer[index];
                    if (evt != null)
                    {
                        buffer.Add(evt);
                    }
                }
            }
        }

        internal static void Clear()
        {
            lock (HistoryLock)
            {
                Array.Clear(_historyBuffer, 0, _historyBuffer.Length);
                Array.Clear(_historySizes, 0, _historySizes.Length);
                _historyStart = 0;
                _historyCount = 0;
                _historyBytes = 0;
            }
        }

        /// <summary>Evicts the oldest entries until the history fits <see cref="MonitorSettings.MaxTotalCaptureBytes"/>.</summary>
        internal static void EvictToBudget()
        {
            lock (HistoryLock)
            {
                EvictToBudgetLocked(0);
            }
        }

        /// <summary>
        /// Stores <paramref name="monitorEvent"/>, evicting the oldest entries to stay within the entry and
        /// byte budgets. Returns <c>false</c> (nothing stored) when the event alone exceeds the byte budget.
        /// </summary>
        internal static bool TryStore(HttpMonitorEvent monitorEvent)
        {
            var size = EstimateEventSize(monitorEvent);
            lock (HistoryLock)
            {
                if (size > MonitorSettings.MaxTotalCaptureBytes)
                    return false;

                if (_historyBuffer.Length != _historyCapacity)
                {
                    ResizeBufferLocked(_historyCapacity);
                }

                EvictToBudgetLocked(size);

                if (_historyCount == _historyBuffer.Length)
                {
                    RemoveOldestLocked();
                }

                var insertIndex = (_historyStart + _historyCount) % _historyBuffer.Length;
                _historyBuffer[insertIndex] = monitorEvent;
                _historySizes[insertIndex] = size;
                _historyCount++;
                _historyBytes += size;
                return true;
            }
        }

        /// <summary>
        /// Bytes currently buffered by response captures whose event is not built yet.
        /// </summary>
        internal static long InFlightCaptureBytes => Interlocked.Read(ref _inFlightCaptureBytes);

        /// <summary>
        /// Reserves up to <paramref name="requested"/> in-flight capture bytes so that all captures in
        /// progress together stay within <see cref="MonitorSettings.MaxTotalCaptureBytes"/> (#1055). Returns
        /// the bytes granted (0 when the budget is used up); the caller releases them with
        /// <see cref="ReleaseInFlightCaptureBytes"/> once, when its capture completes.
        /// </summary>
        internal static int ReserveInFlightCaptureBytes(int requested)
        {
            if (requested <= 0)
                return 0;

            while (true)
            {
                var current = Interlocked.Read(ref _inFlightCaptureBytes);
                var available = MonitorSettings.MaxTotalCaptureBytes - current;
                if (available <= 0)
                    return 0;

                var granted = (int)Math.Min(requested, available);
                if (Interlocked.CompareExchange(ref _inFlightCaptureBytes, current + granted, current) == current)
                    return granted;
            }
        }

        internal static void ReleaseInFlightCaptureBytes(int bytes)
        {
            if (bytes > 0)
                Interlocked.Add(ref _inFlightCaptureBytes, -bytes);
        }

        internal static long EstimateEventSize(HttpMonitorEvent monitorEvent)
        {
            if (monitorEvent == null)
                return 0;

            // Bodies are byte arrays; strings are UTF-16 (2 bytes per char) plus a fixed object overhead.
            const long ObjectOverhead = 256;
            long size = ObjectOverhead + monitorEvent.RequestBody.Length + monitorEvent.ResponseBody.Length;
            size += 2L * ((monitorEvent.Url?.Length ?? 0) + (monitorEvent.Error?.Length ?? 0)
                + (monitorEvent.RequestBodyCaptureNote?.Length ?? 0));
            size += EstimateHeadersSize(monitorEvent.RequestHeaders);
            size += EstimateHeadersSize(monitorEvent.ResponseHeaders);
            return size;
        }

        private static long EstimateHeadersSize(IReadOnlyDictionary<string, string> headers)
        {
            if (headers == null)
                return 0;

            long size = 0;
            foreach (var pair in headers)
            {
                size += 2L * ((pair.Key?.Length ?? 0) + (pair.Value?.Length ?? 0)) + 32;
            }

            return size;
        }

        private static void EvictToBudgetLocked(long incomingSize)
        {
            var budget = MonitorSettings.MaxTotalCaptureBytes;
            while (_historyCount > 0 && _historyBytes + incomingSize > budget)
            {
                RemoveOldestLocked();
            }
        }

        private static void RemoveOldestLocked()
        {
            _historyBytes -= _historySizes[_historyStart];
            _historyBuffer[_historyStart] = null;
            _historySizes[_historyStart] = 0;
            _historyStart = (_historyStart + 1) % _historyBuffer.Length;
            _historyCount--;
        }

        private static void ResizeBufferLocked(int newCapacity)
        {
            var capacity = Math.Max(1, newCapacity);
            var newBuffer = new HttpMonitorEvent[capacity];
            var newSizes = new long[capacity];

            var itemsToCopy = Math.Min(_historyCount, capacity);
            var skipCount = _historyCount - itemsToCopy;
            long bytes = 0;

            for (int i = 0; i < itemsToCopy; i++)
            {
                var sourceIndex = (_historyStart + skipCount + i) % _historyBuffer.Length;
                newBuffer[i] = _historyBuffer[sourceIndex];
                newSizes[i] = _historySizes[sourceIndex];
                bytes += newSizes[i];
            }

            _historyBuffer = newBuffer;
            _historySizes = newSizes;
            _historyStart = 0;
            _historyCount = itemsToCopy;
            _historyBytes = bytes;
        }
    }
}
