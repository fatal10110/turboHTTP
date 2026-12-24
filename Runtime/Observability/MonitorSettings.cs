using System;
using System.Threading;
using TurboHTTP.Core;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Capture configuration of one <see cref="MonitorCaptureStore"/> (#1057, #1605): switches, viewers,
    /// redaction, hooks and size limits. Every field is read and written through
    /// <see cref="Volatile"/> or <see cref="Interlocked"/>; nothing here takes a lock.
    /// </summary>
    internal sealed class MonitorSettings
    {
        private const int DefaultMaxCaptureSizeBytes = 5 * 1024 * 1024; // 5 MB
        private const int DefaultBinaryPreviewBytes = 64 * 1024; // 64 KB
        private const long DefaultMaxTotalCaptureBytes = 32L * 1024 * 1024; // 32 MB
        private const long MinTotalCaptureBytes = 1024;

        private int _captureEnabled = 1;
        private int _captureWithoutViewer;
        private int _viewerCount;
        private RedactionPolicy _redactionPolicy = RedactionPolicy.Default;
        private Func<string, string, string> _headerValueTransform;
        private Action<string> _diagnosticLogger;
        private int _maxCaptureSizeBytes = DefaultMaxCaptureSizeBytes;
        private int _binaryPreviewBytes = DefaultBinaryPreviewBytes;
        // Interlocked: a 64-bit field must not tear on 32-bit IL2CPP targets.
        private long _maxTotalCaptureBytes = DefaultMaxTotalCaptureBytes;

        internal bool CaptureEnabled
        {
            get => Volatile.Read(ref _captureEnabled) == 1;
            set => Volatile.Write(ref _captureEnabled, value ? 1 : 0);
        }

        internal bool CaptureWithoutViewer
        {
            get => Volatile.Read(ref _captureWithoutViewer) == 1;
            set => Volatile.Write(ref _captureWithoutViewer, value ? 1 : 0);
        }

        internal int ViewerCount => Volatile.Read(ref _viewerCount);

        internal bool IsCapturing => CaptureEnabled && (ViewerCount > 0 || CaptureWithoutViewer);

        internal RedactionPolicy RedactionPolicy
        {
            get => Volatile.Read(ref _redactionPolicy);
            set => Volatile.Write(ref _redactionPolicy, value ?? RedactionPolicy.Default);
        }

        internal Func<string, string, string> HeaderValueTransform
        {
            get => Volatile.Read(ref _headerValueTransform);
            set => Volatile.Write(ref _headerValueTransform, value);
        }

        internal Action<string> DiagnosticLogger
        {
            get => Volatile.Read(ref _diagnosticLogger);
            set => Volatile.Write(ref _diagnosticLogger, value);
        }

        internal int MaxCaptureSizeBytes
        {
            get => Volatile.Read(ref _maxCaptureSizeBytes);
            set => Volatile.Write(ref _maxCaptureSizeBytes, Math.Max(0, value));
        }

        internal int BinaryPreviewBytes
        {
            get => Volatile.Read(ref _binaryPreviewBytes);
            set => Volatile.Write(ref _binaryPreviewBytes, Math.Max(0, value));
        }

        /// <summary>
        /// The history and in-flight budget. Setting it does not evict; <see cref="MonitorCaptureStore"/>
        /// asks <see cref="MonitorHistoryStore.EvictToBudget"/> afterwards.
        /// </summary>
        internal long MaxTotalCaptureBytes
        {
            get => Interlocked.Read(ref _maxTotalCaptureBytes);
            set => Interlocked.Exchange(ref _maxTotalCaptureBytes, Math.Max(MinTotalCaptureBytes, value));
        }

        internal IDisposable AttachViewer()
        {
            Interlocked.Increment(ref _viewerCount);
            return new ViewerHandle(this);
        }

        /// <summary>Snapshot limit of a body classified as binary or not.</summary>
        internal int GetBodyCaptureLimit(bool isBinary)
        {
            var limit = isBinary ? BinaryPreviewBytes : MaxCaptureSizeBytes;
            return Math.Min(limit, GetBudgetBodyLimit());
        }

        /// <summary>
        /// Live buffering limit of a response before its first bytes are seen: the binary preview for a
        /// binary Content-Type (the same <see cref="MonitorBinaryContent"/> table the stored event uses),
        /// else the text limit; never below the detection sample.
        /// </summary>
        internal int GetResponseBufferLimit(HttpHeaders headers = null)
        {
            var liveCaptureLimit = MonitorBinaryContent.HasBinaryContentType(headers)
                ? BinaryPreviewBytes
                : Math.Max(MaxCaptureSizeBytes, BinaryPreviewBytes);
            liveCaptureLimit = Math.Min(liveCaptureLimit, GetBudgetBodyLimit());
            return Math.Max(liveCaptureLimit, MonitorBinaryContent.DetectionSampleBytes);
        }

        /// <summary><see cref="GetResponseBufferLimit"/> of the settings behind the static API.</summary>
        internal static int GetBufferedResponseCaptureLimit(HttpHeaders headers = null)
            => MonitorCaptureStore.Default.Settings.GetResponseBufferLimit(headers);

        // Live limit once a streamed body's first bytes look binary (#1055): the event keeps at most
        // BinaryPreviewBytes of it, so buffering more would only be dropped at snapshot time.
        internal int GetBufferedBinaryCaptureLimit()
        {
            return Math.Max(GetBodyCaptureLimit(isBinary: true), MonitorBinaryContent.DetectionSampleBytes);
        }

        // Each body may use at most a quarter of the total budget, so one event cannot take the whole
        // history and its two bodies plus URL/headers normally fit the budget.
        private int GetBudgetBodyLimit()
        {
            var quarter = MaxTotalCaptureBytes / 4;
            return quarter > int.MaxValue ? int.MaxValue : (int)quarter;
        }

        private sealed class ViewerHandle : IDisposable
        {
            private readonly MonitorSettings _settings;
            private int _disposed;

            internal ViewerHandle(MonitorSettings settings)
            {
                _settings = settings;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Decrement(ref _settings._viewerCount);
            }
        }
    }
}
