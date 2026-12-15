using System;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>What a recipient does with one received response field.</summary>
    internal enum ResponseFieldVerdict : byte
    {
        /// <summary>The field is kept.</summary>
        Accept = 0,

        /// <summary>The field is well-formed but not allowed where it appeared; it is discarded.</summary>
        Drop = 1,

        /// <summary>The field is malformed; the whole response (HTTP/2: the stream) fails.</summary>
        Reject = 2
    }

    /// <summary>Which section of a response a field arrived in.</summary>
    internal enum ResponseFieldSection : byte
    {
        Header = 0,
        Trailer = 1
    }

    /// <summary>Which protocol framed a response field.</summary>
    internal enum ResponseFieldProtocol : byte
    {
        Http11 = 0,
        Http2 = 1
    }

    /// <summary>
    /// The one rule for every field a response carries (#653): the HTTP/1.1 header and trailer
    /// paths and the HTTP/2 header and trailer paths all call <see cref="Validate"/>, so the same
    /// field gets the same verdict on both protocols except where RFC 9113 is stricter.
    /// <list type="bullet">
    /// <item>Name: an RFC 9110 Section 5.1 token. HTTP/2 also forbids uppercase (RFC 9113
    /// Section 8.2.1, whose note says the 9110 rules plus that check cover its minimum).
    /// Violation: <see cref="ResponseFieldVerdict.Reject"/>.</item>
    /// <item>HTTP/2 only: a connection-specific field (RFC 9113 Section 8.2.2) is malformed in
    /// either section. Violation: <see cref="ResponseFieldVerdict.Reject"/>.</item>
    /// <item>Value: RFC 9110 Section 5.5 field-value, VCHAR, obs-text, SP and HTAB only, never
    /// starting or ending with SP/HTAB (HTTP/1.1 strips the surrounding OWS before calling, RFC
    /// 9112 Section 5). NUL, CR, LF, the other C0 controls and DEL reject: Section 5.5 lets a
    /// recipient reject or replace CR/LF/NUL, and rejecting is the conservative choice.
    /// Violation: <see cref="ResponseFieldVerdict.Reject"/>.</item>
    /// <item>Trailer policy: a well-formed trailer whose name is in
    /// <see cref="TrailerFieldValidator.ProhibitedResponseTrailers"/> (framing, routing,
    /// authentication, controls, representation metadata) is <see cref="ResponseFieldVerdict.Drop"/>:
    /// RFC 9110 Section 6.5.1 forbids merging such a field into the headers and notes recipients
    /// commonly discard trailers, so the response itself stays valid.</item>
    /// </list>
    /// Syntax is checked before the trailer policy, so a malformed prohibited trailer still
    /// rejects. Stateless and allocation-free on the accept and drop paths; reasons never echo
    /// the value.
    /// </summary>
    internal static class ResponseFieldValidator
    {
        /// <summary>
        /// Classifies one decoded response field. <paramref name="rejectReason"/> is set only for
        /// <see cref="ResponseFieldVerdict.Reject"/>; it may name the field (a validated token) but
        /// never the value.
        /// </summary>
        internal static ResponseFieldVerdict Validate(
            string name,
            string value,
            ResponseFieldProtocol protocol,
            ResponseFieldSection section,
            out string rejectReason)
        {
            rejectReason = GetNameRejectReason(name, protocol);
            if (rejectReason != null)
                return ResponseFieldVerdict.Reject;

            if (protocol == ResponseFieldProtocol.Http2 && IsConnectionSpecificField(name))
            {
                rejectReason = "field '" + name + "' is connection-specific";
                return ResponseFieldVerdict.Reject;
            }

            rejectReason = GetValueRejectReason(name, value);
            if (rejectReason != null)
                return ResponseFieldVerdict.Reject;

            if (section == ResponseFieldSection.Trailer && IsProhibitedTrailer(name))
                return ResponseFieldVerdict.Drop;

            return ResponseFieldVerdict.Accept;
        }

        /// <summary>
        /// True for a field that must not be used from a trailer section (case-insensitive).
        /// </summary>
        internal static bool IsProhibitedTrailer(string name)
        {
            return name != null && TrailerFieldValidator.ProhibitedResponseTrailers.Contains(name);
        }

        private static string GetNameRejectReason(string name, ResponseFieldProtocol protocol)
        {
            if (string.IsNullOrEmpty(name))
                return "field name is empty";

            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!EncodingHelper.IsRfc9110TChar(c))
                    return "field name is not a valid token";
                if (protocol == ResponseFieldProtocol.Http2 && c >= 'A' && c <= 'Z')
                    return "field name contains an uppercase character";
            }

            return null;
        }

        private static string GetValueRejectReason(string name, string value)
        {
            if (string.IsNullOrEmpty(value))
                return null;

            var span = value.AsSpan();
            int invalid = HttpFieldSyntax.IndexOfInvalidFieldValueChar(span);
            if (invalid >= 0)
                return $"value of field '{name}' contains invalid character 0x{(int)span[invalid]:X2}";

            if (HttpFieldSyntax.IsOws(span[0]) || HttpFieldSyntax.IsOws(span[span.Length - 1]))
                return "value of field '" + name + "' has leading or trailing whitespace";

            return null;
        }

        // RFC 9113 Section 8.2.2. Names reaching here are lowercase tokens (HTTP/2 name rule).
        private static bool IsConnectionSpecificField(string name)
        {
            switch (name)
            {
                case "connection":
                case "keep-alive":
                case "proxy-connection":
                case "transfer-encoding":
                case "upgrade":
                    return true;
                default:
                    return false;
            }
        }
    }
}
