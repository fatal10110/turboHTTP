using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using TurboHTTP.Core;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Event construction for a <see cref="MonitorCaptureStore"/> (#1057): redacted copies of the request and
    /// response halves, bounded body snapshots and the timeline. Stateless: it reads the store's current
    /// <see cref="MonitorSettings"/> for each half and never references the live request, its
    /// buffers or the response body after it returns.
    /// </summary>
    internal static class MonitorEventBuilder
    {
        /// <summary>
        /// The request half of a monitor event, captured (redacted and copied) while the request is live,
        /// so completion never reads a disposed <see cref="UHttpRequest"/> (#1053). Immutable.
        /// </summary>
        internal sealed class RequestCapture
        {
            internal static readonly RequestCapture Empty = new RequestCapture(
                method: null,
                url: string.Empty,
                headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                body: ReadOnlyMemory<byte>.Empty,
                bodyCaptureNote: string.Empty,
                originalBodySize: 0,
                isBodyTruncated: false,
                isBodyBinary: false);

            internal RequestCapture(
                string method,
                string url,
                IReadOnlyDictionary<string, string> headers,
                ReadOnlyMemory<byte> body,
                string bodyCaptureNote,
                int originalBodySize,
                bool isBodyTruncated,
                bool isBodyBinary)
            {
                Method = method;
                Url = url;
                Headers = headers;
                Body = body;
                BodyCaptureNote = bodyCaptureNote;
                OriginalBodySize = originalBodySize;
                IsBodyTruncated = isBodyTruncated;
                IsBodyBinary = isBodyBinary;
            }

            internal string Method { get; }
            internal string Url { get; }
            internal IReadOnlyDictionary<string, string> Headers { get; }
            internal ReadOnlyMemory<byte> Body { get; }
            internal string BodyCaptureNote { get; }
            internal int OriginalBodySize { get; }
            internal bool IsBodyTruncated { get; }
            internal bool IsBodyBinary { get; }
        }

        /// <summary>A body copy owned by the event: never a view of a caller's or a pooled buffer.</summary>
        private readonly struct BodySnapshot
        {
            public static readonly BodySnapshot Empty =
                new BodySnapshot(ReadOnlyMemory<byte>.Empty, 0, false, false);

            public readonly ReadOnlyMemory<byte> Body;
            public readonly int OriginalSize;
            public readonly bool IsTruncated;
            public readonly bool IsBinary;

            public BodySnapshot(
                ReadOnlyMemory<byte> body,
                int originalSize,
                bool isTruncated,
                bool isBinary)
            {
                Body = body;
                OriginalSize = originalSize;
                IsTruncated = isTruncated;
                IsBinary = isBinary;
            }
        }

        /// <summary>
        /// Builds the request half from a live <paramref name="request"/>: headers and URL redacted with the
        /// current policy, the buffered body copied within the capture limits. Throws on a capture failure;
        /// <see cref="MonitorCaptureStore"/> logs it.
        /// </summary>
        internal static RequestCapture BuildRequestCapture(MonitorCaptureStore store, UHttpRequest request)
        {
            if (request == null)
                return RequestCapture.Empty;

            var redactionPolicy = store.Settings.RedactionPolicy;
            var requestHeaders = CopyHeaders(request.Headers, redactionPolicy, store);
            var requestBodyCaptured = request.TryGetBufferedContent(out var requestBody);
            var body = requestBodyCaptured ? requestBody : ReadOnlyMemory<byte>.Empty;
            var requestSnapshot = RedactBodySnapshot(
                CreateBodySnapshot(body, requestHeaders, body.Length, wasTruncatedBeforeSnapshot: false, store.Settings),
                requestHeaders,
                redactionPolicy,
                store.Settings);
            var requestBodyCaptureNote = requestBodyCaptured
                ? string.Empty
                : BuildRequestBodyCaptureNote(request.Content);

            return new RequestCapture(
                request.Method.ToString(),
                redactionPolicy.RedactUrl(request.Uri),
                requestHeaders,
                requestSnapshot.Body,
                requestBodyCaptureNote,
                requestSnapshot.OriginalSize,
                requestSnapshot.IsTruncated,
                requestSnapshot.IsBinary);
        }

        /// <summary>
        /// Builds the event from the captured request half and the response half. Throws on a capture
        /// failure; <see cref="MonitorCaptureStore"/> logs it.
        /// </summary>
        internal static HttpMonitorEvent BuildEvent(
            MonitorCaptureStore store,
            RequestCapture request,
            int statusCode,
            HttpHeaders responseHeaders,
            ReadOnlySequence<byte> responseBody,
            int originalResponseBodySize,
            bool responseBodyWasTruncated,
            RequestContext context,
            Exception exception)
        {
            request ??= RequestCapture.Empty;
            var redactionPolicy = store.Settings.RedactionPolicy;
            var copiedResponseHeaders = CopyHeaders(responseHeaders, redactionPolicy, store);
            var responseSnapshot = RedactBodySnapshot(
                CreateBodySnapshot(
                    responseBody,
                    copiedResponseHeaders,
                    originalResponseBodySize,
                    responseBodyWasTruncated,
                    store.Settings),
                copiedResponseHeaders,
                redactionPolicy,
                store.Settings);

            var (error, errorType, failureKind) = ResolveError(statusCode, exception);
            // Error text and timeline values can carry URLs (redirect hops, cache keys, exception
            // messages): they pass through the same policy as the URL and headers (#1059, #478).
            error = redactionPolicy.RedactText(error);
            var statusText = statusCode != 0 ? ((HttpStatusCode)statusCode).ToString() : string.Empty;
            var elapsed = context != null ? context.Elapsed : TimeSpan.Zero;
            var timeline = CopyTimeline(context?.Timeline, redactionPolicy);

            return new HttpMonitorEvent(
                id: Guid.NewGuid().ToString("N"),
                timestamp: DateTime.UtcNow,
                method: request.Method,
                url: request.Url,
                requestHeaders: request.Headers,
                requestBody: request.Body,
                requestBodyCaptureNote: request.BodyCaptureNote,
                originalRequestBodySize: request.OriginalBodySize,
                isRequestBodyTruncated: request.IsBodyTruncated,
                isRequestBodyBinary: request.IsBodyBinary,
                statusCode: statusCode,
                statusText: statusText,
                responseHeaders: copiedResponseHeaders,
                responseBody: responseSnapshot.Body,
                originalResponseBodySize: responseSnapshot.OriginalSize,
                isResponseBodyTruncated: responseSnapshot.IsTruncated,
                isResponseBodyBinary: responseSnapshot.IsBinary,
                elapsedTime: elapsed,
                timeline: timeline,
                error: error,
                errorType: errorType,
                failureKind: failureKind);
        }

        /// <summary>
        /// Timeline value redaction shared by capture and the Editor export: a value stored under a
        /// sensitive header name is replaced, and every absolute URL in it has its query values and
        /// user-info redacted.
        /// </summary>
        internal static string RedactTimelineValue(RedactionPolicy redactionPolicy, string key, string value)
        {
            if (redactionPolicy == null || string.IsNullOrEmpty(value))
            {
                return value;
            }

            return redactionPolicy.IsSensitiveHeader(key)
                ? RedactionPolicy.RedactedValue
                : redactionPolicy.RedactText(value);
        }

        private static string BuildRequestBodyCaptureNote(UHttpRequestBody content)
        {
            if (content == null || content.IsEmpty)
                return string.Empty;

            var length = content.Length.HasValue
                ? content.Length.Value.ToString()
                : "unknown";

            return $"<Streaming request body unavailable without buffering; length={length}; replayability={content.Replayability}>";
        }

        private static IReadOnlyDictionary<string, string> CopyHeaders(
            HttpHeaders headers,
            RedactionPolicy redactionPolicy,
            MonitorCaptureStore store)
        {
            var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (headers == null)
            {
                return copy;
            }

            // One entry per name: multi-value fields are joined below, so the copy is per name.
            var transform = store.Settings.HeaderValueTransform;
            foreach (var name in headers.Names)
            {
                var headerKey = name ?? string.Empty;
                var values = headers.GetFieldValues(name);
                if (values.Count == 0)
                {
                    continue;
                }

                string value;
                if (values.Count == 1)
                {
                    value = values[0] ?? string.Empty;
                }
                else
                {
                    // Set-Cookie must not be comma-folded (RFC 6265).
                    var separator = string.Equals(name, "Set-Cookie", StringComparison.OrdinalIgnoreCase)
                        ? "; " : ", ";
                    value = values.Join(separator);
                }

                // Policy first: a throwing transform below then leaves the redacted value in place.
                value = redactionPolicy.RedactHeaderValue(headerKey, value);

                if (transform != null)
                {
                    try
                    {
                        value = transform(headerKey, value) ?? string.Empty;
                    }
                    catch (Exception ex)
                    {
                        store.LogCaptureFailure(ex);
                    }
                }

                copy[headerKey] = value;
            }

            return copy;
        }

        // #1058: sensitive JSON and form fields of the captured copy are redacted while the policy redacts
        // anything (RedactionPolicy.None opts out); a body that cannot be redacted is kept as the placeholder.
        // The redacted copy stays within the text capture limit, so the history budget still bounds it.
        private static BodySnapshot RedactBodySnapshot(
            BodySnapshot snapshot,
            IReadOnlyDictionary<string, string> headers,
            RedactionPolicy redactionPolicy,
            MonitorSettings settings)
        {
            if (snapshot.Body.IsEmpty || redactionPolicy == null || !redactionPolicy.IsEnabled)
                return snapshot;

            if (!MonitorBodyRedaction.TryRedact(
                    snapshot.Body,
                    headers,
                    snapshot.IsTruncated,
                    settings.GetBodyCaptureLimit(isBinary: false),
                    out var redacted))
            {
                return snapshot;
            }

            return new BodySnapshot(redacted, snapshot.OriginalSize, snapshot.IsTruncated, isBinary: false);
        }

        private static BodySnapshot CreateBodySnapshot(
            ReadOnlyMemory<byte> body,
            IReadOnlyDictionary<string, string> headers,
            int originalSizeHint,
            bool wasTruncatedBeforeSnapshot,
            MonitorSettings settings)
        {
            if (body.IsEmpty)
            {
                return BodySnapshot.Empty;
            }

            var originalSize = Math.Max(originalSizeHint, body.Length);
            var isBinary = MonitorBinaryContent.IsLikelyBinaryPayload(body, headers);
            var limit = settings.GetBodyCaptureLimit(isBinary);
            var captureSize = Math.Min(body.Length, Math.Max(0, limit));
            var isTruncated = wasTruncatedBeforeSnapshot || captureSize < originalSize;

            if (captureSize == 0)
            {
                return new BodySnapshot(ReadOnlyMemory<byte>.Empty, originalSize, true, isBinary);
            }

            var snapshot = new byte[captureSize];
            body.Slice(0, captureSize).CopyTo(snapshot.AsMemory());
            return new BodySnapshot(snapshot, originalSize, isTruncated, isBinary);
        }

        private static BodySnapshot CreateBodySnapshot(
            ReadOnlySequence<byte> body,
            IReadOnlyDictionary<string, string> headers,
            int originalSizeHint,
            bool wasTruncatedBeforeSnapshot,
            MonitorSettings settings)
        {
            if (body.IsEmpty)
            {
                return BodySnapshot.Empty;
            }

            if (body.IsSingleSegment)
            {
                return CreateBodySnapshot(
                    body.First,
                    headers,
                    originalSizeHint,
                    wasTruncatedBeforeSnapshot,
                    settings);
            }

            var originalSize = Math.Max(
                originalSizeHint,
                body.Length > int.MaxValue ? int.MaxValue : (int)body.Length);

            var sampleLength = (int)Math.Min(body.Length, MonitorBinaryContent.DetectionSampleBytes);
            var sample = sampleLength > 0
                ? CopyPrefix(body, sampleLength)
                : Array.Empty<byte>();
            var isBinary = MonitorBinaryContent.IsLikelyBinaryPayload(sample, headers);
            var limit = settings.GetBodyCaptureLimit(isBinary);
            var captureSize = (int)Math.Min(body.Length, Math.Max(0L, limit));
            var isTruncated = wasTruncatedBeforeSnapshot || captureSize < originalSize;

            if (captureSize == 0)
            {
                return new BodySnapshot(ReadOnlyMemory<byte>.Empty, originalSize, true, isBinary);
            }

            if (sample.Length == captureSize)
            {
                return new BodySnapshot(sample, originalSize, isTruncated, isBinary);
            }

            byte[] snapshot;
            if (sample.Length > captureSize)
            {
                snapshot = new byte[captureSize];
                sample.AsSpan(0, captureSize).CopyTo(snapshot);
            }
            else
            {
                snapshot = CopyPrefix(body, captureSize);
            }

            return new BodySnapshot(snapshot, originalSize, isTruncated, isBinary);
        }

        private static byte[] CopyPrefix(ReadOnlySequence<byte> body, int length)
        {
            if (length <= 0)
                return Array.Empty<byte>();

            var snapshot = new byte[length];
            var copied = 0;
            foreach (var segment in body)
            {
                var span = segment.Span;
                if (span.IsEmpty)
                    continue;

                var toCopy = Math.Min(span.Length, length - copied);
                span.Slice(0, toCopy).CopyTo(snapshot.AsSpan(copied));
                copied += toCopy;
                if (copied >= length)
                    break;
            }

            return snapshot;
        }

        private static IReadOnlyList<HttpMonitorTimelineEvent> CopyTimeline(
            IReadOnlyList<TimelineEvent> timeline,
            RedactionPolicy redactionPolicy)
        {
            if (timeline == null || timeline.Count == 0)
            {
                return Array.Empty<HttpMonitorTimelineEvent>();
            }

            var copy = new List<HttpMonitorTimelineEvent>(timeline.Count);
            for (int i = 0; i < timeline.Count; i++)
            {
                var evt = timeline[i];
                if (evt == null)
                {
                    continue;
                }

                copy.Add(new HttpMonitorTimelineEvent(
                    evt.Name,
                    evt.Timestamp,
                    CopyTimelineData(evt.Data, redactionPolicy)));
            }

            return copy;
        }

        private static IReadOnlyDictionary<string, string> CopyTimelineData(
            IReadOnlyDictionary<string, object> data,
            RedactionPolicy redactionPolicy)
        {
            if (data == null || data.Count == 0)
            {
                return null;
            }

            var copy = new Dictionary<string, string>(data.Count, StringComparer.Ordinal);
            foreach (var pair in data)
            {
                var key = pair.Key ?? string.Empty;
                copy[key] = RedactTimelineValue(redactionPolicy, key, ConvertTimelineValue(pair.Value));
            }

            return copy;
        }

        private static string ConvertTimelineValue(object value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            try
            {
                return value.ToString() ?? string.Empty;
            }
            catch
            {
                return "<non-stringable>";
            }
        }

        private static (string Error, UHttpErrorType? ErrorType, HttpMonitorFailureKind FailureKind) ResolveError(
            int statusCode,
            Exception exception)
        {
            if (exception is UHttpException httpException && httpException.HttpError != null)
            {
                var type = httpException.HttpError.Type;
                var failureKind = type == UHttpErrorType.HttpError
                    ? HttpMonitorFailureKind.HttpStatusError
                    : HttpMonitorFailureKind.TransportError;
                return (httpException.HttpError.ToString(), type, failureKind);
            }

            if (exception != null)
            {
                return (exception.Message ?? "Transport failure", null, HttpMonitorFailureKind.TransportError);
            }

            if (statusCode >= 400)
            {
                return (
                    $"HTTP {statusCode} {((HttpStatusCode)statusCode)}",
                    UHttpErrorType.HttpError,
                    HttpMonitorFailureKind.HttpStatusError);
            }

            return (string.Empty, null, HttpMonitorFailureKind.None);
        }
    }
}
