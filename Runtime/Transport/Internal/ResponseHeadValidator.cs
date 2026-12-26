using System;
using System.Globalization;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// What a response head means, for HTTP/1.1 and HTTP/2 alike: which statuses are interim, which
    /// responses have no content, how many interim responses are accepted and what Content-Length says.
    /// Single fields are <see cref="ResponseFieldValidator"/>'s.
    /// Where the protocols differ on purpose the caller names its <see cref="ResponseFieldProtocol"/>.
    /// Message framing stays with each protocol: RFC 9112 Section 6.3 (Transfer-Encoding, close-delimited
    /// bodies) in <c>Http11ResponseParser.DetermineBodyKind</c>, RFC 9113 Section 8.1.1 (END_STREAM against
    /// content-length) in <c>Http2ResponseHeadValidator</c>. Stateless; allocation-free unless it rejects or
    /// collapses a repeated content-length.
    /// </summary>
    internal static class ResponseHeadValidator
    {
        /// <summary>
        /// Parses a status that is a field value (HTTP/2 <c>:status</c>, null fails) with the grammar of the
        /// HTTP/1.1 status line, <see cref="HttpResponseHeadReader.TryParseStatusCode"/>.
        /// <paramref name="statusCode"/> is 0 when it fails.
        /// </summary>
        internal static bool TryParseStatusCode(string value, out int statusCode)
        {
            if (HttpResponseHeadReader.TryParseStatusCode(value.AsSpan(), out statusCode))
                return true;

            statusCode = 0;
            return false;
        }

        /// <summary>
        /// True for a 1xx response another response follows (RFC 9110 Section 15.2). On HTTP/1.1, 101 is
        /// final: the connection changes protocol after it (Section 15.2.2). HTTP/2 does not support
        /// 101 (RFC 9113 Section 8.6), so there it is only one more interim response.
        /// </summary>
        internal static bool IsInterim(int statusCode, ResponseFieldProtocol protocol)
        {
            return IsInformational(statusCode) &&
                   (statusCode != 101 || protocol == ResponseFieldProtocol.Http2);
        }

        /// <summary>
        /// RFC 9110 Section 6.4.1: a response to HEAD and a 1xx, 204 or 304 response have no content, whatever
        /// their Content-Length says. The same on both protocols (RFC 9112 Section 6.3 item 1, RFC 9113
        /// Section 8.1.1).
        /// </summary>
        internal static bool HasNoContent(HttpMethod requestMethod, int statusCode)
        {
            return requestMethod == HttpMethod.HEAD || statusCode == 204 || statusCode == 304 ||
                   IsInformational(statusCode);
        }

        /// <summary>
        /// Bounds the interim responses before a final one, which no RFC limits.
        /// </summary>
        /// <param name="count">Interim responses received, this one included.</param>
        /// <param name="limit">Most accepted: an option on HTTP/1.1, a constant on HTTP/2.</param>
        /// <param name="overLimit">The limit exceeded, when this returns false.</param>
        internal static bool IsInterimCountAccepted(int count, int limit, out string overLimit)
        {
            overLimit = count > limit ? "Too many 1xx interim responses" : null;
            return overLimit == null;
        }

        /// <summary>
        /// Reads the response Content-Length with the one rule of <see cref="HttpFieldList"/> (RFC 9110
        /// Section 8.6): every member of every field line is a decimal length and all are equal. Anything else
        /// makes the response malformed, on HTTP/1.1 as unrecoverable framing (RFC 9112 Section 6.3 item 5), on
        /// HTTP/2 as a stream error (RFC 9113 Section 8.1.1).
        /// </summary>
        /// <param name="headers">
        /// The response headers. On HTTP/2 a valid repeated value is collapsed to one field line; HTTP/1.1
        /// leaves the field lines as received.
        /// </param>
        /// <param name="protocol">The protocol that carried the response.</param>
        /// <param name="contentLength">The length, null when the field is absent or malformed.</param>
        /// <param name="rejectReason">Why the response is malformed, when this returns false; never the value.</param>
        internal static bool TryGetContentLength(
            HttpHeaders headers,
            ResponseFieldProtocol protocol,
            out long? contentLength,
            out string rejectReason)
        {
            contentLength = null;
            rejectReason = null;
            var values = headers.GetFieldValues("Content-Length");
            var result = HttpFieldList.ParseContentLength(values, out long length);
            switch (result)
            {
                case ContentLengthParseResult.Absent:
                    return true;

                case ContentLengthParseResult.Valid:
                    contentLength = length;
                    // A valid value holds a comma only when it repeats the length.
                    if (protocol == ResponseFieldProtocol.Http2 && (values.Count > 1 || values[0].IndexOf(',') >= 0))
                        headers.Set("content-length", length.ToString(CultureInfo.InvariantCulture));
                    return true;

                default:
                    if (protocol == ResponseFieldProtocol.Http2)
                        rejectReason = "invalid or conflicting content-length";
                    else if (result == ContentLengthParseResult.Conflicting)
                        rejectReason = "Conflicting Content-Length values";
                    else
                        rejectReason = "Invalid Content-Length value";
                    return false;
            }
        }

        private static bool IsInformational(int statusCode) => statusCode >= 100 && statusCode < 200;
    }
}
