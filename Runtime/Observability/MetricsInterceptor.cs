#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Threading;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Interceptor that collects HTTP request/response metrics.
    /// Thread-safe for concurrent use. Metrics are exposed via the Metrics property.
    /// </summary>
    public sealed class MetricsInterceptor : IHttpInterceptor
    {
        private static readonly Func<string, long, long> IncrementHostCount = static (_, count) => count + 1;
        private static readonly Func<int, long, long> IncrementStatusCodeCount = static (_, count) => count + 1;

        private readonly HttpMetrics _metrics = new HttpMetrics();

        // Serializes the addition of new RequestsByHost keys and Reset's clear, so the number of keys
        // never exceeds HttpMetrics.MaxTrackedHosts + 1 (#1054). Increments of an existing key stay
        // lock-free (TryUpdate).
        private readonly object _hostKeysLock = new object();

        // Number of host keys (OtherHostsKey excluded) added since construction or the last Reset.
        // Guarded by _hostKeysLock.
        private int _trackedHostCount;
        private long _totalResponseTimeMs;
        private long _completedRequests;

        /// <summary>
        /// Access collected metrics. Read access is eventually consistent.
        /// </summary>
        public HttpMetrics Metrics => _metrics;

        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return (request, handler, context, cancellationToken) =>
            {
                Interlocked.Increment(ref _metrics.TotalRequests);
                CountHost(request.Uri.Host);

                return next(
                    request,
                    new MetricsHandler(
                        handler,
                        this,
                        _metrics,
                        IncrementStatusCodeCount,
                        request),
                    context,
                    cancellationToken);
            };
        }

        private void CountHost(string host)
        {
            var hosts = _metrics.RequestsByHost;

            // Fast path: the host is already a key. TryUpdate never adds a key, so it cannot grow the
            // dictionary; a key removed concurrently (Reset) falls through to the locked path.
            while (hosts.TryGetValue(host, out var current))
            {
                if (hosts.TryUpdate(host, current + 1, current))
                    return;
            }

            lock (_hostKeysLock)
            {
                var key = host;
                if (!hosts.ContainsKey(host))
                {
                    if (_trackedHostCount >= HttpMetrics.MaxTrackedHosts)
                        key = HttpMetrics.OtherHostsKey;
                    else
                        _trackedHostCount++;
                }

                hosts.AddOrUpdate(key, 1, IncrementHostCount);
            }
        }

        internal void RecordCompletion(TimeSpan elapsed)
        {
            var elapsedMs = (long)elapsed.TotalMilliseconds;
            var totalResponseTime = Interlocked.Add(ref _totalResponseTimeMs, elapsedMs);
            var completedCount = Interlocked.Increment(ref _completedRequests);
            _metrics.SetAverageResponseTimeMs((double)totalResponseTime / completedCount);
        }

        /// <summary>
        /// Reset all metrics to zero. NOT thread-safe — call only when no requests are in flight.
        /// </summary>
        public void Reset()
        {
            Interlocked.Exchange(ref _metrics.TotalRequests, 0);
            Interlocked.Exchange(ref _metrics.SuccessfulRequests, 0);
            Interlocked.Exchange(ref _metrics.FailedRequests, 0);
            Interlocked.Exchange(ref _totalResponseTimeMs, 0);
            Interlocked.Exchange(ref _completedRequests, 0);
            _metrics.SetAverageResponseTimeMs(0);
            Interlocked.Exchange(ref _metrics.TotalBytesReceived, 0);
            Interlocked.Exchange(ref _metrics.TotalBytesSent, 0);
            lock (_hostKeysLock)
            {
                _metrics.RequestsByHost.Clear();
                _trackedHostCount = 0;
            }

            _metrics.RequestsByStatusCode.Clear();
        }
    }
}
