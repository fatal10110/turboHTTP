#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using TurboHTTP.Core;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Distinguishes transport-level failures from HTTP status failures.
    /// </summary>
    public enum HttpMonitorFailureKind
    {
        None,
        HttpStatusError,
        TransportError
    }

    /// <summary>
    /// Immutable timeline snapshot used by <see cref="HttpMonitorEvent"/>.
    /// </summary>
    public sealed class HttpMonitorTimelineEvent
    {
        private static readonly IReadOnlyDictionary<string, string> EmptyData =
            new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

        public string Name { get; }
        public TimeSpan Timestamp { get; }
        public IReadOnlyDictionary<string, string> Data { get; }

        public HttpMonitorTimelineEvent(
            string name,
            TimeSpan timestamp,
            IReadOnlyDictionary<string, string> data = null)
        {
            Name = name ?? string.Empty;
            Timestamp = timestamp;
            Data = CopyData(data);
        }

        private static IReadOnlyDictionary<string, string> CopyData(
            IReadOnlyDictionary<string, string> data)
        {
            if (data == null || data.Count == 0)
            {
                return EmptyData;
            }

            var copy = new Dictionary<string, string>(data.Count, StringComparer.Ordinal);
            foreach (var pair in data)
            {
                copy[pair.Key ?? string.Empty] = pair.Value ?? string.Empty;
            }

            return new ReadOnlyDictionary<string, string>(copy);
        }
    }

    /// <summary>
    /// Immutable request/response capture record used by the HTTP monitor tooling.
    /// </summary>
    /// Not [Serializable] — contains ReadOnlyMemory{byte} and IReadOnlyDictionary fields
    /// which are not serializable. Use the Export path in HttpMonitorWindow for serialization.
    public sealed class HttpMonitorEvent
    {
        private static readonly UTF8Encoding Utf8NoThrow = new UTF8Encoding(false, false);
        private static readonly IReadOnlyDictionary<string, string> EmptyHeaders =
            new ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        private static readonly IReadOnlyList<HttpMonitorTimelineEvent> EmptyTimeline =
            Array.Empty<HttpMonitorTimelineEvent>();

        public string Id { get; }
        public DateTime Timestamp { get; }

        public string Method { get; }
        public string Url { get; }
        public IReadOnlyDictionary<string, string> RequestHeaders { get; }
        public ReadOnlyMemory<byte> RequestBody { get; }
        public string RequestBodyCaptureNote { get; }
        public int OriginalRequestBodySize { get; }
        public bool IsRequestBodyTruncated { get; }
        public bool IsRequestBodyBinary { get; }

        public int StatusCode { get; }
        public string StatusText { get; }
        public IReadOnlyDictionary<string, string> ResponseHeaders { get; }
        public ReadOnlyMemory<byte> ResponseBody { get; }
        public int OriginalResponseBodySize { get; }
        public bool IsResponseBodyTruncated { get; }
        public bool IsResponseBodyBinary { get; }

        public TimeSpan ElapsedTime { get; }
        public IReadOnlyList<HttpMonitorTimelineEvent> Timeline { get; }

        public string Error { get; }
        public UHttpErrorType? ErrorType { get; }
        public HttpMonitorFailureKind FailureKind { get; }

        public bool IsSuccessStatusCode => StatusCode >= 200 && StatusCode < 300;
        public bool IsTransportFailure => FailureKind == HttpMonitorFailureKind.TransportError;
        public bool IsHttpStatusError => FailureKind == HttpMonitorFailureKind.HttpStatusError;
        public bool IsError => FailureKind != HttpMonitorFailureKind.None;

        internal HttpMonitorEvent(
            string id,
            DateTime timestamp,
            string method,
            string url,
            IReadOnlyDictionary<string, string> requestHeaders,
            ReadOnlyMemory<byte> requestBody,
            string requestBodyCaptureNote,
            int originalRequestBodySize,
            bool isRequestBodyTruncated,
            bool isRequestBodyBinary,
            int statusCode,
            string statusText,
            IReadOnlyDictionary<string, string> responseHeaders,
            ReadOnlyMemory<byte> responseBody,
            int originalResponseBodySize,
            bool isResponseBodyTruncated,
            bool isResponseBodyBinary,
            TimeSpan elapsedTime,
            IReadOnlyList<HttpMonitorTimelineEvent> timeline,
            string error,
            UHttpErrorType? errorType,
            HttpMonitorFailureKind failureKind)
        {
            Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id;
            Timestamp = timestamp;

            Method = method ?? string.Empty;
            Url = url ?? string.Empty;
            RequestHeaders = CopyHeaders(requestHeaders);
            // Bodies are taken as given: MonitorEventBuilder hands over copies the event owns (#1057).
            RequestBody = requestBody;
            RequestBodyCaptureNote = requestBodyCaptureNote ?? string.Empty;
            OriginalRequestBodySize = Math.Max(0, originalRequestBodySize);
            IsRequestBodyTruncated = isRequestBodyTruncated;
            IsRequestBodyBinary = isRequestBodyBinary;

            StatusCode = statusCode;
            StatusText = statusText ?? string.Empty;
            ResponseHeaders = CopyHeaders(responseHeaders);
            ResponseBody = responseBody;
            OriginalResponseBodySize = Math.Max(0, originalResponseBodySize);
            IsResponseBodyTruncated = isResponseBodyTruncated;
            IsResponseBodyBinary = isResponseBodyBinary;

            ElapsedTime = elapsedTime;
            Timeline = CopyTimeline(timeline);

            Error = error ?? string.Empty;
            ErrorType = errorType;
            FailureKind = failureKind;
        }

        public string GetRequestBodyAsString()
        {
            if (RequestBody.IsEmpty && !string.IsNullOrEmpty(RequestBodyCaptureNote))
                return RequestBodyCaptureNote;

            return GetBodyAsString(
                RequestBody,
                RequestHeaders,
                IsRequestBodyBinary,
                IsRequestBodyTruncated,
                OriginalRequestBodySize);
        }

        public string GetResponseBodyAsString()
        {
            return GetBodyAsString(
                ResponseBody,
                ResponseHeaders,
                IsResponseBodyBinary,
                IsResponseBodyTruncated,
                OriginalResponseBodySize);
        }

        internal static string GetBodyAsString(
            ReadOnlyMemory<byte> body,
            IReadOnlyDictionary<string, string> headers,
            bool isBinary,
            bool isTruncated,
            int originalSize)
        {
            if (body.IsEmpty)
            {
                return string.Empty;
            }

            var totalSize = originalSize > 0 ? originalSize : body.Length;
            if (isBinary || MonitorBinaryContent.IsLikelyBinaryPayload(body, headers))
            {
                var suffix = isTruncated ? ", preview only" : string.Empty;
                return $"<Binary Data: {totalSize} bytes{suffix}>";
            }

            var text = Utf8NoThrow.GetString(body.Span);
            if (isTruncated)
            {
                text += $"\n\n<Truncated: showing {body.Length}/{totalSize} bytes>";
            }

            return text;
        }

        /// <summary>
        /// The first <paramref name="maxChars"/> characters of <see cref="GetRequestBodyAsString"/>, for the HTTP
        /// Monitor window (#1011). Decodes only the bytes it shows.
        /// </summary>
        internal string GetRequestBodyPreview(int maxChars, out bool isCapped)
        {
            if (RequestBody.IsEmpty)
                return CapText(GetRequestBodyAsString(), maxChars, out isCapped);

            return GetBodyPreview(
                RequestBody,
                RequestHeaders,
                IsRequestBodyBinary,
                IsRequestBodyTruncated,
                OriginalRequestBodySize,
                maxChars,
                out isCapped);
        }

        /// <summary>Response counterpart of <see cref="GetRequestBodyPreview"/>.</summary>
        internal string GetResponseBodyPreview(int maxChars, out bool isCapped)
        {
            return GetBodyPreview(
                ResponseBody,
                ResponseHeaders,
                IsResponseBodyBinary,
                IsResponseBodyTruncated,
                OriginalResponseBodySize,
                maxChars,
                out isCapped);
        }

        /// <summary>
        /// The whole captured request body as text for use outside the Monitor window (clipboard, #1011): like the
        /// exports, sensitive JSON, form and multipart fields are redacted whatever the capture policy was.
        /// </summary>
        internal string GetRedactedRequestBodyAsString()
        {
            if (RequestBody.IsEmpty)
                return GetRequestBodyAsString();

            return GetRedactedBodyAsString(
                RequestBody,
                RequestHeaders,
                IsRequestBodyBinary,
                IsRequestBodyTruncated,
                OriginalRequestBodySize);
        }

        /// <summary>Response counterpart of <see cref="GetRedactedRequestBodyAsString"/>.</summary>
        internal string GetRedactedResponseBodyAsString()
        {
            return GetRedactedBodyAsString(
                ResponseBody,
                ResponseHeaders,
                IsResponseBodyBinary,
                IsResponseBodyTruncated,
                OriginalResponseBodySize);
        }

        /// <summary>
        /// The first <paramref name="maxChars"/> UTF-16 units of <paramref name="text"/>, one fewer when the cut
        /// would split a surrogate pair.
        /// </summary>
        internal static string CapText(string text, int maxChars, out bool isCapped)
        {
            isCapped = text.Length > maxChars;
            if (!isCapped)
                return text;

            var length = maxChars > 0 && char.IsHighSurrogate(text[maxChars - 1]) ? maxChars - 1 : maxChars;
            return text.Substring(0, length);
        }

        private static string GetBodyPreview(
            ReadOnlyMemory<byte> body,
            IReadOnlyDictionary<string, string> headers,
            bool isBinary,
            bool isTruncated,
            int originalSize,
            int maxChars,
            out bool isCapped)
        {
            // A UTF-16 unit takes at most 3 UTF-8 bytes, so this prefix holds at least maxChars complete units.
            // The 3 extra bytes keep a sequence cut at the end of the prefix out of the shown part.
            var prefixBytes = maxChars * 3L + 3L;
            if (body.Length <= prefixBytes || isBinary || MonitorBinaryContent.IsLikelyBinaryPayload(body, headers))
            {
                return CapText(
                    GetBodyAsString(body, headers, isBinary, isTruncated, originalSize),
                    maxChars,
                    out isCapped);
            }

            return CapText(Utf8NoThrow.GetString(body.Span.Slice(0, (int)prefixBytes)), maxChars, out isCapped);
        }

        private static string GetRedactedBodyAsString(
            ReadOnlyMemory<byte> body,
            IReadOnlyDictionary<string, string> headers,
            bool isBinary,
            bool isTruncated,
            int originalSize)
        {
            if (MonitorBodyRedaction.TryRedact(body, headers, isTruncated, int.MaxValue, out var redacted))
            {
                body = redacted;
                isBinary = false;
            }

            return GetBodyAsString(body, headers, isBinary, isTruncated, originalSize);
        }

        private static IReadOnlyDictionary<string, string> CopyHeaders(
            IReadOnlyDictionary<string, string> headers)
        {
            if (headers == null || headers.Count == 0)
            {
                return EmptyHeaders;
            }

            var copy = new Dictionary<string, string>(headers.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in headers)
            {
                copy[pair.Key ?? string.Empty] = pair.Value ?? string.Empty;
            }

            return new ReadOnlyDictionary<string, string>(copy);
        }

        private static IReadOnlyList<HttpMonitorTimelineEvent> CopyTimeline(
            IReadOnlyList<HttpMonitorTimelineEvent> timeline)
        {
            if (timeline == null || timeline.Count == 0)
            {
                return EmptyTimeline;
            }

            var copy = new HttpMonitorTimelineEvent[timeline.Count];
            for (int i = 0; i < timeline.Count; i++)
            {
                copy[i] = timeline[i] ?? new HttpMonitorTimelineEvent(string.Empty, TimeSpan.Zero);
            }

            return Array.AsReadOnly(copy);
        }
    }
}
