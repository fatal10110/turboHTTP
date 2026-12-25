#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Interceptor that captures request/response snapshots for the Editor monitor.
    /// </summary>
    /// <remarks>
    /// The static members are the settings and history shared by every interceptor created without a
    /// <see cref="MonitorCaptureStore"/>; an interceptor created with one uses only that store. The rest of
    /// these remarks describes the shared ones.
    /// <para>
    /// Capture is off unless <see cref="CaptureEnabled"/> is set and either a viewer is attached
    /// (<see cref="AttachViewer"/>, done by the HTTP Monitor window while it is open) or
    /// <see cref="CaptureWithoutViewer"/> is set. Captured data is redacted at capture time with
    /// <see cref="RedactionPolicy"/> and history is bounded by <see cref="HistoryCapacity"/> entries
    /// and <see cref="MaxTotalCaptureBytes"/> bytes.
    /// </para>
    /// </remarks>
    public sealed class MonitorInterceptor : IHttpInterceptor
    {
        // The static API below forwards to MonitorCaptureStore.Default (#1605). A store groups the parts of one
        // capture scope (#1057): configuration (MonitorSettings), the history ring and capture budget
        // (MonitorHistoryStore), event publication and the throttled capture-failure log.
        private readonly MonitorCaptureStore _store;

        /// <summary>
        /// Creates an interceptor that captures with the process-wide settings and history of the static
        /// members, which the Editor's HTTP Monitor window shows.
        /// </summary>
        public MonitorInterceptor()
            : this(MonitorCaptureStore.Default)
        {
        }

        /// <summary>
        /// Creates an interceptor that captures with the settings and into the history of
        /// <paramref name="store"/>. The static members, and so the HTTP Monitor window, do not apply to it.
        /// </summary>
        /// <param name="store">The store; several interceptors may share one.</param>
        /// <exception cref="ArgumentNullException"><paramref name="store"/> is <c>null</c>.</exception>
        public MonitorInterceptor(MonitorCaptureStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <summary>
        /// Raised when history changes. Null payload means structural update (for example clear).
        /// Thread safety: event invocation is thread-safe (per-handler isolation).
        /// Subscription/unsubscription should occur on the main thread.
        /// </summary>
        public static event Action<HttpMonitorEvent> OnRequestCaptured
        {
            add => MonitorCaptureStore.Default.OnRequestCaptured += value;
            remove => MonitorCaptureStore.Default.OnRequestCaptured -= value;
        }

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
            get => MonitorCaptureStore.Default.Settings.HeaderValueTransform;
            set => MonitorCaptureStore.Default.Settings.HeaderValueTransform = value;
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
            get => MonitorCaptureStore.Default.Settings.DiagnosticLogger;
            set => MonitorCaptureStore.Default.Settings.DiagnosticLogger = value;
        }

        /// <summary>
        /// Master switch (the "Enable HTTP Monitor" preference). Capture also needs an attached viewer
        /// or <see cref="CaptureWithoutViewer"/>; see <see cref="IsCapturing"/>.
        /// </summary>
        public static bool CaptureEnabled
        {
            get => MonitorCaptureStore.Default.Settings.CaptureEnabled;
            set => MonitorCaptureStore.Default.Settings.CaptureEnabled = value;
        }

        /// <summary>
        /// Opt-in: capture while no viewer is attached (no HTTP Monitor window open). Default <c>false</c>.
        /// </summary>
        public static bool CaptureWithoutViewer
        {
            get => MonitorCaptureStore.Default.Settings.CaptureWithoutViewer;
            set => MonitorCaptureStore.Default.Settings.CaptureWithoutViewer = value;
        }

        /// <summary>Number of attached viewers (open HTTP Monitor windows).</summary>
        public static int ViewerCount => MonitorCaptureStore.Default.Settings.ViewerCount;

        /// <summary>
        /// Whether requests are captured now: <see cref="CaptureEnabled"/> and (a viewer is attached
        /// or <see cref="CaptureWithoutViewer"/>). When <c>false</c> the interceptor adds no per-request work.
        /// </summary>
        public static bool IsCapturing => MonitorCaptureStore.Default.Settings.IsCapturing;

        /// <summary>
        /// Registers a viewer (for example the HTTP Monitor window in <c>OnEnable</c>). Capture runs while
        /// at least one viewer is attached. Dispose the returned handle to detach; disposing twice is a no-op.
        /// </summary>
        public static IDisposable AttachViewer() => MonitorCaptureStore.Default.Settings.AttachViewer();

        /// <summary>
        /// Redaction applied at capture time to URLs (query values, user-info) and header values: the request
        /// half is captured when the request enters the interceptor, the response half when it completes.
        /// While the policy <see cref="Observability.RedactionPolicy.IsEnabled"/>, sensitive fields of JSON and
        /// <c>application/x-www-form-urlencoded</c> bodies (passwords, tokens, client secrets; the RecordReplay
        /// field list) are replaced too, and a JSON or form body that cannot be parsed (truncated, malformed,
        /// still content-coded) is kept only as the placeholder. So is a body of any kind, an image for example,
        /// that names no media type and still carries a content coding (#1891).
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
            get => MonitorCaptureStore.Default.Settings.RedactionPolicy;
            set => MonitorCaptureStore.Default.Settings.RedactionPolicy = value;
        }

        /// <summary>
        /// Budget for the bytes held by the capture history (bodies plus an estimate of URL and header
        /// strings). Oldest entries are evicted to stay within it, each captured body is truncated to a
        /// quarter of it, and an event that still exceeds it (huge headers) is not stored. Minimum 1 KB; default 32 MB.
        /// </summary>
        public static long MaxTotalCaptureBytes
        {
            get => MonitorCaptureStore.Default.Settings.MaxTotalCaptureBytes;
            set => MonitorCaptureStore.Default.MaxTotalCaptureBytes = value;
        }

        /// <summary>Bytes currently held by the capture history (see <see cref="MaxTotalCaptureBytes"/>).</summary>
        public static long TotalCapturedBytes => MonitorCaptureStore.Default.History.TotalBytes;

        public static int HistoryCount => MonitorCaptureStore.Default.History.Count;

        public static int HistoryCapacity
        {
            get => MonitorCaptureStore.Default.History.Capacity;
            set => MonitorCaptureStore.Default.History.Capacity = value;
        }

        public static int MaxCaptureSizeBytes
        {
            get => MonitorCaptureStore.Default.Settings.MaxCaptureSizeBytes;
            set => MonitorCaptureStore.Default.Settings.MaxCaptureSizeBytes = value;
        }

        public static int BinaryPreviewBytes
        {
            get => MonitorCaptureStore.Default.Settings.BinaryPreviewBytes;
            set => MonitorCaptureStore.Default.Settings.BinaryPreviewBytes = value;
        }

        public static void GetHistorySnapshot(List<HttpMonitorEvent> buffer)
        {
            MonitorCaptureStore.Default.GetHistorySnapshot(buffer);
        }

        public static void ClearHistory()
        {
            MonitorCaptureStore.Default.ClearHistory();
        }

        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            var store = _store;
            return (request, handler, context, cancellationToken) =>
            {
                if (!store.Settings.IsCapturing)
                    return next(request, handler, context, cancellationToken);

                return next(
                    request,
                    new MonitorHandler(handler, request, store),
                    context,
                    cancellationToken);
            };
        }

        /// <summary>
        /// Bytes currently buffered by response captures whose event is not built yet.
        /// </summary>
        internal static long InFlightCaptureBytes => MonitorCaptureStore.Default.History.InFlightCaptureBytes;

        /// <summary>
        /// Timeline value redaction shared by capture and the Editor export; see
        /// <see cref="MonitorEventBuilder.RedactTimelineValue"/>.
        /// </summary>
        internal static string RedactTimelineValue(RedactionPolicy redactionPolicy, string key, string value)
        {
            return MonitorEventBuilder.RedactTimelineValue(redactionPolicy, key, value);
        }
    }
}
