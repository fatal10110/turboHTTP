using System.Collections.Concurrent;
using System.Threading;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// HTTP metrics collected by <see cref="MetricsInterceptor"/>.
    /// </summary>
    /// <remarks>
    /// Read the counters through <see cref="Snapshot"/> (or <see cref="GetAverageResponseTimeMs"/>): it
    /// reads every 64-bit counter with <see cref="Interlocked.Read(ref long)"/>, so a reader on a 32-bit
    /// IL2CPP player never sees a torn value. The public counter fields are kept for source compatibility;
    /// reading them directly is not atomic on 32-bit platforms (#1048).
    /// </remarks>
    public class HttpMetrics
    {
        // Public fields (not properties) so the interceptor can update them with Interlocked, which needs a
        // ref to a field. Readers should use Snapshot(): a plain read of a long can tear on 32-bit IL2CPP.
        public long TotalRequests;
        public long SuccessfulRequests;
        public long FailedRequests;
        public long TotalBytesReceived;
        public long TotalBytesSent;

        // The response-time sum and the completion count the average is computed from on read. They are
        // updated and read together under _responseTimeLock, so a reader never pairs a sum with the count of
        // another completion (#1048: a stored average written by racing completions could go stale).
        private readonly object _responseTimeLock = new object();
        private long _totalResponseTimeMs;
        private long _completedRequests;

        /// <summary>
        /// Mean response time in milliseconds of the completed requests since construction or the last
        /// <see cref="MetricsInterceptor.Reset"/>, computed on read; 0 when none has completed.
        /// </summary>
        public double GetAverageResponseTimeMs()
        {
            lock (_responseTimeLock)
            {
                return _completedRequests == 0 ? 0d : (double)_totalResponseTimeMs / _completedRequests;
            }
        }

        /// <summary>
        /// Returns the current counter values. Each value is read atomically (no torn 64-bit reads on 32-bit
        /// platforms) and the average is computed from one consistent sum/count pair; the counters are not
        /// read as one transaction, so a snapshot taken while requests complete may mix values from before and
        /// after a completion.
        /// </summary>
        public HttpMetricsSnapshot Snapshot()
        {
            return new HttpMetricsSnapshot(
                Interlocked.Read(ref TotalRequests),
                Interlocked.Read(ref SuccessfulRequests),
                Interlocked.Read(ref FailedRequests),
                Interlocked.Read(ref TotalBytesReceived),
                Interlocked.Read(ref TotalBytesSent),
                GetAverageResponseTimeMs());
        }

        internal void RecordResponseTime(long elapsedMs)
        {
            lock (_responseTimeLock)
            {
                _totalResponseTimeMs += elapsedMs;
                _completedRequests++;
            }
        }

        internal void ResetResponseTimes()
        {
            lock (_responseTimeLock)
            {
                _totalResponseTimeMs = 0;
                _completedRequests = 0;
            }
        }

        /// <summary>
        /// Maximum number of distinct hosts <see cref="RequestsByHost"/> tracks by name (100). Requests to
        /// further hosts are counted under <see cref="OtherHostsKey"/>, so the dictionary holds at most
        /// <c>MaxTrackedHosts + 1</c> entries however many hosts are requested (redirect hops included).
        /// </summary>
        public const int MaxTrackedHosts = 100;

        /// <summary>
        /// Key of <see cref="RequestsByHost"/> that counts the requests to hosts beyond the first
        /// <see cref="MaxTrackedHosts"/> distinct hosts. It is not a valid host name, so it never
        /// collides with a tracked host.
        /// </summary>
        public const string OtherHostsKey = "(other)";

        /// <summary>
        /// Request count per host (e.g., "api.example.com" -> 42). The first <see cref="MaxTrackedHosts"/>
        /// distinct hosts are tracked by name; requests to any other host are counted under
        /// <see cref="OtherHostsKey"/>. <see cref="MetricsInterceptor.Reset"/> clears every entry,
        /// including <see cref="OtherHostsKey"/>, and starts the host count again. Entries added or
        /// removed by the caller are outside this bound.
        /// </summary>
        public ConcurrentDictionary<string, long> RequestsByHost { get; } =
            new ConcurrentDictionary<string, long>();

        /// <summary>
        /// Request count per HTTP status code (e.g., 200 -> 100, 404 -> 5).
        /// </summary>
        public ConcurrentDictionary<int, long> RequestsByStatusCode { get; } =
            new ConcurrentDictionary<int, long>();
    }

    /// <summary>
    /// A point-in-time copy of the <see cref="HttpMetrics"/> counters, returned by
    /// <see cref="HttpMetrics.Snapshot"/>.
    /// </summary>
    public readonly struct HttpMetricsSnapshot
    {
        /// <summary>Creates a snapshot with the given values.</summary>
        public HttpMetricsSnapshot(
            long totalRequests,
            long successfulRequests,
            long failedRequests,
            long totalBytesReceived,
            long totalBytesSent,
            double averageResponseTimeMs)
        {
            TotalRequests = totalRequests;
            SuccessfulRequests = successfulRequests;
            FailedRequests = failedRequests;
            TotalBytesReceived = totalBytesReceived;
            TotalBytesSent = totalBytesSent;
            AverageResponseTimeMs = averageResponseTimeMs;
        }

        /// <summary>Requests dispatched (redirect and retry hops included).</summary>
        public long TotalRequests { get; }

        /// <summary>Requests that completed with a 2xx/3xx status.</summary>
        public long SuccessfulRequests { get; }

        /// <summary>Requests that failed or completed with a status outside 2xx/3xx.</summary>
        public long FailedRequests { get; }

        /// <summary>Response body bytes received.</summary>
        public long TotalBytesReceived { get; }

        /// <summary>Request body bytes sent.</summary>
        public long TotalBytesSent { get; }

        /// <summary>Mean response time in milliseconds of the completed requests; 0 when none has completed.</summary>
        public double AverageResponseTimeMs { get; }
    }
}
