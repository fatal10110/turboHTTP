using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Observability
{
    internal sealed class MonitorHandler : IHttpHandler
    {
        private readonly IHttpHandler _inner;
        // Captured in the constructor, while the request is live: a client-created request is disposed
        // once streamed headers arrive, before the body-dispose callback runs CaptureOnce (#1053).
        private readonly MonitorInterceptor.RequestCapture _request;
        private readonly Action<ReadOnlyMemory<byte>> _onObservedChunkRead;
        private readonly Action<ObservedResponseBodyCompletion> _onObservedBodyDispose;
        private readonly Action _onObservedBodyAbort;

        // Serialises CaptureBody against the end of CaptureOnce: a chunk read that races the error path
        // (OnResponseError, or a throwing inner OnResponseStartAsync) must not buffer into, or reserve
        // in-flight bytes for, a capture that already completed (#1055). Uncontended on the normal paths;
        // nothing is awaited while it is held.
        private readonly object _captureLock = new object();

        private int _statusCode;
        private HttpHeaders _headers;
        private SegmentedBuffer _responseBody;
        private int _bufferedCaptureLimit;
        private int _bufferedResponseBytes;
        // In-flight bytes reserved through MonitorInterceptor.ReserveInFlightCaptureBytes and not yet
        // released. Released once: by CaptureOnce, or earlier by an abort (a dropped streamed response is
        // aborted from its finalizer and never disposed, so CaptureOnce would not run for it).
        private int _reservedCaptureBytes;
        private long _totalResponseBytes;
        private bool _responseBodyWasTruncated;
        private bool _responseBodySniffedBinary;
        private bool _responseCaptureStopped;
        private int _captureCompleted;
        private RequestContext _responseContext;

        internal MonitorHandler(IHttpHandler inner, UHttpRequest request)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            if (request == null)
                throw new ArgumentNullException(nameof(request));
            _request = MonitorInterceptor.CaptureRequest(request);
            _onObservedChunkRead = CaptureBody;
            _onObservedBodyDispose = OnObservedBodyDispose;
            _onObservedBodyAbort = OnObservedBodyAbort;
        }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
            _inner.OnRequestStart(request, context);
        }

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            _statusCode = statusCode;
            _headers = headers?.Clone() ?? new HttpHeaders();
            _responseContext = context;
            _bufferedCaptureLimit = MonitorInterceptor.GetBufferedResponseCaptureLimit(headers);
            _bufferedResponseBytes = 0;
            _totalResponseBytes = 0;
            _responseBodyWasTruncated = false;
            _responseBodySniffedBinary = false;
            _responseCaptureStopped = false;
            var finalizeOnReturn = true;
            var bodyToForward = body;

            if (body != null)
            {
                if (body.TryGetBufferedData(out var buffered))
                {
                    CaptureBody(buffered);
                }
                else
                {
                    finalizeOnReturn = false;
                    bodyToForward = new ObservedResponseBodySource(
                        body,
                        _onObservedChunkRead,
                        _onObservedBodyDispose,
                        _onObservedBodyAbort);
                }
            }

            try
            {
                await _inner.OnResponseStartAsync(statusCode, headers, bodyToForward, context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                CaptureOnce(context, ex);
                throw;
            }

            if (finalizeOnReturn)
                CaptureOnce(context, exception: null);
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            try
            {
                _inner.OnResponseError(error, context);
            }
            finally
            {
                CaptureOnce(context, error);
            }
        }

        private void CaptureBody(ReadOnlyMemory<byte> chunkMemory)
        {
            var chunk = chunkMemory.Span;
            if (chunk.IsEmpty)
                return;

            lock (_captureLock)
            {
                if (Volatile.Read(ref _captureCompleted) != 0)
                    return;

                var offset = _totalResponseBytes;
                _totalResponseBytes += chunk.Length;

                // Sniff the first BinaryDetectionSampleBytes of the body as they arrive (#1055), with the same
                // NUL test the event snapshot applies, so a binary body without a binary Content-Type buffers
                // only its preview instead of up to MaxCaptureSizeBytes.
                if (!_responseBodySniffedBinary && offset < MonitorInterceptor.BinaryDetectionSampleBytes)
                {
                    var sampleLength = (int)Math.Min(chunk.Length, MonitorInterceptor.BinaryDetectionSampleBytes - offset);
                    if (chunk.Slice(0, sampleLength).IndexOf((byte)0) >= 0)
                    {
                        _responseBodySniffedBinary = true;
                        _bufferedCaptureLimit = Math.Min(
                            _bufferedCaptureLimit,
                            MonitorInterceptor.GetBufferedBinaryCaptureLimit());
                    }
                }

                if (!_responseCaptureStopped && _bufferedResponseBytes < _bufferedCaptureLimit)
                {
                    var wanted = Math.Min(chunk.Length, _bufferedCaptureLimit - _bufferedResponseBytes);
                    // In-flight bytes count against MaxTotalCaptureBytes across all captures in progress.
                    // A short grant stops buffering for good, so the captured bytes stay a prefix of the body.
                    var granted = MonitorInterceptor.ReserveInFlightCaptureBytes(wanted);
                    if (granted < wanted)
                        _responseCaptureStopped = true;

                    if (granted > 0)
                    {
                        if (_responseBody == null)
                            _responseBody = new SegmentedBuffer();

                        _reservedCaptureBytes += granted;
                        _responseBody.Write(chunk.Slice(0, granted));
                        _bufferedResponseBytes += granted;
                    }
                }

                if (_totalResponseBytes > _bufferedResponseBytes)
                    _responseBodyWasTruncated = true;
            }
        }

        private void OnObservedBodyDispose(ObservedResponseBodyCompletion completion)
        {
            if (!completion.CompletedNaturally)
                _responseBodyWasTruncated = _bufferedResponseBytes > 0 || _totalResponseBytes > 0;

            CaptureOnce(_responseContext, completion.Error);
        }

        // The observed body was aborted (read failure, cancellation, or a dropped response's finalizer). Its
        // dispose callback may never run, so the in-flight reservation is released now and buffering stops;
        // the prefix already buffered stays for CaptureOnce if the body is still disposed later.
        private void OnObservedBodyAbort()
        {
            lock (_captureLock)
            {
                _responseCaptureStopped = true;
                MonitorInterceptor.ReleaseInFlightCaptureBytes(_reservedCaptureBytes);
                _reservedCaptureBytes = 0;
            }
        }

        private void CaptureOnce(RequestContext context, Exception exception)
        {
            if (Interlocked.Exchange(ref _captureCompleted, 1) != 0)
                return;

            lock (_captureLock)
            {
                try
                {
                    var body = _responseBody != null
                        ? _responseBody.AsSequence()
                        : ReadOnlySequence<byte>.Empty;
                    MonitorInterceptor.Capture(
                        _request,
                        _statusCode,
                        _headers,
                        body,
                        _totalResponseBytes > int.MaxValue ? int.MaxValue : (int)_totalResponseBytes,
                        _responseBodyWasTruncated,
                        context,
                        exception);
                }
                finally
                {
                    _responseBody?.Dispose();
                    _responseBody = null;
                    MonitorInterceptor.ReleaseInFlightCaptureBytes(_reservedCaptureBytes);
                    _reservedCaptureBytes = 0;
                    _bufferedCaptureLimit = 0;
                    _bufferedResponseBytes = 0;
                    _totalResponseBytes = 0;
                    _responseBodyWasTruncated = false;
                    _responseBodySniffedBinary = false;
                    _responseCaptureStopped = false;
                }
            }
        }
    }
}
