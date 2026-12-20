using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Records one <see cref="NetworkQualitySample"/> per request, at the response head: latency is the
    /// time to the head, and the response body is forwarded to the inner handler as it is, never wrapped
    /// (the detector reads only latency, timeout and success, #975). The sample's
    /// <see cref="NetworkQualitySample.TotalDurationMs"/> is therefore the latency, and
    /// <see cref="NetworkQualitySample.BytesTransferred"/> is the request body length plus a body
    /// already buffered in one segment at the head (0 for any other body).
    /// A response with a status line is a successful sample whatever its status (4xx and 5xx are
    /// normal responses, not network failures), and whatever happens after the head: an inner handler
    /// that throws, or an error reported after the head, adds no second sample.
    /// Only a <see cref="UHttpErrorType.Timeout"/> or <see cref="UHttpErrorType.NetworkError"/> before
    /// the head records an unsuccessful sample; any other error type (invalid request, certificate or
    /// TLS negotiation failure, unknown) records no sample at all.
    /// </summary>
    internal sealed class AdaptiveHandler : IHttpHandler
    {
        private readonly IHttpHandler _inner;
        private readonly NetworkQualityDetector _detector;
        private readonly long _requestBytes;
        private readonly TimeSpan _started;

        // 1 once the request's one sample slot is taken (recorded, or claimed without a sample).
        private int _sampleRecorded;

        internal AdaptiveHandler(
            IHttpHandler inner,
            NetworkQualityDetector detector,
            long requestBytes,
            TimeSpan started)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _detector = detector ?? throw new ArgumentNullException(nameof(detector));
            _requestBytes = requestBytes;
            _started = started;
        }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
            _inner.OnRequestStart(request, context);
        }

        public ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            long responseBytes = 0;
            if (body != null && body.TryGetBufferedData(out var buffered))
                responseBytes = buffered.Length;

            // The status line arrived, so the network delivered a response: recorded before the inner
            // handler runs, whose own failure (a decoder, the consumer) is not network evidence.
            RecordSample(context, wasTimeout: false, wasTransportFailure: false, wasSuccess: true, responseBytes);
            return _inner.OnResponseStartAsync(statusCode, headers, body, context);
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            var errorType = error?.HttpError?.Type ?? UHttpErrorType.Unknown;
            if (errorType == UHttpErrorType.Timeout || errorType == UHttpErrorType.NetworkError)
            {
                RecordSample(
                    context,
                    wasTimeout: errorType == UHttpErrorType.Timeout,
                    wasTransportFailure: errorType == UHttpErrorType.NetworkError,
                    wasSuccess: false,
                    responseBytes: 0);
            }
            else
            {
                // Not network evidence (a request the transport rejected locally, a certificate or
                // TLS negotiation failure, a handler or unexpected failure): claim the request's
                // sample slot without a sample.
                Interlocked.Exchange(ref _sampleRecorded, 1);
            }

            _inner.OnResponseError(error, context);
        }

        // One sample per request: an error after the head, or a second error, does not add another.
        private void RecordSample(
            RequestContext context,
            bool wasTimeout,
            bool wasTransportFailure,
            bool wasSuccess,
            long responseBytes)
        {
            if (Interlocked.Exchange(ref _sampleRecorded, 1) != 0)
                return;

            var latencyMs = (context.Elapsed - _started).TotalMilliseconds;
            _detector.AddSample(new NetworkQualitySample(
                latencyMs: latencyMs,
                totalDurationMs: latencyMs,
                wasTimeout: wasTimeout,
                wasTransportFailure: wasTransportFailure,
                bytesTransferred: _requestBytes + responseBytes,
                wasSuccess: wasSuccess));
        }
    }
}
