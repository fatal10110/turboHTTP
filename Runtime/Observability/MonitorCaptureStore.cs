#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Capture settings and history of one or more <see cref="MonitorInterceptor"/> instances, separate from
    /// the process-wide ones behind the static <see cref="MonitorInterceptor"/> API. Give each
    /// <see cref="UHttpClient"/> its own store to capture with different limits, redaction or header
    /// transform, or into a different history.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A new store starts with the same defaults as the static API: redaction on
    /// (<see cref="Observability.RedactionPolicy.Default"/>), 5 MB per body, a 64 KB binary preview, 1000
    /// entries and 32 MB in total. It never reads or changes the static settings, and each store has its own
    /// byte budget, so the memory bound of a process is the sum over its stores. A store captures while
    /// <see cref="CaptureEnabled"/> is <c>true</c>, with no viewer attached: passing one to an interceptor is
    /// the opt-in.
    /// </para>
    /// <para>
    /// The Editor's HTTP Monitor window shows only the static history. A client whose interceptors include any
    /// <see cref="MonitorInterceptor"/> gets no automatic one in the Editor, so a client that captures only
    /// into its own store does not appear in the window, and its requests are not copied into the shared
    /// history under another redaction policy.
    /// </para>
    /// <para>
    /// Thread-safe: every member may be used from any thread while requests are captured. A changed setting
    /// applies to later captures; the request half of a request in flight is already captured. The policy and
    /// the transform redact at capture time and do not rewrite stored events.
    /// </para>
    /// </remarks>
    public sealed class MonitorCaptureStore
    {
        // The instance behind the static MonitorInterceptor API and the Editor window. Unlike a store an
        // application creates, it needs an attached viewer (or CaptureWithoutViewer) to capture.
        internal static readonly MonitorCaptureStore Default = new MonitorCaptureStore(captureWithoutViewer: false);

        private static readonly TimeSpan CaptureErrorLogCooldown = TimeSpan.FromSeconds(30);

        // Owns the two throttle fields below.
        private readonly object _captureErrorLogLock = new object();
        private long _nextCaptureErrorLogUtcTicks = DateTime.MinValue.Ticks;
        private int _suppressedCaptureErrorCount;

        /// <summary>
        /// Creates a store with the default settings (redaction on) and an empty history.
        /// </summary>
        public MonitorCaptureStore()
            : this(captureWithoutViewer: true)
        {
        }

        private MonitorCaptureStore(bool captureWithoutViewer)
        {
            Settings = new MonitorSettings { CaptureWithoutViewer = captureWithoutViewer };
            History = new MonitorHistoryStore(Settings);
        }

        internal MonitorSettings Settings { get; }

        internal MonitorHistoryStore History { get; }

        /// <summary>
        /// Raised when this store's history changes. A <c>null</c> payload means a structural update (for
        /// example <see cref="ClearHistory"/>). Handlers run on the thread that completed the request, and an
        /// exception from one is logged and does not reach the request or the other handlers.
        /// </summary>
        public event Action<HttpMonitorEvent> OnRequestCaptured;

        /// <summary>
        /// Whether requests are captured into this store. Default <c>true</c>. When <c>false</c> the
        /// interceptor adds no per-request work.
        /// </summary>
        public bool CaptureEnabled
        {
            get => Settings.CaptureEnabled;
            set => Settings.CaptureEnabled = value;
        }

        /// <summary>
        /// Redaction applied at capture time to URLs, header values, JSON and form bodies, error text and
        /// timeline values, as described at <see cref="MonitorInterceptor.RedactionPolicy"/>. Default
        /// <see cref="Observability.RedactionPolicy.Default"/>; setting <c>null</c> restores it. Opt out
        /// explicitly with <see cref="Observability.RedactionPolicy.None"/>.
        /// </summary>
        public RedactionPolicy RedactionPolicy
        {
            get => Settings.RedactionPolicy;
            set => Settings.RedactionPolicy = value;
        }

        /// <summary>
        /// Optional transform of captured header values. It runs after <see cref="RedactionPolicy"/> and
        /// receives the header name and the already-redacted value, so it can only mask further. A throwing
        /// transform leaves the redacted value in place. Default <c>null</c>.
        /// </summary>
        public Func<string, string, string> HeaderValueTransform
        {
            get => Settings.HeaderValueTransform;
            set => Settings.HeaderValueTransform = value;
        }

        /// <summary>
        /// Optional sink for this store's throttled capture-failure logs. When <c>null</c> (the default) they
        /// go to the TurboHTTP diagnostics sink (<see cref="TurboHttpDiagnostics.SetSink"/>). Messages carry
        /// exception type names only.
        /// </summary>
        public Action<string> DiagnosticLogger
        {
            get => Settings.DiagnosticLogger;
            set => Settings.DiagnosticLogger = value;
        }

        /// <summary>
        /// Largest captured copy of a text body, in bytes; a longer body is stored truncated. Negative values
        /// become 0. Default 5 MB.
        /// </summary>
        public int MaxCaptureSizeBytes
        {
            get => Settings.MaxCaptureSizeBytes;
            set => Settings.MaxCaptureSizeBytes = value;
        }

        /// <summary>
        /// Largest captured copy of a binary body, in bytes. Negative values become 0. Default 64 KB.
        /// </summary>
        public int BinaryPreviewBytes
        {
            get => Settings.BinaryPreviewBytes;
            set => Settings.BinaryPreviewBytes = value;
        }

        /// <summary>
        /// Budget for the bytes held by this store's history (bodies plus an estimate of URL and header
        /// strings), and separately for the response bytes its captures in progress buffer. Oldest entries are
        /// evicted to stay within it, each captured body is truncated to a quarter of it, and an event that
        /// still exceeds it is not stored. Minimum 1 KB; default 32 MB.
        /// </summary>
        public long MaxTotalCaptureBytes
        {
            get => Settings.MaxTotalCaptureBytes;
            set
            {
                Settings.MaxTotalCaptureBytes = value;
                History.EvictToBudget();
            }
        }

        /// <summary>Bytes currently held by this store's history (see <see cref="MaxTotalCaptureBytes"/>).</summary>
        public long TotalCapturedBytes => History.TotalBytes;

        /// <summary>
        /// Most entries the history keeps; the oldest are evicted first. Values below 1 become 1. Default 1000.
        /// </summary>
        public int HistoryCapacity
        {
            get => History.Capacity;
            set => History.Capacity = value;
        }

        /// <summary>Number of entries in the history.</summary>
        public int HistoryCount => History.Count;

        /// <summary>
        /// Copies the stored events, oldest first, into <paramref name="buffer"/>, which is cleared first.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> is <c>null</c>.</exception>
        public void GetHistorySnapshot(List<HttpMonitorEvent> buffer)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            History.CopyTo(buffer);
        }

        /// <summary>Removes every stored event and raises <see cref="OnRequestCaptured"/> with <c>null</c>.</summary>
        public void ClearHistory()
        {
            History.Clear();
            ResetCaptureFailureThrottle();
            PublishEvent(null);
        }

        /// <summary>
        /// Captures the request half of a monitor event while <paramref name="request"/> is live. A
        /// client-created request is disposed once a streamed response's headers arrive, before its body
        /// completes, so the event must never read the request at completion (#1053). Headers and the URL
        /// are redacted here with the current <see cref="RedactionPolicy"/>; the buffered body is copied
        /// (bounded by the capture limits), so nothing references the request or its leased buffer.
        /// Returns <c>null</c> after logging when the capture itself fails; the request is never affected.
        /// </summary>
        internal MonitorEventBuilder.RequestCapture CaptureRequest(UHttpRequest request)
        {
            try
            {
                return MonitorEventBuilder.BuildRequestCapture(this, request);
            }
            catch (Exception captureEx)
            {
                LogCaptureFailure(captureEx);
                return null;
            }
        }

        internal void Capture(
            MonitorEventBuilder.RequestCapture request,
            int statusCode,
            HttpHeaders responseHeaders,
            ReadOnlySequence<byte> responseBody,
            int originalResponseBodySize,
            bool responseBodyWasTruncated,
            RequestContext context,
            Exception exception)
        {
            try
            {
                var monitorEvent = MonitorEventBuilder.BuildEvent(
                    this,
                    request,
                    statusCode,
                    responseHeaders,
                    responseBody,
                    originalResponseBodySize,
                    responseBodyWasTruncated,
                    context,
                    exception);
                if (History.TryStore(monitorEvent))
                    PublishEvent(monitorEvent);
            }
            catch (Exception captureEx)
            {
                LogCaptureFailure(captureEx);
            }
        }

        private void PublishEvent(HttpMonitorEvent monitorEvent)
        {
            var handlers = OnRequestCaptured;
            if (handlers == null)
            {
                return;
            }

            foreach (Action<HttpMonitorEvent> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(monitorEvent);
                }
                catch (Exception ex)
                {
                    LogCaptureFailure(ex);
                }
            }
        }

        /// <summary>
        /// Reports a capture failure through <see cref="DiagnosticLogger"/> (or the TurboHTTP diagnostics
        /// sink), at most once per cooldown with a count of the suppressed ones. Never throws.
        /// </summary>
        internal void LogCaptureFailure(Exception ex)
        {
            if (ex == null)
            {
                return;
            }

            bool shouldLog = false;
            int suppressedCount = 0;

            lock (_captureErrorLogLock)
            {
                var now = DateTime.UtcNow;
                var nextCaptureErrorLogUtc = new DateTime(_nextCaptureErrorLogUtcTicks, DateTimeKind.Utc);
                if (now >= nextCaptureErrorLogUtc)
                {
                    shouldLog = true;
                    suppressedCount = _suppressedCaptureErrorCount;
                    _suppressedCaptureErrorCount = 0;
                    _nextCaptureErrorLogUtcTicks = (now + CaptureErrorLogCooldown).Ticks;
                }
                else
                {
                    _suppressedCaptureErrorCount++;
                }
            }

            if (!shouldLog)
            {
                return;
            }

            // Type names only: exception text can carry URLs, header values or body fragments (#1056).
            var message = "[TurboHTTP][Monitor] Capture failure (" + TurboDiagnostics.Describe(ex) + ")";
            if (suppressedCount > 0)
            {
                message += $" (suppressed {suppressedCount} similar failures)";
            }

            var logger = DiagnosticLogger;
            if (logger == null)
            {
                TurboDiagnostics.Log(message);
                return;
            }

            try
            {
                logger(message);
            }
            catch
            {
                // Diagnostics path must never throw back into request processing.
            }
        }

        private void ResetCaptureFailureThrottle()
        {
            lock (_captureErrorLogLock)
            {
                _nextCaptureErrorLogUtcTicks = DateTime.MinValue.Ticks;
                _suppressedCaptureErrorCount = 0;
            }
        }
    }
}
