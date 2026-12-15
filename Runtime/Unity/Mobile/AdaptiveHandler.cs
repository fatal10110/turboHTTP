using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Records one <see cref="NetworkQualitySample"/> per request. Latency is the time to the response
    /// head; <see cref="NetworkQualitySample.BytesTransferred"/> is the request body length plus the
    /// response body bytes the consumer took, as this handler sees them (decoded when a decompression
    /// interceptor runs inside the adaptive one, which is the canonical order). A buffered body is
    /// counted at the head; any other body (multi-segment decoded or streamed) is counted as it is
    /// read, detached or drained, and the sample is recorded when the body completes (#261).
    /// A response with a status line is a successful sample whatever its status (4xx and 5xx are
    /// normal responses, not network failures, and so is an inner handler that throws after the head).
    /// Only a <see cref="UHttpErrorType.Timeout"/> or <see cref="UHttpErrorType.NetworkError"/>
    /// records an unsuccessful sample; any other error type (invalid request, certificate or TLS
    /// negotiation failure, unknown) records no sample at all.
    /// </summary>
    internal sealed class AdaptiveHandler : IHttpHandler
    {
        private readonly IHttpHandler _inner;
        private readonly NetworkQualityDetector _detector;
        private readonly long _requestBytes;
        private readonly TimeSpan _started;

        private long _responseBytes;
        private long _latencyTicks;
        private long _headTimestamp;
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

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            Interlocked.Exchange(ref _latencyTicks, (context.Elapsed - _started).Ticks);
            Interlocked.Exchange(ref _headTimestamp, Stopwatch.GetTimestamp());

            var forwarded = body;
            if (body != null)
            {
                if (body.TryGetBufferedData(out var buffered) && !buffered.IsEmpty)
                    Interlocked.Add(ref _responseBytes, buffered.Length);
                else
                    forwarded = new CountingResponseBodySource(body, OnBodyComplete);
            }

            try
            {
                await _inner.OnResponseStartAsync(statusCode, headers, forwarded, context).ConfigureAwait(false);
            }
            catch
            {
                // The status line arrived, so the network delivered a response: the inner
                // handler's own failure (a decoder, the consumer) is not network evidence.
                RecordSample(wasTimeout: false, wasTransportFailure: false, wasSuccess: true);
                throw;
            }

            if (ReferenceEquals(forwarded, body))
                RecordSample(wasTimeout: false, wasTransportFailure: false, wasSuccess: true);
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            if (Interlocked.Read(ref _headTimestamp) == 0)
                Interlocked.Exchange(ref _latencyTicks, (context.Elapsed - _started).Ticks);

            var errorType = error?.HttpError?.Type ?? UHttpErrorType.Unknown;
            if (errorType == UHttpErrorType.Timeout || errorType == UHttpErrorType.NetworkError)
            {
                RecordSample(
                    wasTimeout: errorType == UHttpErrorType.Timeout,
                    wasTransportFailure: errorType == UHttpErrorType.NetworkError,
                    wasSuccess: false);
            }
            else
            {
                // Not network evidence (a request the transport rejected locally, a certificate or
                // TLS negotiation failure, a handler or unexpected failure): claim the request's
                // sample slot without a sample, so a later body completion cannot add one either.
                Interlocked.Exchange(ref _sampleRecorded, 1);
            }

            _inner.OnResponseError(error, context);
        }

        private void OnBodyComplete(long bodyBytes)
        {
            Interlocked.Add(ref _responseBytes, bodyBytes);
            RecordSample(wasTimeout: false, wasTransportFailure: false, wasSuccess: true);
        }

        // One sample per request: a body that completes after an error, or an error after a
        // buffered head, does not add a second one.
        private void RecordSample(bool wasTimeout, bool wasTransportFailure, bool wasSuccess)
        {
            if (Interlocked.Exchange(ref _sampleRecorded, 1) != 0)
                return;

            var latencyMs = TimeSpan.FromTicks(Interlocked.Read(ref _latencyTicks)).TotalMilliseconds;
            var totalMs = latencyMs;
            var headTimestamp = Interlocked.Read(ref _headTimestamp);
            if (headTimestamp != 0)
            {
                var bodyTicks = Stopwatch.GetTimestamp() - headTimestamp;
                if (bodyTicks > 0)
                    totalMs += bodyTicks * 1000d / Stopwatch.Frequency;
            }

            _detector.AddSample(new NetworkQualitySample(
                latencyMs: latencyMs,
                totalDurationMs: totalMs,
                wasTimeout: wasTimeout,
                wasTransportFailure: wasTransportFailure,
                bytesTransferred: _requestBytes + Interlocked.Read(ref _responseBytes),
                wasSuccess: wasSuccess));
        }
    }
}
