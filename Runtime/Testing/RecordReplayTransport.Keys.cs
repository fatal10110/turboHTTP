#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using TurboHTTP.Core;

namespace TurboHTTP.Testing
{
    public sealed partial class RecordReplayTransport
    {
        // Body part of the key of an incoming request with an in-memory body. Version-1 recordings hashed the raw
        // body; later ones hash the body as recorded, after decoding and redaction (#1079, #1861). bodyRedacted: a
        // digest header of this body, or a version-1 hash, may tell what redaction hides, so neither is shown.
        private string ComputeKeyBodyHash(ReadOnlyMemory<byte> body, HttpHeaders headers, out bool bodyRedacted)
        {
            if (_rawBodyRequestKeys)
            {
                // Judged without decoding or parsing the body, which the key does not need.
                var kind = ClassifyContentType(headers, out _);
                bodyRedacted = !body.IsEmpty && BodyNeedsRedaction(kind) &&
                               (kind != RedactableBodyKind.Unknown ||
                                GetContentCodings(headers) != null ||
                                ClassifyUntypedBody(body.Span) != RedactableBodyKind.None);
                return ComputeBodyHash(body, _keySalt);
            }

            var recorded = PrepareRequestBody(body, headers, out bodyRedacted, out var compared);
            return compared ? ComputeBodyHash(recorded, _keySalt) : BodyNotComparedHash;
        }

        // A stream-backed body that is not read may hold something redaction would hide: its digest headers then count
        // as those of a redacted body.
        private bool UnreadBodyMayNeedRedaction(HttpHeaders headers, string bodyHash)
        {
            return bodyHash == BodyNotComparedHash && BodyNeedsRedaction(ClassifyContentType(headers, out _));
        }

        private string BuildRequestKeyFromEntry(RecordingEntryDto entry)
        {
            var keyHeaders = entry.RequestHeaders ?? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            return BuildRequestKey(
                entry.Method,
                entry.Url,
                keyHeaders,
                entry.RequestBodyHash ?? EmptyBodyHash);
        }

        private string BuildRequestKey(
            string method,
            string normalizedUrl,
            HttpHeaders headers,
            string bodyHash,
            bool bodyRedacted)
        {
            return BuildRequestKey(
                method,
                normalizedUrl,
                ToDictionary(headers, redact: false),
                bodyHash,
                omitBodyDigests: bodyRedacted && !_rawBodyRequestKeys);
        }

        // The key as shown in a mismatch message or log line. It is the match key, except where an old recording makes
        // that hold a raw value: a header value (version 1, or no KeySalt) or a version-1 body hash (#1860).
        private string BuildDisplayKey(
            string method,
            string normalizedUrl,
            HttpHeaders headers,
            string bodyHash,
            bool bodyRedacted)
        {
            return BuildRequestKey(
                method,
                normalizedUrl,
                ToDictionary(headers, redact: false),
                bodyRedacted && _rawBodyRequestKeys ? _redactionPolicy.RedactedValue : bodyHash,
                omitBodyDigests: bodyRedacted,
                forDisplay: true);
        }

        private string BuildRequestKey(
            string method,
            string normalizedUrl,
            Dictionary<string, List<string>> headers,
            string bodyHash,
            bool omitBodyDigests = false,
            bool forDisplay = false)
        {
            var normalizedMethod = (method ?? string.Empty).Trim().ToUpperInvariant();
            var headerSignature = BuildHeaderSignature(headers, omitBodyDigests, forDisplay);
            return string.Concat(
                normalizedMethod,
                "|",
                normalizedUrl ?? string.Empty,
                "|",
                headerSignature,
                "|",
                bodyHash ?? EmptyBodyHash);
        }

        private static string BuildRelaxedKey(string method, string normalizedUrl)
        {
            return string.Concat(
                (method ?? string.Empty).Trim().ToUpperInvariant(),
                "|",
                normalizedUrl ?? string.Empty);
        }

        private string BuildHeaderSignature(
            Dictionary<string, List<string>> headers,
            bool omitBodyDigests,
            bool forDisplay)
        {
            if (headers == null || headers.Count == 0)
                return string.Empty;

            var builder = new StringBuilder(128);
            var names = headers.Keys
                .Where(ShouldIncludeHeaderInMatchKey)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);

            foreach (var name in names)
            {
                if (!headers.TryGetValue(name, out var values) || values == null || values.Count == 0)
                    continue;
                if (omitBodyDigests && IsBodyDigestHeader(name))
                    continue;

                builder.Append(name.ToLowerInvariant());
                builder.Append('=');
                var sortedValues = values
                    .Select(v => KeyHeaderValue(name, v ?? string.Empty, forDisplay))
                    .OrderBy(v => v ?? string.Empty, StringComparer.Ordinal)
                    .ToArray();
                for (int i = 0; i < sortedValues.Length; i++)
                {
                    if (i > 0) builder.Append(',');
                    builder.Append(sortedValues[i] ?? string.Empty);
                }
                builder.Append(';');
            }

            return builder.ToString();
        }

        // A sensitive value enters the key only as an HMAC, and a URL as it is stored in the entry (#1860). Recordings
        // older than these rules hold the raw value in their keys, so it is matched as is but never displayed: a
        // sensitive header when the file has no KeySalt, a URL in a version-1 file.
        private string KeyHeaderValue(string name, string value, bool forDisplay)
        {
            if (_redactionPolicy.ShouldRedactHeader(name))
            {
                if (_keySalt != null)
                    return ComputeKeyedValueHash(value, _keySalt);

                return forDisplay ? _redactionPolicy.RedactedValue : value;
            }

            return _rawBodyRequestKeys && !forDisplay ? value : RedactUrlHeaderValue(name, value);
        }

        private bool ShouldIncludeHeaderInMatchKey(string headerName)
        {
            if (string.IsNullOrWhiteSpace(headerName))
                return false;
            if (_excludedMatchHeaders.Contains(headerName))
                return false;
            return _matchHeaders.Contains(headerName);
        }

        // The URL as stored in an entry and as matched: one form, so a key re-derived from a stored URL
        // (BuildRequestKeyFromEntry) equals the key of the live request.
        private string NormalizeUri(Uri uri)
        {
            if (uri == null)
                return string.Empty;

            var scheme = uri.Scheme.ToLowerInvariant();
            var host = uri.Host.ToLowerInvariant();
            var defaultPort = (scheme == Uri.UriSchemeHttp && uri.Port == 80) ||
                              (scheme == Uri.UriSchemeHttps && uri.Port == 443);
            var authority = defaultPort
                ? host
                : host + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);

            var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
            var normalizedQuery = NormalizeQuery(uri.Query);

            return string.Concat(
                scheme,
                "://",
                authority,
                path,
                normalizedQuery);
        }

        // Sorted query with the values of sensitive parameters replaced by the placeholder. A component without
        // '=' has no name a policy could select (RFC 3986 section 3.4: the query is opaque), and may be a whole
        // credential such as a pre-signed ?SIGNEDTOKEN, so it is replaced by the placeholder too (#1404); the
        // live request is normalized the same way, so it still matches.
        private string NormalizeQuery(string query)
        {
            if (string.IsNullOrEmpty(query))
                return string.Empty;

            var trimmed = query[0] == '?' ? query.Substring(1) : query;
            if (trimmed.Length == 0)
                return string.Empty;

            var items = new List<KeyValuePair<string, string>>();
            var segments = trimmed.Split('&');
            for (int i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (string.IsNullOrEmpty(segment))
                    continue;

                var equalsIndex = segment.IndexOf('=');
                string key;
                string value;
                if (equalsIndex < 0)
                {
                    key = _redactionPolicy.RedactedValue;
                    value = string.Empty;
                }
                else
                {
                    key = segment.Substring(0, equalsIndex);
                    value = _redactionPolicy.ShouldRedactQueryParameter(Uri.UnescapeDataString(key))
                        ? _redactionPolicy.RedactedValue
                        : segment.Substring(equalsIndex + 1);
                }

                items.Add(new KeyValuePair<string, string>(key, value));
            }

            items.Sort((a, b) =>
            {
                var keyCompare = StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key);
                if (keyCompare != 0) return keyCompare;
                return StringComparer.Ordinal.Compare(a.Value, b.Value);
            });

            if (items.Count == 0)
                return string.Empty;

            var builder = new StringBuilder(64);
            builder.Append('?');
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) builder.Append('&');
                builder.Append(items[i].Key);
                if (!string.IsNullOrEmpty(items[i].Value))
                {
                    builder.Append('=');
                    builder.Append(items[i].Value);
                }
            }

            return builder.ToString();
        }
    }
}
