using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// The one request body-mode decision shared by the HTTP/1.1 serializer and the HTTP/2 request
    /// head. Content-Length is transport-owned on both protocols: a caller-supplied value is dropped
    /// and the value below is the only one sent (RFC 9110 Section 8.6, RFC 9113 Section 8.1.1).
    /// </summary>
    internal static class RequestBodyFraming
    {
        /// <summary>Returned by <see cref="GetContentLengthHeaderValue"/> when no Content-Length is sent.</summary>
        internal const long NoContentLength = -1;

        internal static RequestBodyWriteMode Resolve(UHttpRequestBody content)
        {
            if (content == null)
                return RequestBodyWriteMode.None;

            bool hasRequestTrailers = content.TrailerProvider != null;
            if (content.TryGetBufferedData(out var bufferedBody))
            {
                if (bufferedBody.IsEmpty)
                    return hasRequestTrailers
                        ? RequestBodyWriteMode.Chunked
                        : RequestBodyWriteMode.None;

                return RequestBodyWriteMode.FromKnownLength(bufferedBody.Length, bufferedBody);
            }

            var contentLength = content.Length;
            if (!contentLength.HasValue)
                return RequestBodyWriteMode.Chunked;

            if (contentLength.Value <= 0)
            {
                return hasRequestTrailers
                    ? RequestBodyWriteMode.Chunked
                    : RequestBodyWriteMode.None;
            }

            return RequestBodyWriteMode.FromKnownLength(contentLength.Value, default);
        }

        /// <summary>
        /// Whether <see cref="CheckEmptySourceAsync"/> must run before the head: the request is sent without
        /// content, but its body has a source that may hold some by now (#1769).
        /// </summary>
        internal static bool NeedsEmptySourceCheck(UHttpRequestBody content, in RequestBodyWriteMode mode) =>
            mode.Kind == RequestBodyWriteKind.None && content != null && content.ChecksSourceWhenEmpty;

        /// <summary>
        /// Opens and closes the source of a body that is sent as an empty one. Throws what the opening throws,
        /// for a file that grew an <see cref="System.IO.IOException"/>; the caller maps it like any other
        /// failure to open the body source.
        /// </summary>
        internal static async ValueTask CheckEmptySourceAsync(UHttpRequestBody content, CancellationToken ct)
        {
            using var session = await content.OpenReadSessionAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The Content-Length both protocols send for a request with this body mode, or
        /// <see cref="NoContentLength"/>. A known length is sent as is. Without content, a method that
        /// defines content (POST, PUT, PATCH) sends 0 so the server need not guess the framing
        /// (RFC 9110 Section 8.6, #631). A body of unknown length (or one that carries trailers on
        /// HTTP/1.1, <see cref="RequestBodyWriteKind.Chunked"/>) sends none: HTTP/1.1 frames it with
        /// chunked coding, HTTP/2 with END_STREAM.
        /// </summary>
        internal static long GetContentLengthHeaderValue(HttpMethod method, in RequestBodyWriteMode mode)
        {
            switch (mode.Kind)
            {
                case RequestBodyWriteKind.KnownLength:
                    return mode.KnownLength.Value;
                case RequestBodyWriteKind.None:
                    return method.HasBody() ? 0 : NoContentLength;
                default:
                    return NoContentLength;
            }
        }
    }

    internal enum RequestBodyWriteKind
    {
        None,
        Chunked,
        KnownLength
    }

    internal readonly struct RequestBodyWriteMode
    {
        private RequestBodyWriteMode(
            RequestBodyWriteKind kind,
            long? knownLength,
            ReadOnlyMemory<byte> bufferedBody)
        {
            Kind = kind;
            KnownLength = knownLength;
            BufferedBody = bufferedBody;
        }

        public RequestBodyWriteKind Kind { get; }

        public long? KnownLength { get; }

        public ReadOnlyMemory<byte> BufferedBody { get; }

        public static RequestBodyWriteMode None => new RequestBodyWriteMode(
            RequestBodyWriteKind.None,
            null,
            ReadOnlyMemory<byte>.Empty);

        public static RequestBodyWriteMode Chunked => new RequestBodyWriteMode(
            RequestBodyWriteKind.Chunked,
            null,
            ReadOnlyMemory<byte>.Empty);

        public static RequestBodyWriteMode FromKnownLength(long length, ReadOnlyMemory<byte> bufferedBody) =>
            new RequestBodyWriteMode(RequestBodyWriteKind.KnownLength, length, bufferedBody);
    }
}
