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
                        copiedValues.Add(RedactUrlHeaderValue(name, value));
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

        // Location, Content-Location, Referer, Link and Refresh carry URLs: user-info and the sensitive query
        // values are redacted like the match key's query (#1067), so a replayed redirect still matches the
        // recorded next hop. A key-less query component is replaced whole, as in the key, and the fragment, which
        // may carry a token, is dropped (RFC 3986 sections 3.4, 3.5; #1404). Any other value is returned as is.
        private string RedactUrlHeaderValue(string name, string value)
        {
            return UrlRedaction.RedactUrlHeaderValue(
                name,
                value,
                _redactionPolicy.QueryParameterPredicate,
                _redactionPolicy.RedactedValue,
                redactOpaqueParts: true);
        }

        // RFC 9530 and the fields it obsoletes (Digest, RFC 3230; Content-MD5, RFC 1864). They are unsalted digests of
        // the body as sent: next to a redacted body a short secret could be guessed from them, and a client that checks
        // them would reject the replayed body (#1860).
        private static bool IsBodyDigestHeader(string name)
        {
            return string.Equals(name, "Content-Digest", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Repr-Digest", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Digest", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Content-MD5", StringComparison.OrdinalIgnoreCase);
        }

        private static void RemoveBodyDigests(Dictionary<string, List<string>> storedHeaders)
        {
            storedHeaders.Remove("Content-Digest");
            storedHeaders.Remove("Repr-Digest");
            storedHeaders.Remove("Digest");
            storedHeaders.Remove("Content-MD5");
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

            // No media type is named: the content decides (JSON, form or None; see UntypedBodyProbe).
            Unknown,
            Json,
            FormUrlEncoded,
            MultipartFormData,

            // Has to be redacted but cannot be: several media types, or a content coding that cannot be decoded.
            Unredactable
        }

        // Finds out how to redact a body, and removes its content codings when it has to be parsed for that
        // (gzip, x-gzip, deflate; bounded by MaxRecordBytes). For None content is the body as received; with a
        // failure (a coding that cannot be decoded) the kind is Unredactable. The failure names no body bytes.
        // requireComplete: see TryDecodeContentCoding.
        private RedactableBodyKind PrepareForRedaction(
            ReadOnlyMemory<byte> body,
            HttpHeaders headers,
            List<string> codings,
            bool requireComplete,
            out ReadOnlyMemory<byte> content,
            out string contentType,
            out string failure)
        {
            content = body;
            failure = null;
            var kind = ClassifyContentType(headers, out contentType);
            if (!BodyNeedsRedaction(kind))
                return RedactableBodyKind.None;
            if (kind == RedactableBodyKind.Unredactable)
                return kind;

            for (int i = (codings?.Count ?? 0) - 1; i >= 0; i--)
            {
                if (!TryDecodeContentCoding(
                        content, codings[i], _maxRecordBytes, requireComplete, out var decoded, out failure))
                    return RedactableBodyKind.Unredactable;

                content = decoded;
            }

            if (kind != RedactableBodyKind.Unknown)
                return kind;

            kind = ClassifyUntypedBody(content.Span);
            if (kind == RedactableBodyKind.None)
                content = body;
            return kind;
        }

        // The redacted body as a new array, or null when redaction changes nothing. Fails closed: a JSON, form or
        // multipart body that cannot be parsed, or whose redacted form cannot be serialized, is replaced by the
        // placeholder instead of being stored raw (#93, #1368); replaced then says so.
        private byte[] RedactBody(
            RedactableBodyKind kind,
            ReadOnlyMemory<byte> body,
            string contentType,
            out bool replaced)
        {
            replaced = false;
            if (body.IsEmpty)
                return null;

            switch (kind)
            {
                case RedactableBodyKind.Json:
                    return RedactJsonBody(body, out replaced);
                case RedactableBodyKind.FormUrlEncoded:
                    return RedactFormBody(body, out replaced);
                case RedactableBodyKind.MultipartFormData:
                    return RedactMultipartBody(body, contentType, out replaced);
                case RedactableBodyKind.Unredactable:
                    replaced = true;
                    return RedactUnparseableBody("JSON, form or multipart", "Content-Type names several media types");
                default:
                    return null;
            }
        }

        // The request body as it is recorded and hashed for the match key; Record and Replay both use this, so they
        // agree (#1861). A body that needs no redaction is returned as is, not copied. A body that cannot be redacted
        // is recorded as the placeholder and is not compared: hashing the placeholder would give all such bodies one
        // key without saying so. Only an uncoded body whose one media type is JSON, form or multipart is compared by
        // the placeholder when it cannot be parsed, because version-2 recordings match on that hash. For the same
        // reason a cut coding is no failure here (#1868): what it decodes to is the body, if that can be parsed.
        // changed: the result is not the body the request carries, but memory of its own.
        private ReadOnlyMemory<byte> PrepareRequestBody(
            ReadOnlyMemory<byte> body,
            HttpHeaders headers,
            out bool changed,
            out bool compared)
        {
            changed = false;
            compared = true;
            if (body.IsEmpty)
                return body;

            var codings = GetContentCodings(headers);
            var kind = PrepareForRedaction(
                body, headers, codings, requireComplete: false, out var content, out var contentType, out var failure);
            if (kind == RedactableBodyKind.None)
                return body;

            var replaced = true;
            var redacted = failure != null
                ? RedactUnparseableBody("content-coded", failure)
                : RedactBody(kind, content, contentType, out replaced);
            // contentType is null when the content, not a media type, made this a JSON or form body.
            compared = !replaced ||
                       (kind != RedactableBodyKind.Unredactable && codings == null && contentType != null);
            changed = codings != null || redacted != null;
            return redacted ?? content;
        }

        // RFC 9110 section 8.4: Content-Encoding describes the stored representation, and section 8.6:
        // Content-Length is the stored body's length. Redaction parses the body, so a JSON or form body sent
        // with a content coding is decoded first and stored as identity, without Content-Encoding. A coding it
        // cannot decode fails the recording rather than storing a placeholder under the old coding (#1078).
        // Content-Length is rewritten, and a digest of the body dropped, whenever the stored body differs from the
        // received one. A body redaction leaves alone is stored as the received array. exchangeFailed: the transport
        // reported an error, so a cut body is expected, and Replay delivers the error without the body.
        private bool TryPrepareResponseBody(
            byte[] received,
            bool exchangeFailed,
            HttpHeaders headers,
            Dictionary<string, List<string>> storedHeaders,
            out byte[] storedBody,
            out string failure)
        {
            var codings = GetContentCodings(headers);
            var kind = PrepareForRedaction(
                received,
                headers,
                codings,
                requireComplete: !exchangeFailed,
                out var content,
                out var contentType,
                out failure);
            if (failure != null)
            {
                failure += " Recordings never store an unredacted body or a placeholder under the original coding: " +
                           "if the coding is the problem, remove it from the request's Accept-Encoding while recording.";
                storedBody = null;
                return false;
            }

            storedBody = RedactBody(kind, content, contentType, out _) ?? ToExactByteArray(content);
            if (codings != null && kind != RedactableBodyKind.None)
                storedHeaders.Remove("Content-Encoding");

            if (ReferenceEquals(storedBody, received))
                return true;

            RemoveBodyDigests(storedHeaders);
            if (storedHeaders.ContainsKey("Content-Length"))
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
                case RedactableBodyKind.Unknown:
                case RedactableBodyKind.FormUrlEncoded:
                case RedactableBodyKind.MultipartFormData:
                case RedactableBodyKind.Unredactable:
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
        // requireComplete: a coding that is cut or fails its checksum is a failure, and not a shorter body (#1868).
        // Without it the platform's stream decides, which reports many of these as the end of the body.
        private static bool TryDecodeContentCoding(
            ReadOnlyMemory<byte> input,
            string coding,
            long maxBytes,
            bool requireComplete,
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
                          "deflate can).";
                return false;
            }

            byte[] chunk = null;
            try
            {
                if (!MemoryMarshal.TryGetArray(input, out var segment) || segment.Array == null)
                    segment = new ArraySegment<byte>(input.ToArray());
                using var inflater = requireComplete
                    ? new CheckedInflateStream(segment, isGzip)
                    : OpenPlatformInflater(segment, isGzip);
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
            catch (IncompleteCodingException ex)
            {
                failure = "the " + coding + " body could not be decoded for redaction: " + ex.Message;
                return false;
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

        private static Stream OpenPlatformInflater(ArraySegment<byte> input, bool isGzip)
        {
            var source = new MemoryStream(input.Array, input.Offset, input.Count, writable: false);
            // RFC 9110 section 8.4.1.2: "deflate" is the zlib format; raw DEFLATE is accepted as well.
            if (!isGzip && HasZlibHeader(input))
                source.Position = 2;

            return isGzip
                ? (Stream)new GZipStream(source, CompressionMode.Decompress)
                : new DeflateStream(source, CompressionMode.Decompress);
        }

        // RFC 1950: CM 8 (deflate), CINFO <= 7, FCHECK makes CMF*256+FLG a multiple of 31.
        internal static bool HasZlibHeader(ReadOnlySpan<byte> input)
        {
            if (input.Length < 2)
                return false;
            int cmf = input[0];
            int flg = input[1];
            return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && ((cmf << 8) | flg) % 31 == 0;
        }

        // Classifies as the HTTP Monitor (MonitorBodyRedaction) and the error body copy (JsonErrorBody) do (#1859), so a
        // body they hide is not recorded. Every Content-Type value counts, over several header lines or in a comma
        // list; a list item without '/' is a parameter value that contained a comma. No media type at all is Unknown
        // (RFC 9110 section 8.3: the recipient may examine the data); several, one of them redactable, are ambiguous
        // and fail closed. contentType is the header value that names the media type.
        private static RedactableBodyKind ClassifyContentType(HttpHeaders headers, out string contentType)
        {
            contentType = null;
            var values = headers?.GetValues("Content-Type");
            var kind = RedactableBodyKind.None;
            var mediaTypes = 0;
            for (int i = 0; i < (values?.Count ?? 0); i++)
            {
                var parts = (values[i] ?? string.Empty).Split(',');
                for (int j = 0; j < parts.Length; j++)
                {
                    var separator = parts[j].IndexOf(';');
                    var mediaType = (separator >= 0 ? parts[j].Substring(0, separator) : parts[j]).Trim();
                    if (mediaType.IndexOf('/') < 0)
                        continue;

                    mediaTypes++;
                    var partKind = ClassifyMediaType(mediaType);
                    if (partKind != RedactableBodyKind.None)
                    {
                        kind = partKind;
                        contentType = values[i];
                    }
                }
            }

            if (mediaTypes == 0)
                return RedactableBodyKind.Unknown;

            return kind != RedactableBodyKind.None && mediaTypes > 1 ? RedactableBodyKind.Unredactable : kind;
        }

        // RFC 6839 section 3.1: any media type with the "+json" structured syntax suffix is JSON.
        private static RedactableBodyKind ClassifyMediaType(string mediaType)
        {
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

        // Json, FormUrlEncoded or None: how a body without a media type, and without a content coding, is redacted.
        private RedactableBodyKind ClassifyUntypedBody(ReadOnlySpan<byte> body)
        {
            var probe = new UntypedBodyProbe(_redactionPolicy);
            probe.Read(body);
            return probe.Kind;
        }

        // The body may come in chunks. Kind is final once it is Json; until the end of the body, a later byte may still
        // make a form of it, or show that it is none.
        private struct UntypedBodyProbe
        {
            private readonly bool _redactsJson;
            private JsonShapeProbe _json;
            private UntypedFormProbe _form;

            internal UntypedBodyProbe(RedactionSnapshot policy)
            {
                _redactsJson = policy.JsonBodyFieldNameCount > 0;
                _json = new JsonShapeProbe();
                _form = new UntypedFormProbe(policy.FormFieldPredicate);
            }

            internal RedactableBodyKind Kind =>
                _json.IsJson ? (_redactsJson ? RedactableBodyKind.Json : RedactableBodyKind.None)
                : _form.IsForm ? RedactableBodyKind.FormUrlEncoded
                : RedactableBodyKind.None;

            internal void Read(ReadOnlySpan<byte> bytes)
            {
                _json.Read(bytes);
                if (!_json.IsJson)
                    _form.Read(bytes);
            }
        }

        // Whether a body starts like a JSON object or array, after a UTF-8 byte order mark (RFC 8259 section 8.1) and
        // whitespace. The body may come in chunks; not decided at its end means it does not.
        private struct JsonShapeProbe
        {
            private int _bomBytes;
            private bool _pastBom;

            internal bool IsDecided { get; private set; }
            internal bool IsJson { get; private set; }

            internal void Read(ReadOnlySpan<byte> bytes)
            {
                for (int i = 0; i < bytes.Length && !IsDecided; i++)
                {
                    var b = bytes[i];
                    if (!_pastBom)
                    {
                        if (b == (_bomBytes == 0 ? 0xEF : _bomBytes == 1 ? 0xBB : 0xBF))
                        {
                            _pastBom = ++_bomBytes == 3;
                            continue;
                        }

                        _pastBom = true;
                        if (_bomBytes > 0)
                        {
                            IsDecided = true;
                            return;
                        }
                    }

                    if (b == ' ' || b == '\t' || b == '\r' || b == '\n')
                        continue;

                    IsDecided = true;
                    IsJson = b == '{' || b == '[';
                }
            }
        }

        private byte[] RedactJsonBody(ReadOnlyMemory<byte> body, out bool replaced)
        {
            replaced = false;
            if (_redactionPolicy.JsonBodyFieldNameCount == 0)
                return null;

            try
            {
                // Through the bridge: without TurboHTTP.JSON a recording cannot be saved, and the body is not kept.
                var placeholder = Utf8.GetBytes(SerializeJson(_redactionPolicy.RedactedValue));
                if (!JsonBodyRedactor.TryRedact(body, _redactionPolicy, placeholder, out var redacted))
                {
                    replaced = true;
                    return RedactUnparseableBody("JSON", "not a JSON text within the parser's limits");
                }

                return redacted;
            }
            catch (Exception ex)
            {
                replaced = true;
                return RedactUnparseableBody("JSON", ex.GetType().Name);
            }
        }

        // application/x-www-form-urlencoded: names are percent- and '+'-decoded before matching; the
        // value of a sensitive field is replaced and every other byte is kept as recorded. The bytes are walked twice,
        // to measure and to write, so the result is the only copy (#1791).
        private byte[] RedactFormBody(ReadOnlyMemory<byte> body, out bool replaced)
        {
            replaced = false;
            // Nothing to redact: keep the body as is, as BodyNeedsRedaction (and so the replay key) assumes. Even a
            // body that is not UTF-8 is not replaced by the placeholder then.
            if (_redactionPolicy.JsonBodyFieldNameCount == 0 && _redactionPolicy.QueryParameterNameCount == 0)
                return null;

            try
            {
                StrictUtf8.GetCharCount(body.Span); // throws when the body is not UTF-8

                byte[] placeholder = null;
                int length = WriteRedactedForm(body.Span, null, ref placeholder);
                if (placeholder == null)
                    return null;

                var redacted = new byte[length];
                WriteRedactedForm(body.Span, redacted, ref placeholder);
                return redacted;
            }
            catch (Exception ex)
            {
                replaced = true;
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
        private byte[] RedactMultipartBody(ReadOnlyMemory<byte> body, string contentType, out bool replaced)
        {
            replaced = false;
            if (_redactionPolicy.JsonBodyFieldNameCount == 0 && _redactionPolicy.QueryParameterNameCount == 0)
                return null;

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
                    return null;
                default:
                    replaced = true;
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
