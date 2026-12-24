using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Testing
{
    public sealed partial class RecordReplayTransport
    {
        // Immutable copy of the caller's RecordReplayRedactionPolicy, taken by the constructor (#1083): a later
        // change to the caller's sets or placeholder never reaches a transport that is recording, the sets are
        // never read while the caller mutates them, the names are normalized once, and the placeholder is never
        // null. Field names are matched as characters, so redacting a body allocates nothing per field (#1791).
        private sealed class RedactionSnapshot
        {
            private readonly HashSet<string> _headerNames;
            private readonly bool _matchSensitiveHeaderPatterns;
            private readonly string[] _queryNames;
            private readonly string[] _normalizedQueryNames;
            private readonly string[] _jsonFieldNames;
            private readonly string[] _normalizedJsonFieldNames;

            internal RedactionSnapshot(RecordReplayRedactionPolicy policy)
            {
                _headerNames = new HashSet<string>(policy.HeaderNames, StringComparer.OrdinalIgnoreCase);
                _matchSensitiveHeaderPatterns = policy.MatchSensitiveHeaderPatterns;
                _queryNames = policy.QueryParameterNames.ToArray();
                _normalizedQueryNames = Normalize(_queryNames);
                _jsonFieldNames = policy.JsonBodyFieldNames.ToArray();
                _normalizedJsonFieldNames = Normalize(_jsonFieldNames);
                RedactedValue = policy.RedactedValue ?? RecordReplayRedactionPolicy.DefaultRedactedValue;
                QueryParameterPredicate = ShouldRedactQueryParameter;
                FormFieldPredicate = name => ShouldRedactFormField(name);
            }

            internal string RedactedValue { get; }
            internal int QueryParameterNameCount => _queryNames.Length;
            internal int JsonBodyFieldNameCount => _jsonFieldNames.Length;
            internal Func<string, bool> QueryParameterPredicate { get; }
            internal Func<string, bool> FormFieldPredicate { get; }

            // Same rules as RecordReplayRedactionPolicy.ShouldRedactHeader.
            internal bool ShouldRedactHeader(string headerName)
            {
                if (string.IsNullOrWhiteSpace(headerName))
                    return false;

                return _headerNames.Contains(headerName)
                       || (_matchSensitiveHeaderPatterns && SensitiveHeaders.MatchesPattern(headerName.Trim()));
            }

            internal bool ShouldRedactQueryParameter(string queryKey)
            {
                return Matches(_queryNames, _normalizedQueryNames, queryKey);
            }

            internal bool ShouldRedactJsonField(ReadOnlySpan<char> fieldName)
            {
                return Matches(_jsonFieldNames, _normalizedJsonFieldNames, fieldName);
            }

            internal bool ShouldRedactFormField(ReadOnlySpan<char> fieldName)
            {
                return Matches(_jsonFieldNames, _normalizedJsonFieldNames, fieldName)
                       || Matches(_queryNames, _normalizedQueryNames, fieldName);
            }

            private static string[] Normalize(string[] names)
            {
                return names.Select(RedactionDefaults.NormalizeFieldName).Distinct(StringComparer.Ordinal).ToArray();
            }

            // Same result as RecordReplayRedactionPolicy.MatchesNormalized.
            private static bool Matches(string[] names, string[] normalizedNames, ReadOnlySpan<char> candidate)
            {
                if (candidate.IsWhiteSpace())
                    return false;

                foreach (var name in names)
                {
                    if (candidate.Equals(name, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                foreach (var name in normalizedNames)
                {
                    if (NormalizesTo(candidate, name))
                        return true;
                }

                return false;
            }

            // Whether RedactionDefaults.NormalizeFieldName(candidate) is the normalized name.
            private static bool NormalizesTo(ReadOnlySpan<char> candidate, string normalized)
            {
                int matched = 0;
                foreach (char c in candidate)
                {
                    if (c == '_' || c == '-' || c == '.' || c == ' ')
                        continue;
                    if (matched == normalized.Length || normalized[matched] != char.ToLowerInvariant(c))
                        return false;
                    matched++;
                }

                return matched == normalized.Length;
            }
        }

        private Dictionary<string, List<string>> ToDictionary(HttpHeaders headers, bool redact)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (headers == null)
                return result;

            foreach (var field in headers.Fields)
            {
                var name = field.Name;
                var values = field.Values;
                var copiedValues = new List<string>(values.Count);
                for (int i = 0; i < values.Count; i++)
                {
                    var value = values[i] ?? string.Empty;
                    if (redact && _redactionPolicy.ShouldRedactHeader(name))
                    {
                        copiedValues.Add(_redactionPolicy.RedactedValue);
                    }
                    else if (redact)
                    {
                        // Location, Content-Location, Referer, Link and Refresh carry URLs: user-info and the
                        // sensitive query values are redacted like the match key's query (#1067), so a
                        // replayed redirect still matches the recorded next hop. A key-less query component is
                        // replaced whole, as in the key, and the fragment, which may carry a token, is dropped
                        // (RFC 3986 sections 3.4, 3.5; #1404).
                        copiedValues.Add(UrlRedaction.RedactUrlHeaderValue(
                            name,
                            value,
                            _redactionPolicy.QueryParameterPredicate,
                            _redactionPolicy.RedactedValue,
                            redactOpaqueParts: true));
                    }
                    else
                    {
                        copiedValues.Add(value);
                    }
                }
                result[name] = copiedValues;
            }

            return result;
        }

        private static HttpHeaders FromDictionary(Dictionary<string, List<string>> headers)
        {
            var result = new HttpHeaders();
            if (headers == null)
                return result;

            foreach (var pair in headers)
            {
                if (pair.Value == null || pair.Value.Count == 0)
                {
                    result.Set(pair.Key, string.Empty);
                    continue;
                }

                result.Set(pair.Key, pair.Value[0] ?? string.Empty);
                for (int i = 1; i < pair.Value.Count; i++)
                {
                    result.Add(pair.Key, pair.Value[i] ?? string.Empty);
                }
            }

            return result;
        }

        private enum RedactableBodyKind
        {
            None,
            Json,
            FormUrlEncoded,
            MultipartFormData
        }

        // Fails closed: a JSON, form or multipart body that cannot be parsed, or whose redacted form cannot
        // be serialized, is replaced by the placeholder instead of being stored raw (#93, #1368).
        private byte[] RedactBodyIfNeeded(ReadOnlyMemory<byte> body, HttpHeaders headers)
        {
            if (body.IsEmpty)
                return null;

            var contentType = headers?.Get("Content-Type");
            switch (ClassifyBody(contentType))
            {
                case RedactableBodyKind.Json:
                    return RedactJsonBody(body);
                case RedactableBodyKind.FormUrlEncoded:
                    return RedactFormBody(body);
                case RedactableBodyKind.MultipartFormData:
                    return RedactMultipartBody(body, contentType);
                default:
                    return ToExactByteArray(body);
            }
        }

        // RFC 9110 section 8.4: Content-Encoding describes the stored representation, and section 8.6:
        // Content-Length is the stored body's length. Redaction parses the body, so a JSON or form body sent
        // with a content coding is decoded first (gzip, x-gzip, deflate; bounded by MaxRecordBytes) and
        // stored as identity, without Content-Encoding. A coding it cannot decode fails the recording rather
        // than storing a placeholder under the old coding (#1078). Content-Length is rewritten whenever the
        // stored body differs from the received one. A body redaction leaves alone is stored as the received array.
        private bool TryPrepareResponseBody(
            byte[] received,
            HttpHeaders headers,
            Dictionary<string, List<string>> storedHeaders,
            out byte[] storedBody,
            out string failure)
        {
            failure = null;
            var bodyForRedaction = received;

            var codings = GetContentCodings(headers);
            if (codings != null && BodyNeedsRedaction(ClassifyBody(headers.Get("Content-Type"))))
            {
                for (int i = codings.Count - 1; i >= 0; i--)
                {
                    if (!TryDecodeContentCoding(bodyForRedaction, codings[i], _maxRecordBytes, out var decoded, out failure))
                    {
                        storedBody = null;
                        return false;
                    }

                    bodyForRedaction = decoded;
                }

                storedHeaders.Remove("Content-Encoding");
            }

            storedBody = RedactBodyIfNeeded(new ReadOnlyMemory<byte>(bodyForRedaction), headers);
            if (!ReferenceEquals(storedBody, received) && storedHeaders.ContainsKey("Content-Length"))
            {
                storedHeaders["Content-Length"] = new List<string>
                {
                    (storedBody?.Length ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)
                };
            }

            return true;
        }

        private bool BodyNeedsRedaction(RedactableBodyKind kind)
        {
            switch (kind)
            {
                case RedactableBodyKind.Json:
                    return _redactionPolicy.JsonBodyFieldNameCount > 0;
                case RedactableBodyKind.FormUrlEncoded:
                case RedactableBodyKind.MultipartFormData:
                    return _redactionPolicy.JsonBodyFieldNameCount > 0 ||
                           _redactionPolicy.QueryParameterNameCount > 0;
                default:
                    return false;
            }
        }

        // The codings in the order they were applied, without "identity"; null when there are none.
        private static List<string> GetContentCodings(HttpHeaders headers)
        {
            var values = headers?.GetValues("Content-Encoding");
            if (values == null)
                return null;

            List<string> codings = null;
            for (int i = 0; i < values.Count; i++)
            {
                var parts = (values[i] ?? string.Empty).Split(',');
                for (int j = 0; j < parts.Length; j++)
                {
                    var coding = parts[j].Trim();
                    if (coding.Length == 0 || coding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                        continue;
                    codings ??= new List<string>();
                    codings.Add(coding);
                }
            }

            return codings;
        }

        // Decodes into pooled segments and then into one array of the exact size, which the caller owns: two copies of
        // the decoded body at most (#1846). The segments and the chunk go back to the pool on every path.
        private static bool TryDecodeContentCoding(
            byte[] input,
            string coding,
            long maxBytes,
            out byte[] decoded,
            out string failure)
        {
            decoded = null;
            failure = null;
            var isGzip = coding.Equals("gzip", StringComparison.OrdinalIgnoreCase) ||
                         coding.Equals("x-gzip", StringComparison.OrdinalIgnoreCase);
            if (!isGzip && !coding.Equals("deflate", StringComparison.OrdinalIgnoreCase))
            {
                failure = "Content-Encoding '" + coding + "' cannot be decoded for redaction (gzip, x-gzip and " +
                          "deflate can). Recordings never store an unredacted body or a placeholder under the " +
                          "original coding: remove the coding from the request's Accept-Encoding while recording.";
                return false;
            }

            byte[] chunk = null;
            try
            {
                using var source = new MemoryStream(input ?? Array.Empty<byte>(), writable: false);
                // RFC 9110 section 8.4.1.2: "deflate" is the zlib format; raw DEFLATE is accepted as well.
                if (!isGzip && HasZlibHeader(input))
                    source.Position = 2;

                using Stream inflater = isGzip
                    ? new GZipStream(source, CompressionMode.Decompress)
                    : new DeflateStream(source, CompressionMode.Decompress);
                using var output = new SegmentedBuffer();
                chunk = ByteArrayPool.Rent(DrainChunkBytes);
                int read;
                while ((read = inflater.Read(chunk, 0, DrainChunkBytes)) > 0)
                {
                    if (output.Length + read > maxBytes)
                    {
                        failure = "the decoded " + coding + " body exceeds RecordReplayTransportOptions.MaxRecordBytes (" +
                                  maxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                                  " bytes). Recordings are never truncated: raise MaxRecordBytes.";
                        return false;
                    }

                    output.Write(chunk.AsSpan(0, read));
                }

                decoded = output.ToArray();
                return true;
            }
            catch (Exception ex)
            {
                failure = "the " + coding + " body could not be decoded for redaction (" + ex.GetType().Name + ").";
                return false;
            }
            finally
            {
                ByteArrayPool.Return(chunk);
            }
        }

        // RFC 1950: CM 8 (deflate), CINFO <= 7, FCHECK makes CMF*256+FLG a multiple of 31.
        private static bool HasZlibHeader(byte[] input)
        {
            if (input == null || input.Length < 2)
                return false;
            int cmf = input[0];
            int flg = input[1];
            return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && ((cmf << 8) | flg) % 31 == 0;
        }

        // RFC 6839 section 3.1: any media type with the "+json" structured syntax suffix is JSON.
        private static RedactableBodyKind ClassifyBody(string contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType))
                return RedactableBodyKind.None;

            var separator = contentType.IndexOf(';');
            var mediaType = (separator >= 0 ? contentType.Substring(0, separator) : contentType).Trim();

            if (mediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
                return RedactableBodyKind.FormUrlEncoded;

            if (MultipartFormRedaction.IsFormDataMediaType(mediaType))
                return RedactableBodyKind.MultipartFormData;

            if (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
                mediaType.Equals("text/json", StringComparison.OrdinalIgnoreCase) ||
                mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            {
                return RedactableBodyKind.Json;
            }

            return RedactableBodyKind.None;
        }

        private byte[] RedactJsonBody(ReadOnlyMemory<byte> body)
        {
            if (_redactionPolicy.JsonBodyFieldNameCount == 0)
                return ToExactByteArray(body);

            try
            {
                // Through the bridge: without TurboHTTP.JSON a recording cannot be saved, and the body is not kept.
                var placeholder = Utf8.GetBytes(SerializeJson(_redactionPolicy.RedactedValue));
                if (!JsonBodyRedactor.TryRedact(body, _redactionPolicy, placeholder, out var redacted))
                    return RedactUnparseableBody("JSON", "not a JSON text within the parser's limits");

                return redacted ?? ToExactByteArray(body);
            }
            catch (Exception ex)
            {
                return RedactUnparseableBody("JSON", ex.GetType().Name);
            }
        }

        // application/x-www-form-urlencoded: names are percent- and '+'-decoded before matching; the
        // value of a sensitive field is replaced and every other byte is kept as recorded. The bytes are walked twice,
        // to measure and to write, so the result is the only copy (#1791).
        private byte[] RedactFormBody(ReadOnlyMemory<byte> body)
        {
            // Nothing to redact: keep the body as is, as BodyNeedsRedaction (and so the replay key) assumes. Even a
            // body that is not UTF-8 is not replaced by the placeholder then.
            if (_redactionPolicy.JsonBodyFieldNameCount == 0 && _redactionPolicy.QueryParameterNameCount == 0)
                return ToExactByteArray(body);

            try
            {
                StrictUtf8.GetCharCount(body.Span); // throws when the body is not UTF-8

                byte[] placeholder = null;
                int length = WriteRedactedForm(body.Span, null, ref placeholder);
                if (placeholder == null)
                    return ToExactByteArray(body);

                var redacted = new byte[length];
                WriteRedactedForm(body.Span, redacted, ref placeholder);
                return redacted;
            }
            catch (Exception ex)
            {
                return RedactUnparseableBody("form", ex.GetType().Name);
            }
        }

        // Returns the length of the redacted form; writes it unless output is null. The placeholder is set at the
        // first sensitive field: null afterwards means there is none.
        private int WriteRedactedForm(ReadOnlySpan<byte> body, byte[] output, ref byte[] placeholder)
        {
            int length = 0;
            while (true)
            {
                int separator = body.IndexOf((byte)'&');
                var pair = separator < 0 ? body : body.Slice(0, separator);
                int equals = pair.IndexOf((byte)'=');
                if (equals >= 0 && IsSensitiveFormName(pair.Slice(0, equals)))
                {
                    placeholder ??= Utf8.GetBytes(Uri.EscapeDataString(_redactionPolicy.RedactedValue));
                    Append(pair.Slice(0, equals + 1), output, ref length);
                    Append(placeholder, output, ref length);
                }
                else
                {
                    Append(pair, output, ref length);
                }

                if (separator < 0)
                    return length;

                Append(body.Slice(separator, 1), output, ref length);
                body = body.Slice(separator + 1);
            }

            static void Append(ReadOnlySpan<byte> bytes, byte[] output, ref int length)
            {
                if (output != null)
                    bytes.CopyTo(output.AsSpan(length));
                length = checked(length + bytes.Length);
            }
        }

        private bool IsSensitiveFormName(ReadOnlySpan<byte> rawName)
        {
            const int stackChars = 256;
            char[] rented = rawName.Length > stackChars ? ArrayPool<char>.Shared.Rent(rawName.Length) : null;
            Span<char> name = rented ?? stackalloc char[stackChars];
            try
            {
                name = name.Slice(0, Utf8.GetChars(rawName, name));
                bool onlyAsciiEscapes = true;
                for (int i = 0; i < name.Length; i++)
                {
                    if (name[i] == '+')
                        name[i] = ' ';
                    else if (name[i] == '%')
                        onlyAsciiEscapes &= AsciiEscapeAt(name, i) >= 0;
                }

                // A malformed escape or one that is not ASCII is left to Uri, whose answer depends on the runtime.
                if (!onlyAsciiEscapes)
                    return _redactionPolicy.ShouldRedactFormField(Uri.UnescapeDataString(name.ToString()));

                int length = 0;
                for (int i = 0; i < name.Length; i++)
                {
                    int escaped = AsciiEscapeAt(name, i);
                    name[length++] = escaped >= 0 ? (char)escaped : name[i];
                    if (escaped >= 0)
                        i += 2;
                }

                return _redactionPolicy.ShouldRedactFormField(name.Slice(0, length));
            }
            finally
            {
                if (rented != null)
                    ArrayPool<char>.Shared.Return(rented);
            }
        }

        // The character of a "%00" to "%7F" at index, or -1.
        private static int AsciiEscapeAt(ReadOnlySpan<char> text, int index)
        {
            if (text[index] != '%' || text.Length - index < 3)
                return -1;

            int high = HexValue(text[index + 1]);
            int low = HexValue(text[index + 2]);
            return high >= 0 && high < 8 && low >= 0 ? (high << 4) | low : -1;
        }

        // multipart/form-data (RFC 7578): a part whose Content-Disposition name is a sensitive form field has
        // its content replaced; every other byte is kept. A body the bounded parser rejects (no boundary,
        // no close delimiter, a part without a name, too many parts) is kept only as the placeholder.
        private byte[] RedactMultipartBody(ReadOnlyMemory<byte> body, string contentType)
        {
            if (_redactionPolicy.JsonBodyFieldNameCount == 0 && _redactionPolicy.QueryParameterNameCount == 0)
                return ToExactByteArray(body);

            switch (MultipartFormRedaction.Redact(
                        body.Span,
                        contentType,
                        _redactionPolicy.FormFieldPredicate,
                        _redactionPolicy.RedactedValue,
                        out var redacted))
            {
                case MultipartFormRedaction.Outcome.Redacted:
                    return redacted;
                case MultipartFormRedaction.Outcome.Unchanged:
                    return ToExactByteArray(body);
                default:
                    return RedactUnparseableBody("multipart/form-data", "malformed, truncated or over the part limits");
            }
        }

        private byte[] RedactUnparseableBody(string kind, string reason)
        {
            Log($"RecordReplay redaction: {kind} body could not be parsed ({reason}); " +
                "it is recorded as the redaction placeholder.");
            return Utf8.GetBytes(_redactionPolicy.RedactedValue);
        }

        private static byte[] ToExactByteArray(ReadOnlyMemory<byte> body)
        {
            if (body.IsEmpty)
                return null;

            if (MemoryMarshal.TryGetArray(body, out var segment) && segment.Array != null)
            {
                if (segment.Offset == 0 && segment.Count == segment.Array.Length)
                    return segment.Array;

                var copy = new byte[segment.Count];
                Buffer.BlockCopy(segment.Array, segment.Offset, copy, 0, segment.Count);
                return copy;
            }

            return body.ToArray();
        }
    }
}
