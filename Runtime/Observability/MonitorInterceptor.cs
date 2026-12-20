#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Interceptor that captures request/response snapshots for the Editor monitor.
    /// </summary>
    /// <remarks>
    /// Capture is off unless <see cref="CaptureEnabled"/> is set and either a viewer is attached
    /// (<see cref="AttachViewer"/>, done by the HTTP Monitor window while it is open) or
    /// <see cref="CaptureWithoutViewer"/> is set. Captured data is redacted at capture time with
    /// <see cref="RedactionPolicy"/> and history is bounded by <see cref="HistoryCapacity"/> entries
    /// and <see cref="MaxTotalCaptureBytes"/> bytes.
    /// </remarks>
    public sealed class MonitorInterceptor : IHttpInterceptor
    {
        // The static API below is a facade (#1057): configuration lives in MonitorSettings, the history
        // ring and capture budget in MonitorHistoryStore, event construction in MonitorEventBuilder, and
        // binary classification in MonitorBinaryContent. This type keeps the capture entry points, event
        // publication and the throttled capture-failure log.
        private static readonly TimeSpan CaptureErrorLogCooldown = TimeSpan.FromSeconds(30);

        private static readonly object CaptureErrorLogLock = new object();
        private static long _nextCaptureErrorLogUtcTicks = DateTime.MinValue.Ticks;
        private static int _suppressedCaptureErrorCount;

        /// <summary>
        /// Raised when history changes. Null payload means structural update (for example clear).
        /// Thread safety: event invocation is thread-safe (per-handler isolation).
        /// Subscription/unsubscription should occur on the main thread.
        /// </summary>
        public static event Action<HttpMonitorEvent> OnRequestCaptured;

        /// <summary>
        /// Optional hook for value-level header transformations of captured headers.
        /// Disabled by default. Thread-safe: subscription/unsubscription may occur on any thread.
        /// </summary>
        /// <remarks>
        /// Order: the hook runs after <see cref="RedactionPolicy"/>, which stays the one redaction path. It
        /// receives the header name and the already-redacted value, so it cannot reveal a value the policy
        /// masked, and it can only mask further. A throwing hook leaves the policy-redacted value in place
        /// and the failure is reported like any capture failure (see <see cref="DiagnosticLogger"/>).
        /// </remarks>
        public static Func<string, string, string> HeaderValueTransform
        {
            get => MonitorSettings.HeaderValueTransform;
            set => MonitorSettings.HeaderValueTransform = value;
        }

        /// <summary>
        /// Optional diagnostics sink used for throttled capture-failure logs.
        /// </summary>
        /// <remarks>
        /// When <c>null</c> (the default), capture failures go to the TurboHTTP diagnostics sink
        /// (<see cref="TurboHttpDiagnostics.SetSink"/>). Messages carry the exception type names only, never
        /// the exception text, which can hold URLs or header values.
        /// </remarks>
        public static Action<string> DiagnosticLogger
        {
            get => MonitorSettings.DiagnosticLogger;
            set => MonitorSettings.DiagnosticLogger = value;
        }

        /// <summary>
        /// Master switch (the "Enable HTTP Monitor" preference). Capture also needs an attached viewer
        /// or <see cref="CaptureWithoutViewer"/>; see <see cref="IsCapturing"/>.
        /// </summary>
        public static bool CaptureEnabled
        {
            get => MonitorSettings.CaptureEnabled;
            set => MonitorSettings.CaptureEnabled = value;
        }

        /// <summary>
        /// Opt-in: capture while no viewer is attached (no HTTP Monitor window open). Default <c>false</c>.
        /// </summary>
        public static bool CaptureWithoutViewer
        {
            get => MonitorSettings.CaptureWithoutViewer;
            set => MonitorSettings.CaptureWithoutViewer = value;
        }

        /// <summary>Number of attached viewers (open HTTP Monitor windows).</summary>
        public static int ViewerCount => MonitorSettings.ViewerCount;

        /// <summary>
        /// Whether requests are captured now: <see cref="CaptureEnabled"/> and (a viewer is attached
        /// or <see cref="CaptureWithoutViewer"/>). When <c>false</c> the interceptor adds no per-request work.
        /// </summary>
        public static bool IsCapturing => MonitorSettings.IsCapturing;

        /// <summary>
        /// Registers a viewer (for example the HTTP Monitor window in <c>OnEnable</c>). Capture runs while
        /// at least one viewer is attached. Dispose the returned handle to detach; disposing twice is a no-op.
        /// </summary>
        public static IDisposable AttachViewer() => MonitorSettings.AttachViewer();

        /// <summary>
        /// Redaction applied at capture time to URLs (query values, user-info) and header values: the request
        /// half is captured when the request enters the interceptor, the response half when it completes.
        /// While the policy <see cref="Observability.RedactionPolicy.IsEnabled"/>, sensitive fields of JSON and
        /// <c>application/x-www-form-urlencoded</c> bodies (passwords, tokens, client secrets; the RecordReplay
        /// field list) are replaced too, and a JSON or form body that cannot be parsed (truncated, malformed,
        /// still content-coded) is kept only as the placeholder.
        /// Default <see cref="Observability.RedactionPolicy.Default"/>; setting <c>null</c> restores it.
        /// Opt out explicitly with <see cref="Observability.RedactionPolicy.None"/>.
        /// </summary>
        /// <remarks>
        /// Application code owns this value once it sets it: the Editor preferences apply
        /// "Redact Captured Secrets" on load and when the preference changes, and then only while the active
        /// policy is <see cref="Observability.RedactionPolicy.Default"/> or
        /// <see cref="Observability.RedactionPolicy.None"/>, so they never replace a custom policy (#1014).
        /// </remarks>
        public static RedactionPolicy RedactionPolicy
        {
            get => MonitorSettings.RedactionPolicy;
            set => MonitorSettings.RedactionPolicy = value;
        }

        /// <summary>
        /// Budget for the bytes held by the capture history (bodies plus an estimate of URL and header
        /// strings). Oldest entries are evicted to stay within it, each captured body is truncated to a
        /// quarter of it, and an event that still exceeds it (huge headers) is not stored. Minimum 1 KB; default 32 MB.
        /// </summary>
        public static long MaxTotalCaptureBytes
        {
            get => MonitorSettings.MaxTotalCaptureBytes;
            set
            {
                MonitorSettings.MaxTotalCaptureBytes = value;
                MonitorHistoryStore.EvictToBudget();
            }
        }

        /// <summary>Bytes currently held by the capture history (see <see cref="MaxTotalCaptureBytes"/>).</summary>
        public static long TotalCapturedBytes => MonitorHistoryStore.TotalBytes;

        public static int HistoryCount => MonitorHistoryStore.Count;

        public static int HistoryCapacity
        {
            get => MonitorHistoryStore.Capacity;
            set => MonitorHistoryStore.Capacity = value;
        }

        public static int MaxCaptureSizeBytes
        {
            get => MonitorSettings.MaxCaptureSizeBytes;
            set => MonitorSettings.MaxCaptureSizeBytes = value;
        }

        public static int BinaryPreviewBytes
        {
            get => MonitorSettings.BinaryPreviewBytes;
            set => MonitorSettings.BinaryPreviewBytes = value;
        }

        public static void GetHistorySnapshot(List<HttpMonitorEvent> buffer)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            MonitorHistoryStore.CopyTo(buffer);
        }

        public static void ClearHistory()
        {
            MonitorHistoryStore.Clear();
            ResetCaptureFailureThrottle();
            PublishEvent(null);
        }

        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return (request, handler, context, cancellationToken) =>
            {
                if (!IsCapturing)
                    return next(request, handler, context, cancellationToken);

                return next(
                    request,
                    new MonitorHandler(handler, request),
                    context,
                    cancellationToken);
            };
        }

        /// <summary>
        /// Bytes currently buffered by response captures whose event is not built yet.
        /// </summary>
        internal static long InFlightCaptureBytes => MonitorHistoryStore.InFlightCaptureBytes;

        /// <summary>
        /// Captures the request half of a monitor event while <paramref name="request"/> is live. A
        /// client-created request is disposed once a streamed response's headers arrive, before its body
        /// completes, so the event must never read the request at completion (#1053). Headers and the URL
        /// are redacted here with the current <see cref="RedactionPolicy"/>; the buffered body is copied
        /// (bounded by the capture limits), so nothing references the request or its leased buffer.
        /// Returns <c>null</c> after logging when the capture itself fails; the request is never affected.
        /// </summary>
        internal static MonitorEventBuilder.RequestCapture CaptureRequest(UHttpRequest request)
        {
            try
            {
                return MonitorEventBuilder.BuildRequestCapture(request);
            }
            catch (Exception captureEx)
            {
                LogCaptureFailure(captureEx);
                return null;
            }
        }

        internal static void Capture(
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
                    request,
                    statusCode,
                    responseHeaders,
                    responseBody,
                    originalResponseBodySize,
                    responseBodyWasTruncated,
                    context,
                    exception);
                if (MonitorHistoryStore.TryStore(monitorEvent))
                    PublishEvent(monitorEvent);
            }
            catch (Exception captureEx)
            {
                LogCaptureFailure(captureEx);
            }
        }

        /// <summary>
        /// Timeline value redaction shared by capture and the Editor export; see
        /// <see cref="MonitorEventBuilder.RedactTimelineValue"/>.
        /// </summary>
        internal static string RedactTimelineValue(RedactionPolicy redactionPolicy, string key, string value)
        {
            return MonitorEventBuilder.RedactTimelineValue(redactionPolicy, key, value);
        }

        private static void PublishEvent(HttpMonitorEvent monitorEvent)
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
        internal static void LogCaptureFailure(Exception ex)
        {
            if (ex == null)
            {
                return;
            }

            bool shouldLog = false;
            int suppressedCount = 0;

            lock (CaptureErrorLogLock)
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

        private static void ResetCaptureFailureThrottle()
        {
            lock (CaptureErrorLogLock)
            {
                _nextCaptureErrorLogUtcTicks = DateTime.MinValue.Ticks;
                _suppressedCaptureErrorCount = 0;
            }
        }
    }
}
