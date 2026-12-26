using System;
using System.Collections.Generic;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>Why a decoded HTTP/2 response field section is refused; both reset the stream.</summary>
    internal enum Http2ResponseFault : byte
    {
        /// <summary>The section is accepted.</summary>
        None = 0,

        /// <summary>Malformed (RFC 9113 Section 8.1.1).</summary>
        Malformed = 1,

        /// <summary>Over a client limit (RFC 9113 Section 10.5.1).</summary>
        OverLimit = 2
    }

    /// <summary>
    /// The HTTP/2 rules of a decoded response field section, on top of the ones shared with HTTP/1.1
    /// (<see cref="ResponseHeadValidator"/>, <see cref="ResponseFieldValidator"/>): the list size, the
    /// pseudo-header fields and how END_STREAM must agree with the section (RFC 9113 Sections 6.5.2, 8.1, 8.1.1
    /// and 8.3). Pure decisions, first fault wins: the caller owns the stream and connection state and turns a
    /// fault into the stream error. A reason never echoes a field value, and a refused field name only as
    /// <see cref="DescribePeerFieldName"/> renders it or once it is a valid token.
    /// </summary>
    internal static class Http2ResponseHeadValidator
    {
        /// <summary>Longest peer field-name prefix an error message echoes.</summary>
        private const int MaxEchoedFieldNameLength = 32;

        /// <summary>
        /// Checks every decoded field and collects the regular ones; a prohibited trailer is left out.
        /// </summary>
        /// <param name="decoded">The decoded field list, in wire order.</param>
        /// <param name="section">Whether the block is the header or the trailer section.</param>
        /// <param name="maxHeaderListSize">The advertised SETTINGS_MAX_HEADER_LIST_SIZE.</param>
        /// <param name="fields">The accepted fields; null when the list is over the size limit.</param>
        /// <param name="statusCode">The status of a header section, 0 for trailers.</param>
        /// <param name="reason">Why the section is refused, else null.</param>
        internal static Http2ResponseFault ReadFields(
            List<(string Name, string Value)> decoded,
            ResponseFieldSection section,
            int maxHeaderListSize,
            out HttpHeaders fields,
            out int statusCode,
            out string reason)
        {
            fields = null;
            statusCode = 0;

            // Enforce SETTINGS_MAX_HEADER_LIST_SIZE (RFC 9113 Section 6.5.2).
            // Header list size = sum of (name length + value length + 32) for each header.
            int headerListSize = 0;
            foreach (var (n, v) in decoded)
            {
                headerListSize += n.Length + v.Length + 32;
            }
            if (headerListSize > maxHeaderListSize)
            {
                reason = $"Response header list size {headerListSize} exceeds limit {maxHeaderListSize}";
                return Http2ResponseFault.OverLimit;
            }

            bool isTrailers = section == ResponseFieldSection.Trailer;
            fields = new HttpHeaders(decoded.Count);
            var hasStatus = false;
            var sawRegularField = false;
            foreach (var (name, value) in decoded)
            {
                if (name == ":status")
                {
                    reason = GetStatusRejectReason(isTrailers, sawRegularField, hasStatus, value, out statusCode);
                    if (reason != null)
                        return Http2ResponseFault.Malformed;

                    hasStatus = true;
                }
                else if (!name.StartsWith(":", StringComparison.Ordinal))
                {
                    sawRegularField = true;
                    // RFC 9113 Section 8.2.1 / 8.2.2: malformed fields are a stream error; a
                    // well-formed prohibited trailer is dropped (RFC 9110 Section 6.5.1).
                    var verdict = ResponseFieldValidator.Validate(
                        name, value, ResponseFieldProtocol.Http2, section, out reason);
                    if (verdict == ResponseFieldVerdict.Reject)
                        return Http2ResponseFault.Malformed;

                    if (verdict == ResponseFieldVerdict.Accept)
                        fields.Add(name, value);
                }
                else
                {
                    reason = (isTrailers
                        ? "Unexpected pseudo-header in trailing headers: "
                        : "Unexpected pseudo-header in response headers: ") + DescribePeerFieldName(name);
                    return Http2ResponseFault.Malformed;
                }
            }

            reason = !isTrailers && !hasStatus ? "Missing :status pseudo-header in HTTP/2 response" : null;
            return reason == null ? Http2ResponseFault.None : Http2ResponseFault.Malformed;
        }

        /// <summary>
        /// Checks that a trailer section ends the stream (RFC 9113 Section 8.1) and that the DATA total equals
        /// the content-length (Section 8.1.1).
        /// </summary>
        /// <param name="endStream">Whether the section carried END_STREAM.</param>
        /// <param name="expectedBodyLength">The length the response announced, negative when it named none.</param>
        /// <param name="bodyLength">DATA bytes received.</param>
        /// <param name="reason">Why the section is refused, else null.</param>
        internal static Http2ResponseFault CheckTrailers(
            bool endStream, long expectedBodyLength, long bodyLength, out string reason)
        {
            if (!endStream)
            {
                reason = "Trailing HEADERS frame received without END_STREAM flag (RFC 9113 §8.1)";
                return Http2ResponseFault.Malformed;
            }

            if (expectedBodyLength >= 0 && bodyLength != expectedBodyLength)
            {
                reason = $"DATA total {bodyLength} does not match content-length {expectedBodyLength}";
                return Http2ResponseFault.Malformed;
            }

            reason = null;
            return Http2ResponseFault.None;
        }

        /// <summary>Checks an interim response (<see cref="ResponseHeadValidator.IsInterim"/>).</summary>
        /// <param name="statusCode">Its status.</param>
        /// <param name="endStream">Whether it carried END_STREAM.</param>
        /// <param name="interimCount">Interim responses of the stream, this one included.</param>
        /// <param name="reason">Why it is refused, else null.</param>
        internal static Http2ResponseFault CheckInterim(
            int statusCode, bool endStream, int interimCount, out string reason)
        {
            // RFC 9113 Section 8.1: an interim response with END_STREAM is malformed.
            if (endStream)
            {
                reason = $"interim {statusCode} response carries END_STREAM";
                return Http2ResponseFault.Malformed;
            }

            // RFC 9113 Section 8.1 sets no limit on interim responses; bound them per
            // stream with the HTTP/1.1 limit so a peer cannot hold the stream open forever.
            return ResponseHeadValidator.IsInterimCountAccepted(
                    interimCount, Http11ResponseParser.Max1xxResponses, out reason)
                ? Http2ResponseFault.None
                : Http2ResponseFault.OverLimit;
        }

        /// <summary>
        /// Reads the content-length of a final response and checks it against END_STREAM.
        /// </summary>
        /// <param name="requestMethod">The method the response answers.</param>
        /// <param name="statusCode">Its status.</param>
        /// <param name="headers">Its headers; a repeated content-length is collapsed to one field line.</param>
        /// <param name="endStream">Whether the header section carried END_STREAM.</param>
        /// <param name="contentLength">The announced length, null when there is none.</param>
        /// <param name="reason">Why the response is refused, else null.</param>
        internal static Http2ResponseFault CheckFinal(
            HttpMethod requestMethod,
            int statusCode,
            HttpHeaders headers,
            bool endStream,
            out long? contentLength,
            out string reason)
        {
            // RFC 9110 Section 8.6, RFC 9113 Section 8.1.1 (#703): an unparsable, overflowing or
            // conflicting content-length makes the response malformed.
            if (!ResponseHeadValidator.TryGetContentLength(
                    headers, ResponseFieldProtocol.Http2, out contentLength, out reason))
            {
                return Http2ResponseFault.Malformed;
            }

            // RFC 9113 Section 8.1.1: a non-zero content-length with no DATA is malformed, unless
            // the response has no content by definition (RFC 9110 Section 6.4.1).
            if (endStream && contentLength.HasValue && contentLength.Value > 0 &&
                !ResponseHeadValidator.HasNoContent(requestMethod, statusCode))
            {
                reason = $"content-length {contentLength.Value} but the response ended without DATA";
                return Http2ResponseFault.Malformed;
            }

            return Http2ResponseFault.None;
        }

        /// <summary>
        /// Renders a peer-controlled field name for an error message: at most
        /// <see cref="MaxEchoedFieldNameLength"/> characters, each outside visible ASCII replaced by '?',
        /// so the message carries no CR, LF or other control characters and stays bounded.
        /// </summary>
        internal static string DescribePeerFieldName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            int length = Math.Min(name.Length, MaxEchoedFieldNameLength);
            var chars = new char[length];
            for (int i = 0; i < length; i++)
            {
                char c = name[i];
                chars[i] = c > ' ' && c <= '~' ? c : '?';
            }

            var shown = new string(chars);
            return name.Length > MaxEchoedFieldNameLength ? shown + "..." : shown;
        }

        private static string GetStatusRejectReason(
            bool isTrailers, bool sawRegularField, bool hasStatus, string value, out int statusCode)
        {
            statusCode = 0;
            if (isTrailers)
                return "Unexpected :status pseudo-header in trailing headers";

            // RFC 9113 Section 8.3: pseudo-header fields precede every regular field.
            if (sawRegularField)
                return "Pseudo-header :status after a regular header field";

            // RFC 9113 Section 8.3.2: exactly one :status per response header block.
            if (hasStatus)
                return "Repeated :status pseudo-header";

            // The value is peer-controlled (any octets HPACK carried): never echo it.
            return HttpResponseHeadReader.TryParseStatusCode(value, out statusCode)
                ? null
                : "Invalid :status value";
        }
    }
}
