using System;
using System.Collections.Generic;
using System.Text;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Redacts sensitive fields of JSON, <c>application/x-www-form-urlencoded</c> and <c>multipart/form-data</c>
    /// bodies captured by the HTTP Monitor and written to its exports (#1058, #1368). Field names, matching and the placeholder are
    /// the shared Core defaults (<see cref="RedactionDefaults"/>, #1082), the same ones RecordReplay recordings
    /// use by default: JSON fields match the default JSON field names, form fields
    /// match those or the default query-parameter names, ignoring case and the separators <c>_</c>,
    /// <c>-</c>, <c>.</c> and spaces; a matching field's whole value becomes
    /// <see cref="RedactionPolicy.RedactedValue"/>. A multipart part is a form field named by its
    /// Content-Disposition <c>name</c> (RFC 7578 section 4.2); see <see cref="MultipartFormRedaction"/>.
    /// </summary>
    /// <remarks>
    /// Fails closed: a JSON, form or multipart body that cannot be parsed (invalid UTF-8, malformed or
    /// truncated JSON or multipart, nesting deeper than <see cref="MaxJsonDepth"/>, multipart over the
    /// <see cref="MultipartFormRedaction"/> bounds), that still carries a content coding, whose
    /// media type is ambiguous, or whose redacted form would exceed the caller's byte bound is replaced by
    /// the placeholder. Other media types are returned unchanged, coded or not. A body without a media type is
    /// JSON when it starts like a JSON object or array, and a form when <see cref="UntypedFormProbe"/> says so
    /// (#1872); one that still carries a content coding shows neither and becomes the placeholder (#1891).
    /// Pure functions, safe on any thread.
    /// </remarks>
    internal static class MonitorBodyRedaction
    {
        /// <summary>Deepest JSON nesting the scanner walks; deeper documents are replaced by the placeholder.</summary>
        internal const int MaxJsonDepth = 64;

        // The shared Core tables (#1082), also used by the JSON error body and RecordReplay recordings.
        internal static readonly string[] DefaultJsonFieldNames = RedactionDefaults.JsonFieldNames;

        internal static readonly string[] DefaultQueryParameterNames = RedactionDefaults.QueryParameterNames;

        private static readonly HashSet<string> NormalizedJsonFields = RedactionDefaults.BuildNormalizedSet(DefaultJsonFieldNames);

        private static readonly HashSet<string> NormalizedFormFields =
            RedactionDefaults.BuildNormalizedSet(DefaultJsonFieldNames, DefaultQueryParameterNames);

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private static readonly Func<string, bool> IsSensitiveFormFieldPredicate = IsSensitiveFormField;

        private const string RedactedJsonValue = "\"" + RedactionPolicy.RedactedValue + "\"";

        private enum BodyKind
        {
            None,
            Json,
            FormUrlEncoded,
            MultipartFormData,
            Unredactable
        }

        /// <summary>
        /// Redacts <paramref name="body"/> by the media type in <paramref name="headers"/>. Returns <c>true</c>
        /// and the bytes to keep instead in <paramref name="redacted"/> when the body changed (sensitive
        /// fields replaced, or the whole body replaced by the placeholder when redaction cannot run);
        /// <c>false</c> when the body is kept as it is.
        /// </summary>
        /// <param name="body">Captured body bytes (a prefix when <paramref name="isTruncated"/>).</param>
        /// <param name="headers">Captured headers of the same message (Content-Type, Content-Encoding).</param>
        /// <param name="isTruncated">Whether <paramref name="body"/> is only a prefix of the message body.</param>
        /// <param name="maxRedactedBytes">Largest redacted body kept; a larger one becomes the placeholder.</param>
        /// <param name="redacted">The replacement body when the method returns <c>true</c>.</param>
        internal static bool TryRedact(
            ReadOnlyMemory<byte> body,
            IReadOnlyDictionary<string, string> headers,
            bool isTruncated,
            int maxRedactedBytes,
            out byte[] redacted)
        {
            redacted = null;
            if (body.IsEmpty)
                return false;

            try
            {
                switch (Classify(headers, body.Span))
                {
                    case BodyKind.Json:
                        // A JSON prefix cannot be parsed, so it cannot be shown to be free of secrets.
                        if (isTruncated || !TryRedactJson(body.Span, out redacted))
                            redacted = Placeholder();
                        break;
                    case BodyKind.FormUrlEncoded:
                        if (!TryRedactForm(body.Span, out redacted))
                            redacted = Placeholder();
                        break;
                    case BodyKind.MultipartFormData:
                        // A multipart prefix has no close delimiter, so the parts after the cut are unknown.
                        if (isTruncated ||
                            MultipartFormRedaction.Redact(
                                body.Span,
                                GetHeader(headers, "Content-Type"),
                                IsSensitiveFormFieldPredicate,
                                RedactionPolicy.RedactedValue,
                                out redacted) == MultipartFormRedaction.Outcome.Unparseable)
                        {
                            redacted = Placeholder();
                        }

                        break;
                    case BodyKind.Unredactable:
                        redacted = Placeholder();
                        break;
                    default:
                        return false;
                }
            }
            catch (Exception)
            {
                redacted = Placeholder();
            }

            if (redacted == null)
                return false;

            if (redacted.Length > Math.Max(maxRedactedBytes, body.Length))
                redacted = Placeholder();

            return true;
        }

        /// <summary>Whether a JSON object member name is redacted (format-insensitive).</summary>
        internal static bool IsSensitiveJsonField(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && NormalizedJsonFields.Contains(RedactionDefaults.NormalizeFieldName(name));
        }

        /// <summary>Whether a form field name (already percent-decoded) is redacted (format-insensitive).</summary>
        internal static bool IsSensitiveFormField(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && NormalizedFormFields.Contains(RedactionDefaults.NormalizeFieldName(name));
        }

        private static byte[] Placeholder()
        {
            // A fresh array per body: captured bodies are exposed as memory and must not share storage.
            return Encoding.UTF8.GetBytes(RedactionPolicy.RedactedValue);
        }

        // RFC 6839 section 3.1: any media type with the "+json" structured syntax suffix is JSON. A body
        // still carrying a content coding (the decompression stage removes Content-Encoding when it decodes)
        // cannot be parsed, and several Content-Type values make the media type ambiguous: both fail closed
        // when any listed media type is redactable. Without a media type (no Content-Type, or one that names
        // none) the content decides, erring toward redaction: a body that starts like a JSON object or array is
        // JSON, and UntypedFormProbe says what a form is (#1872). Coded content says nothing about the media type
        // (RFC 9110 sections 8.3 and 8.4) and is not decoded here, so it fails closed whatever it is (#1891).
        private static BodyKind Classify(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body)
        {
            var contentType = GetHeader(headers, "Content-Type");
            var kind = BodyKind.None;
            var mediaTypes = 0;
            var redactable = false;
            var parts = (contentType ?? string.Empty).Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                var separator = part.IndexOf(';');
                var mediaType = (separator >= 0 ? part.Substring(0, separator) : part).Trim();
                if (mediaType.Length == 0 || mediaType.IndexOf('/') < 0)
                    continue; // a parameter value that contained a comma

                mediaTypes++;
                var partKind = ClassifyMediaType(mediaType);
                if (partKind != BodyKind.None)
                {
                    redactable = true;
                    kind = partKind;
                }
            }

            var isCoded = HasContentCoding(GetHeader(headers, "Content-Encoding"));
            if (mediaTypes == 0)
            {
                if (isCoded)
                    return BodyKind.Unredactable;

                kind = LooksLikeJson(body) ? BodyKind.Json
                    : UntypedFormProbe.Matches(body, IsSensitiveFormFieldPredicate) ? BodyKind.FormUrlEncoded
                    : BodyKind.None;
                redactable = kind != BodyKind.None;
            }

            if (!redactable)
                return BodyKind.None;

            if (mediaTypes > 1 || isCoded)
                return BodyKind.Unredactable;

            return kind;
        }

        private static BodyKind ClassifyMediaType(string mediaType)
        {
            if (mediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
                return BodyKind.FormUrlEncoded;

            if (MultipartFormRedaction.IsFormDataMediaType(mediaType))
                return BodyKind.MultipartFormData;

            if (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
                mediaType.Equals("text/json", StringComparison.OrdinalIgnoreCase) ||
                mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            {
                return BodyKind.Json;
            }

            return BodyKind.None;
        }

        private static bool LooksLikeJson(ReadOnlySpan<byte> body)
        {
            for (int i = 0; i < body.Length; i++)
            {
                var b = body[i];
                if (b == ' ' || b == '\t' || b == '\r' || b == '\n')
                    continue;
                // UTF-8 byte order mark (RFC 8259 section 8.1).
                if (i == 0 && b == 0xEF && body.Length >= 3 && body[1] == 0xBB && body[2] == 0xBF)
                {
                    i += 2;
                    continue;
                }

                return b == '{' || b == '[';
            }

            return false;
        }

        private static bool HasContentCoding(string contentEncoding)
        {
            if (string.IsNullOrWhiteSpace(contentEncoding))
                return false;

            var codings = contentEncoding.Split(',');
            for (int i = 0; i < codings.Length; i++)
            {
                var coding = codings[i].Trim();
                if (coding.Length > 0 && !coding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static string GetHeader(IReadOnlyDictionary<string, string> headers, string name)
        {
            if (headers == null)
                return null;

            if (headers.TryGetValue(name, out var value))
                return value;

            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            }

            return null;
        }

        // application/x-www-form-urlencoded: names are percent- and '+'-decoded before matching; the value
        // of a sensitive field is replaced and every other byte is kept (as RecordReplay does).
        private static bool TryRedactForm(ReadOnlySpan<byte> body, out byte[] redacted)
        {
            redacted = null;
            string text;
            try
            {
                text = StrictUtf8.GetString(body);
            }
            catch (ArgumentException)
            {
                return false;
            }

            var pairs = text.Split('&');
            var changed = false;
            for (int i = 0; i < pairs.Length; i++)
            {
                var pair = pairs[i];
                var equals = pair.IndexOf('=');
                if (equals < 0)
                    continue;

                var rawName = pair.Substring(0, equals);
                var name = Uri.UnescapeDataString(rawName.Replace('+', ' '));
                if (!IsSensitiveFormField(name))
                    continue;

                pairs[i] = rawName + "=" + Uri.EscapeDataString(RedactionPolicy.RedactedValue);
                changed = true;
            }

            if (changed)
                redacted = Encoding.UTF8.GetBytes(string.Join("&", pairs));

            return true;
        }

        // Returns false when the body is not well-formed JSON (RFC 8259); otherwise true, with the redacted
        // bytes in redacted when a sensitive member was found (null when nothing changed).
        private static bool TryRedactJson(ReadOnlySpan<byte> body, out byte[] redacted)
        {
            redacted = null;
            string text;
            try
            {
                text = StrictUtf8.GetString(body);
            }
            catch (ArgumentException)
            {
                return false;
            }

            var scanner = new JsonScanner(text);
            if (!scanner.Scan())
                return false;

            var spans = scanner.RedactedSpans;
            if (spans.Count == 0)
                return true;

            var builder = new StringBuilder(text.Length + spans.Count * RedactedJsonValue.Length);
            var position = 0;
            for (int i = 0; i < spans.Count; i++)
            {
                builder.Append(text, position, spans[i].Start - position);
                builder.Append(RedactedJsonValue);
                position = spans[i].End;
            }

            builder.Append(text, position, text.Length - position);
            redacted = Encoding.UTF8.GetBytes(builder.ToString());
            return true;
        }

        private readonly struct ValueSpan
        {
            public readonly int Start;
            public readonly int End;

            public ValueSpan(int start, int end)
            {
                Start = start;
                End = end;
            }
        }

        // Validating RFC 8259 scanner that records the text span of every value whose member name is
        // sensitive (outermost match only). Recursion is bounded by MaxJsonDepth.
        private sealed class JsonScanner
        {
            private readonly string _text;
            private int _index;

            public JsonScanner(string text)
            {
                _text = text;
                // A UTF-8 byte order mark is not part of the JSON text (RFC 8259 section 8.1).
                _index = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;
            }

            public List<ValueSpan> RedactedSpans { get; } = new List<ValueSpan>();

            public bool Scan()
            {
                if (!ScanValue(0))
                    return false;

                SkipWhitespace();
                return _index == _text.Length;
            }

            private bool ScanValue(int depth)
            {
                SkipWhitespace();
                if (_index >= _text.Length)
                    return false;

                switch (_text[_index])
                {
                    case '{':
                        return depth < MaxJsonDepth && ScanObject(depth + 1);
                    case '[':
                        return depth < MaxJsonDepth && ScanArray(depth + 1);
                    case '"':
                        return ScanString(captureValue: false, out _);
                    case 't':
                        return ScanLiteral("true");
                    case 'f':
                        return ScanLiteral("false");
                    case 'n':
                        return ScanLiteral("null");
                    default:
                        return ScanNumber();
                }
            }

            private bool ScanObject(int depth)
            {
                _index++; // '{'
                SkipWhitespace();
                if (_index < _text.Length && _text[_index] == '}')
                {
                    _index++;
                    return true;
                }

                while (true)
                {
                    SkipWhitespace();
                    if (_index >= _text.Length || _text[_index] != '"')
                        return false;
                    if (!ScanString(captureValue: true, out var name))
                        return false;

                    SkipWhitespace();
                    if (_index >= _text.Length || _text[_index] != ':')
                        return false;
                    _index++;

                    SkipWhitespace();
                    var valueStart = _index;
                    var nestedSpans = RedactedSpans.Count;
                    if (!ScanValue(depth))
                        return false;

                    if (IsSensitiveJsonField(name))
                    {
                        RedactedSpans.RemoveRange(nestedSpans, RedactedSpans.Count - nestedSpans);
                        RedactedSpans.Add(new ValueSpan(valueStart, _index));
                    }

                    SkipWhitespace();
                    if (_index >= _text.Length)
                        return false;

                    var c = _text[_index++];
                    if (c == '}')
                        return true;
                    if (c != ',')
                        return false;
                }
            }

            private bool ScanArray(int depth)
            {
                _index++; // '['
                SkipWhitespace();
                if (_index < _text.Length && _text[_index] == ']')
                {
                    _index++;
                    return true;
                }

                while (true)
                {
                    if (!ScanValue(depth))
                        return false;

                    SkipWhitespace();
                    if (_index >= _text.Length)
                        return false;

                    var c = _text[_index++];
                    if (c == ']')
                        return true;
                    if (c != ',')
                        return false;
                }
            }

            private bool ScanString(bool captureValue, out string value)
            {
                value = null;
                _index++; // opening quote
                StringBuilder decoded = null;
                var segmentStart = _index;
                while (_index < _text.Length)
                {
                    var c = _text[_index];
                    if (c == '"')
                    {
                        if (captureValue)
                        {
                            value = decoded == null
                                ? _text.Substring(segmentStart, _index - segmentStart)
                                : decoded.Append(_text, segmentStart, _index - segmentStart).ToString();
                        }

                        _index++;
                        return true;
                    }

                    if (c < 0x20)
                        return false;

                    if (c != '\\')
                    {
                        _index++;
                        continue;
                    }

                    if (captureValue)
                    {
                        decoded ??= new StringBuilder();
                        decoded.Append(_text, segmentStart, _index - segmentStart);
                    }

                    if (++_index >= _text.Length)
                        return false;

                    char unescaped;
                    switch (_text[_index])
                    {
                        case '"': unescaped = '"'; break;
                        case '\\': unescaped = '\\'; break;
                        case '/': unescaped = '/'; break;
                        case 'b': unescaped = '\b'; break;
                        case 'f': unescaped = '\f'; break;
                        case 'n': unescaped = '\n'; break;
                        case 'r': unescaped = '\r'; break;
                        case 't': unescaped = '\t'; break;
                        case 'u':
                            if (!TryReadHex4(_index + 1, out var code))
                                return false;
                            unescaped = (char)code;
                            _index += 4;
                            break;
                        default:
                            return false;
                    }

                    decoded?.Append(unescaped);
                    _index++;
                    segmentStart = _index;
                }

                return false;
            }

            private bool TryReadHex4(int start, out int code)
            {
                code = 0;
                if (start + 4 > _text.Length)
                    return false;

                for (int i = start; i < start + 4; i++)
                {
                    var c = _text[i];
                    int digit;
                    if (c >= '0' && c <= '9')
                        digit = c - '0';
                    else if (c >= 'a' && c <= 'f')
                        digit = c - 'a' + 10;
                    else if (c >= 'A' && c <= 'F')
                        digit = c - 'A' + 10;
                    else
                        return false;
                    code = (code << 4) | digit;
                }

                return true;
            }

            private bool ScanLiteral(string literal)
            {
                if (_index + literal.Length > _text.Length ||
                    string.CompareOrdinal(_text, _index, literal, 0, literal.Length) != 0)
                {
                    return false;
                }

                _index += literal.Length;
                return true;
            }

            private bool ScanNumber()
            {
                if (_index < _text.Length && _text[_index] == '-')
                    _index++;
                if (!ScanDigits())
                    return false;

                if (_index < _text.Length && _text[_index] == '.')
                {
                    _index++;
                    if (!ScanDigits())
                        return false;
                }

                if (_index < _text.Length && (_text[_index] == 'e' || _text[_index] == 'E'))
                {
                    _index++;
                    if (_index < _text.Length && (_text[_index] == '+' || _text[_index] == '-'))
                        _index++;
                    if (!ScanDigits())
                        return false;
                }

                return true;
            }

            private bool ScanDigits()
            {
                var start = _index;
                while (_index < _text.Length && _text[_index] >= '0' && _text[_index] <= '9')
                    _index++;
                return _index > start;
            }

            private void SkipWhitespace()
            {
                while (_index < _text.Length)
                {
                    var c = _text[_index];
                    if (c != ' ' && c != '\t' && c != '\n' && c != '\r')
                        return;
                    _index++;
                }
            }
        }
    }
}
