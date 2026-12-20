using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Cache
{
    public sealed partial class CacheInterceptor
    {
        // RFC 9111 section 5.2: cache-directive = token [ "=" ( token / quoted-string ) ], case-insensitive names, and
        // recipients accept both argument forms. A comma inside a quoted-string does not end the directive (#458), so
        // the field names of no-cache="set-cookie, max-age=600" never become directives of their own. Every field line
        // is one list: a directive repeated on a later line is a duplicate too.
        internal static CacheControlDirectives ParseCacheControl(IReadOnlyList<string> values)
        {
            bool noStore = false;
            bool noCache = false;
            bool @private = false;
            bool @public = false;
            bool mustRevalidate = false;
            bool onlyIfCached = false;
            var maxAge = default(DeltaDirective);
            var staleWhileRevalidate = default(DeltaDirective);
            var minFresh = default(DeltaDirective);
            var maxStale = default(MaxStaleDirective);

            if (values != null)
            {
                for (int i = 0; i < values.Count; i++)
                {
                    var value = values[i];
                    if (string.IsNullOrWhiteSpace(value))
                        continue;

                    var position = 0;
                    while (TryReadCacheDirective(value, ref position, out var name, out var argument))
                    {
                        // The qualified forms no-cache="..." and private="..." are honoured as the unqualified ones:
                        // the conservative reading (RFC 9111 sections 5.2.2.4 and 5.2.2.7 allow it).
                        if (string.Equals(name, "no-store", StringComparison.OrdinalIgnoreCase))
                            noStore = true;
                        else if (string.Equals(name, "no-cache", StringComparison.OrdinalIgnoreCase))
                            noCache = true;
                        else if (string.Equals(name, "private", StringComparison.OrdinalIgnoreCase))
                            @private = true;
                        else if (string.Equals(name, "public", StringComparison.OrdinalIgnoreCase))
                            @public = true;
                        else if (string.Equals(name, "must-revalidate", StringComparison.OrdinalIgnoreCase))
                            mustRevalidate = true;
                        else if (string.Equals(name, "only-if-cached", StringComparison.OrdinalIgnoreCase))
                            onlyIfCached = true;
                        // RFC 9111 section 1.2.2: delta-seconds saturate at 2^31 instead of overflowing; RFC 5861
                        // section 3 makes the stale-while-revalidate window delta-seconds too. s-maxage is not read:
                        // it applies only to shared caches (section 5.2.2.10) and this cache is a private one.
                        else if (string.Equals(name, "max-age", StringComparison.OrdinalIgnoreCase))
                            maxAge.Read(argument);
                        else if (string.Equals(name, "stale-while-revalidate", StringComparison.OrdinalIgnoreCase))
                            staleWhileRevalidate.Read(argument);
                        else if (string.Equals(name, "min-fresh", StringComparison.OrdinalIgnoreCase))
                            minFresh.Read(argument);
                        else if (string.Equals(name, "max-stale", StringComparison.OrdinalIgnoreCase))
                            maxStale.Read(argument);
                    }
                }
            }

            return new CacheControlDirectives(
                noStore,
                noCache,
                @private,
                @public,
                mustRevalidate,
                maxAge.Value,
                maxAge.Invalid,
                staleWhileRevalidate.Value,
                minFresh.Value,
                onlyIfCached,
                maxStale.Unlimited,
                maxStale.Limit);
        }

        // RFC 9111 section 4.2.1: of duplicated directives the first occurrence is used, and a present but invalid
        // value (non-integer, missing) is remembered so the response is treated as stale instead of falling back to
        // Expires (#458).
        private struct DeltaDirective
        {
            public TimeSpan? Value;
            public bool Invalid;
            private bool _seen;

            public void Read(string argument)
            {
                if (_seen)
                    return;

                _seen = true;
                if (CacheDeltaSeconds.TryParseLifetime(argument, out var lifetime))
                    Value = lifetime;
                else
                    Invalid = true;
            }
        }

        // RFC 9111 section 5.2.1.2: max-stale [ "=" delta-seconds ] (#1490). Without an argument any staleness is
        // accepted. The first occurrence wins (section 4.2.1); a present but invalid argument ("max-stale=soon",
        // "max-stale=") accepts no staleness, the conservative reading: not serving stale is always allowed.
        private struct MaxStaleDirective
        {
            public bool Unlimited;
            public TimeSpan? Limit;
            private bool _seen;

            public void Read(string argument)
            {
                if (_seen)
                    return;

                _seen = true;
                if (argument == null)
                    Unlimited = true;
                else if (CacheDeltaSeconds.TryParseLifetime(argument, out var limit))
                    Limit = limit;
            }
        }

        // Reads the next directive of one Cache-Control field line from position: its trimmed name, and its argument
        // (unquoted, escapes resolved) or null. Empty list elements are skipped. An unterminated quoted-string runs to
        // the end of the line, so nothing inside it is read as a directive.
        private static bool TryReadCacheDirective(string value, ref int position, out string name, out string argument)
        {
            var length = value.Length;
            while (position < length)
            {
                while (position < length && (value[position] == ',' || value[position] == ' ' || value[position] == '\t'))
                    position++;

                if (position >= length)
                    break;

                var nameStart = position;
                while (position < length && value[position] != '=' && value[position] != ',')
                    position++;

                name = value.Substring(nameStart, position - nameStart).Trim();
                argument = null;
                if (position < length && value[position] == '=')
                {
                    position++;
                    while (position < length && (value[position] == ' ' || value[position] == '\t'))
                        position++;

                    if (position < length && value[position] == '"')
                    {
                        argument = ReadQuotedString(value, ref position);
                    }
                    else
                    {
                        var argumentStart = position;
                        while (position < length && value[position] != ',')
                            position++;

                        argument = value.Substring(argumentStart, position - argumentStart).Trim();
                    }
                }

                // Anything after the argument up to the next comma is malformed and ignored.
                while (position < length && value[position] != ',')
                    position++;

                if (name.Length != 0)
                    return true;
            }

            name = null;
            argument = null;
            return false;
        }

        // RFC 9110 section 5.6.4: quoted-string = DQUOTE *( qdtext / quoted-pair ) DQUOTE. position is at the opening
        // quote and ends after the closing one (or at the end of the line).
        private static string ReadQuotedString(string value, ref int position)
        {
            position++;
            var start = position;
            StringBuilder unescaped = null;
            while (position < value.Length)
            {
                var c = value[position];
                if (c == '"')
                {
                    var result = unescaped == null
                        ? value.Substring(start, position - start)
                        : unescaped.ToString();
                    position++;
                    return result;
                }

                if (c == '\\' && position + 1 < value.Length)
                {
                    unescaped ??= new StringBuilder(value, start, position - start, value.Length - start);
                    unescaped.Append(value[position + 1]);
                    position += 2;
                    continue;
                }

                unescaped?.Append(c);
                position++;
            }

            return unescaped == null ? value.Substring(start) : unescaped.ToString();
        }

        internal static DateTime? ResolveExpiry(
            DateTime nowUtc,
            CacheControlDirectives cacheControl,
            HttpHeaders headers)
        {
            // RFC 9111 Section 5.2.2.10: s-maxage applies only to shared caches, so this private cache ignores it.
            // Section 4.2.1: a present but invalid max-age makes the response stale; it never falls back to Expires (#458).
            if (cacheControl.MaxAgeInvalid)
                return nowUtc.AddSeconds(-1);

            var freshnessLifetime = cacheControl.MaxAge;

            if (!freshnessLifetime.HasValue)
            {
                var expiresValue = headers.Get("Expires");
                if (string.IsNullOrWhiteSpace(expiresValue))
                    return null;

                expiresValue = expiresValue.Trim();
                if (expiresValue == "0" || expiresValue == "-1")
                    return nowUtc.AddSeconds(-1);

                // RFC 9111 Section 5.3: an invalid Expires date MUST be treated as already expired, so it never
                // falls through to heuristic freshness.
                if (!TryParseHttpDate(expiresValue, out var expiresUtc))
                    return nowUtc.AddSeconds(-1);

                // RFC 9111 Section 4.2.1: freshness_lifetime = Expires - Date, both from the origin's clock, so the
                // device clock's offset from the origin does not move the expiry. Callers ensure Date is present
                // (the receive time when the origin sent none, RFC 9110 Section 6.6.1).
                var dateUtc = TryParseHttpDate(headers.Get("Date"), out var parsedDate) ? parsedDate : nowUtc;
                freshnessLifetime = expiresUtc - dateUtc;
            }

            // RFC 9111 Section 4.2.3: corrected_initial_age is the corrected_age_value (the Age field; the
            // conservative max with apparent_age is optional and would reintroduce the device clock skew).
            // The entry is stale once corrected_initial_age + resident_time reaches the lifetime.
            var upstreamAgeSeconds = ParseAgeSeconds(headers);
            // Whole-second Age (an int): exact on every runtime, second resolution by design (#1557).
            var remainingLifetime = freshnessLifetime.Value - TimeSpan.FromSeconds(upstreamAgeSeconds);
            return AddClamped(nowUtc, remainingLifetime);
        }

        // RFC 9110 Section 6.6.1: a recipient with a clock that caches a response without a (valid) Date appends one
        // carrying the receive time.
        private static void EnsureDateHeader(HttpHeaders headers, DateTime receivedAtUtc)
        {
            if (TryParseHttpDate(headers.Get("Date"), out _))
                return;

            headers.Set("Date", receivedAtUtc.ToString("r", CultureInfo.InvariantCulture));
        }

        // RFC 9110 Section 5.6.7 HTTP-date only (the shared Core parser, #460): anything else, such as
        // "2030-01-01", is invalid, so an Expires carrying it is already expired (RFC 9111 Section 5.3).
        internal static bool TryParseHttpDate(string value, out DateTime utc)
        {
            return HttpDate.TryParseUtc(value, out utc);
        }

        // Peer-controlled lifetimes (Expires far from Date, huge max-age) must not overflow DateTime.
        private static DateTime AddClamped(DateTime utc, TimeSpan offset)
        {
            return CacheDeltaSeconds.AddClamped(utc, offset);
        }

        private static bool IsNotModifiedMergeExcluded(string name)
        {
            for (int i = 0; i < NotModifiedMergeExcludedHeaders.Length; i++)
            {
                if (string.Equals(name, NotModifiedMergeExcludedHeaders[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool HasPragmaNoCache(HttpHeaders headers)
        {
            var values = headers.GetValues("Pragma");
            for (int i = 0; i < values.Count; i++)
            {
                if (values[i] != null && values[i].IndexOf("no-cache", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        private static List<Uri> CollectInvalidationTargets(Uri requestUri, HttpHeaders responseHeaders)
        {
            var results = new List<Uri>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            AddInvalidationTarget(results, seen, requestUri);
            AddHeaderInvalidationTargets(results, seen, requestUri, responseHeaders.GetValues("Location"));
            AddHeaderInvalidationTargets(results, seen, requestUri, responseHeaders.GetValues("Content-Location"));

            return results;
        }

        private static void AddHeaderInvalidationTargets(
            List<Uri> results,
            HashSet<string> seen,
            Uri requestUri,
            IReadOnlyList<string> values)
        {
            for (int i = 0; i < values.Count; i++)
            {
                var value = values[i];
                if (string.IsNullOrWhiteSpace(value))
                    continue;

                if (!Uri.TryCreate(requestUri, value.Trim(), out var resolved))
                    continue;

                if (!HttpOrigin.IsSameOrigin(requestUri, resolved))
                    continue;

                AddInvalidationTarget(results, seen, resolved);
            }
        }

        private static void AddInvalidationTarget(List<Uri> results, HashSet<string> seen, Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri)
                return;

            var key = uri.AbsoluteUri;
            if (!seen.Add(key))
                return;

            results.Add(uri);
        }

        private static void StripHopByHopHeaders(HttpHeaders headers)
        {
            var connectionTokens = new List<string>();
            var connectionValues = headers.GetValues("Connection");
            for (int i = 0; i < connectionValues.Count; i++)
            {
                var line = connectionValues[i];
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                var tokens = line.Split(',');
                for (int j = 0; j < tokens.Length; j++)
                {
                    var token = tokens[j].Trim();
                    if (token.Length > 0)
                        connectionTokens.Add(token);
                }
            }

            for (int i = 0; i < HopByHopHeaderNames.Length; i++)
                headers.Remove(HopByHopHeaderNames[i]);

            for (int i = 0; i < connectionTokens.Count; i++)
                headers.Remove(connectionTokens[i]);
        }

        internal static int ParseAgeSeconds(HttpHeaders headers)
        {
            if (headers == null)
                return 0;

            var values = headers.GetValues("Age");
            for (int i = 0; i < values.Count; i++)
            {
                var raw = values[i];
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                // Age is delta-seconds (RFC 9111 section 5.1): an oversize value saturates instead of being dropped.
                if (!CacheDeltaSeconds.TryParse(raw, out var parsed))
                    continue;

                if (parsed <= 0)
                    return 0;

                if (parsed >= int.MaxValue)
                    return int.MaxValue;

                return (int)parsed;
            }

            return 0;
        }

        // RFC 9111 section 4.2.3: corrected_age_value = age_value + response_delay, with response_delay =
        // response_time - request_time, clamped at zero so a clock stepping back never makes a response younger (#306).
        // The stored Age then holds the corrected initial age that ResolveExpiry and ComputeCurrentAgeSeconds read.
        // Whole seconds, rounded down like Age itself and resident_time. Without a request_time the delay is 0, and
        // entries stored before this change already hold their uncorrected Age, so they keep the old behaviour.
        private static void ApplyResponseDelay(HttpHeaders headers, DateTime? requestTimeUtc, DateTime responseTimeUtc)
        {
            if (!requestTimeUtc.HasValue || responseTimeUtc <= requestTimeUtc.Value)
                return;

            var delaySeconds = (responseTimeUtc - requestTimeUtc.Value).Ticks / TimeSpan.TicksPerSecond;
            if (delaySeconds <= 0)
                return;

            var correctedAgeSeconds = (long)ParseAgeSeconds(headers) + delaySeconds;
            if (correctedAgeSeconds > int.MaxValue)
                correctedAgeSeconds = int.MaxValue;

            headers.Set("Age", correctedAgeSeconds.ToString(CultureInfo.InvariantCulture));
        }

        private static int ComputeCurrentAgeSeconds(CacheEntry entry, DateTime nowUtc)
        {
            var correctedInitialAge = ParseAgeSeconds(entry.Headers);
            var residentTimeSeconds = nowUtc <= entry.CachedAtUtc
                ? 0L
                : (long)Math.Floor((nowUtc - entry.CachedAtUtc).TotalSeconds);

            var total = (long)correctedInitialAge + residentTimeSeconds;
            if (total <= 0)
                return 0;

            if (total >= int.MaxValue)
                return int.MaxValue;

            return (int)total;
        }

        // RFC 9110 section 15.1: the status codes defined as heuristically cacheable, minus 206 (never stored here).
        private static bool IsHeuristicallyCacheable(HttpStatusCode statusCode)
        {
            var code = (int)statusCode;
            return code == 200 || code == 203 || code == 204 || IsRfc9111CacheableByDefault(statusCode);
        }

        private static bool IsRfc9111CacheableByDefault(HttpStatusCode statusCode)
        {
            var code = (int)statusCode;
            return code == 300
                   || code == 301
                   || code == 308
                   || code == 404
                   || code == 405
                   || code == 410
                   || code == 414
                   || code == 501;
        }
    }
}
