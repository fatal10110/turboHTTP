using System;
using System.Collections.Generic;
using System.Net;
using TurboHTTP.Core;

namespace TurboHTTP.Cache
{
    /// <summary>
    /// Immutable snapshot of a cached HTTP response variant.
    /// </summary>
    public sealed class CacheEntry
    {
        /// <summary> Gets the storage key. </summary>
        public string Key { get; }
        /// <summary> Gets the response status code. </summary>
        public HttpStatusCode StatusCode { get; }
        /// <summary>
        /// Gets the response headers. Read-only on an entry <see cref="MemoryCacheStorage"/> returned: changing them
        /// throws <see cref="InvalidOperationException"/>; change those of a <see cref="Clone"/> instead.
        /// </summary>
        public HttpHeaders Headers { get; }
        /// <summary> Gets the response body. </summary>
        public ReadOnlyMemory<byte> Body { get; }
        /// <summary> Gets the UTC time when this entry was cached. </summary>
        public DateTime CachedAtUtc { get; }
        /// <summary> Gets the UTC time when this entry expires, or null if it does not expire or requires revalidation. </summary>
        public DateTime? ExpiresAtUtc { get; }
        /// <summary> Gets the ETag for conditional requests. </summary>
        public string ETag { get; }
        /// <summary> Gets the Last-Modified date for conditional requests. </summary>
        public string LastModified { get; }
        /// <summary> Gets the URL of the response. </summary>
        public Uri ResponseUrl { get; }
        /// <summary> Gets the list of Vary headers used to discriminate this variant. </summary>
        public IReadOnlyList<string> VaryHeaders { get; }
        /// <summary>
        /// Gets the Vary part of the cache key: each nominated header name with a truncated SHA-256 hash of the request's
        /// values (<c>~</c> when absent), never the values themselves. Empty when the response has no Vary.
        /// </summary>
        public string VaryKey { get; }
        /// <summary> Gets the duration this entry can be served stale while revalidating in the background. </summary>
        public TimeSpan? StaleWhileRevalidate { get; }
        /// <summary>
        /// Gets a value indicating whether this entry needs validation with the origin before some reuse: true when
        /// <see cref="AlwaysValidate"/> or <see cref="NoStaleReuse"/> is true. A custom <see cref="ICacheStorage"/> that
        /// round-trips only this value through the constructor taking <c>mustRevalidate</c> rebuilds an entry that is
        /// validated before every reuse (the conservative reading); copy <see cref="AlwaysValidate"/> and
        /// <see cref="NoStaleReuse"/> instead to keep a <c>must-revalidate</c> entry servable while fresh.
        /// </summary>
        public bool MustRevalidate => AlwaysValidate || NoStaleReuse;
        /// <summary>
        /// Gets a value indicating whether this entry must be validated with the origin before every reuse, fresh or not
        /// (response <c>no-cache</c> or <c>Pragma: no-cache</c>, RFC 9111 section 5.2.2.4). When true the entry is never
        /// served fresh and <see cref="StaleWhileRevalidate"/> does not apply.
        /// </summary>
        public bool AlwaysValidate { get; }
        /// <summary>
        /// Gets a value indicating whether this entry must not be served stale (<c>must-revalidate</c>, RFC 9111 sections
        /// 4.2.4 and 5.2.2.2). The entry is served while fresh; once stale it is validated with the origin or not used, and
        /// <see cref="StaleWhileRevalidate"/> does not apply.
        /// </summary>
        public bool NoStaleReuse { get; }
        /// <summary>
        /// Gets the response trailer fields, kept apart from <see cref="Headers"/> (RFC 9111 section 3.1) and replayed on
        /// cache hits. Empty when the response had none. A custom <see cref="ICacheStorage"/> that rebuilds entries field
        /// by field must copy this property too, or replayed responses lose their trailers.
        /// </summary>
        public HttpHeaders Trailers { get; }

        /// <summary>
        /// Gets the length of the response body: of <see cref="Body"/>, or of the stored body when
        /// <see cref="IsMetadataOnly"/> is true.
        /// </summary>
        public int BodyLength { get; }

        /// <summary>
        /// Gets a value indicating whether this entry describes a stored response without holding its body (see
        /// <see cref="WithoutBody"/>). <see cref="Body"/> is then empty, whatever <see cref="BodyLength"/> says.
        /// </summary>
        public bool IsMetadataOnly { get; }

        // RFC 9111 section 4.2.3 (#471): the wall-clock time and the monotonic (Stopwatch) timestamp read together when
        // this process built the entry, so its resident time can be measured on a clock the user cannot move back.
        // Set only before the entry is shared (written by the builder, copied by Clone and ToReadOnly);
        // absent on an entry a custom or persistent storage rebuilt through a public constructor, which then ages
        // by the wall clock alone.
        internal bool HasMonotonicAnchor { get; private set; }
        internal DateTime MonotonicAnchorUtc { get; private set; }
        internal long MonotonicAnchorTimestamp { get; private set; }

        // Records the anchor on a newly built entry, before it is shared. Returns this entry.
        internal CacheEntry WithMonotonicAnchor(DateTime anchorUtc, long anchorTimestamp)
        {
            HasMonotonicAnchor = true;
            MonotonicAnchorUtc = EnsureUtc(anchorUtc);
            MonotonicAnchorTimestamp = anchorTimestamp;
            return this;
        }

        /// <summary> Initializes a new instance of the <see cref="CacheEntry"/> class without trailer fields. </summary>
        public CacheEntry(
            string key,
            HttpStatusCode statusCode,
            HttpHeaders headers,
            ReadOnlyMemory<byte> body,
            DateTime cachedAtUtc,
            DateTime? expiresAtUtc,
            string eTag,
            string lastModified,
            Uri responseUrl,
            IReadOnlyList<string> varyHeaders,
            string varyKey,
            TimeSpan? staleWhileRevalidate,
            bool mustRevalidate)
            : this(
                key,
                statusCode,
                headers,
                body,
                cachedAtUtc,
                expiresAtUtc,
                eTag,
                lastModified,
                responseUrl,
                varyHeaders,
                varyKey,
                staleWhileRevalidate,
                mustRevalidate,
                trailers: null)
        {
        }

        /// <summary> Initializes a new instance of the <see cref="CacheEntry"/> class. </summary>
        /// <param name="mustRevalidate">
        /// True when the entry needs validation before reuse. It sets both <see cref="AlwaysValidate"/> and
        /// <see cref="NoStaleReuse"/>; use the overload that takes them separately to serve a <c>must-revalidate</c> entry
        /// while it is fresh.
        /// </param>
        /// <param name="trailers">The response trailer fields to replay on hits, or null for none. The entry keeps a copy.</param>
        public CacheEntry(
            string key,
            HttpStatusCode statusCode,
            HttpHeaders headers,
            ReadOnlyMemory<byte> body,
            DateTime cachedAtUtc,
            DateTime? expiresAtUtc,
            string eTag,
            string lastModified,
            Uri responseUrl,
            IReadOnlyList<string> varyHeaders,
            string varyKey,
            TimeSpan? staleWhileRevalidate,
            bool mustRevalidate,
            HttpHeaders trailers)
            : this(
                key,
                statusCode,
                headers,
                body,
                cachedAtUtc,
                expiresAtUtc,
                eTag,
                lastModified,
                responseUrl,
                varyHeaders,
                varyKey,
                staleWhileRevalidate,
                alwaysValidate: mustRevalidate,
                noStaleReuse: mustRevalidate,
                trailers: trailers)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="CacheEntry"/> class with separate validation requirements.
        /// </summary>
        /// <param name="alwaysValidate">
        /// True when the entry must be validated before every reuse (response <c>no-cache</c> or <c>Pragma: no-cache</c>,
        /// RFC 9111 section 5.2.2.4). See <see cref="AlwaysValidate"/>.
        /// </param>
        /// <param name="noStaleReuse">
        /// True when the entry must not be served stale (<c>must-revalidate</c>, RFC 9111 section 5.2.2.2). See
        /// <see cref="NoStaleReuse"/>.
        /// </param>
        /// <param name="trailers">The response trailer fields to replay on hits, or null for none. The entry keeps a copy.</param>
        public CacheEntry(
            string key,
            HttpStatusCode statusCode,
            HttpHeaders headers,
            ReadOnlyMemory<byte> body,
            DateTime cachedAtUtc,
            DateTime? expiresAtUtc,
            string eTag,
            string lastModified,
            Uri responseUrl,
            IReadOnlyList<string> varyHeaders,
            string varyKey,
            TimeSpan? staleWhileRevalidate,
            bool alwaysValidate,
            bool noStaleReuse,
            HttpHeaders trailers)
            : this(
                key,
                statusCode,
                body,
                cachedAtUtc,
                expiresAtUtc,
                eTag,
                lastModified,
                responseUrl,
                varyHeaders,
                varyKey,
                staleWhileRevalidate,
                alwaysValidate,
                noStaleReuse,
                trailers,
                ownedHeaders: headers?.Clone() ?? new HttpHeaders())
        {
        }

        /// <summary>
        /// As the public constructor, but the entry takes <paramref name="ownedHeaders"/> over instead of copying them:
        /// the caller must not use them again.
        /// </summary>
        internal CacheEntry(
            string key,
            HttpStatusCode statusCode,
            ReadOnlyMemory<byte> body,
            DateTime cachedAtUtc,
            DateTime? expiresAtUtc,
            string eTag,
            string lastModified,
            Uri responseUrl,
            IReadOnlyList<string> varyHeaders,
            string varyKey,
            TimeSpan? staleWhileRevalidate,
            bool alwaysValidate,
            bool noStaleReuse,
            HttpHeaders trailers,
            HttpHeaders ownedHeaders)
        {
            Key = key ?? throw new ArgumentNullException(nameof(key));
            StatusCode = statusCode;
            Headers = ownedHeaders;
            Body = body;
            BodyLength = body.Length;
            CachedAtUtc = EnsureUtc(cachedAtUtc);
            ExpiresAtUtc = expiresAtUtc.HasValue ? EnsureUtc(expiresAtUtc.Value) : (DateTime?)null;
            ETag = eTag;
            LastModified = lastModified;
            ResponseUrl = responseUrl;
            VaryHeaders = NormalizeVaryHeaders(varyHeaders);
            VaryKey = varyKey ?? string.Empty;
            StaleWhileRevalidate = staleWhileRevalidate;
            AlwaysValidate = alwaysValidate;
            NoStaleReuse = noStaleReuse;
            Trailers = trailers == null || trailers.Count == 0 ? HttpHeaders.Empty : trailers.Clone();
        }

        // A copy of source under key, with its own header collections; the other fields are immutable and already
        // normalized.
        private CacheEntry(
            CacheEntry source,
            string key,
            HttpHeaders headers,
            HttpHeaders trailers,
            ReadOnlyMemory<byte> body,
            int bodyLength,
            bool isMetadataOnly)
        {
            Key = key;
            StatusCode = source.StatusCode;
            Headers = headers;
            Body = body;
            BodyLength = bodyLength;
            IsMetadataOnly = isMetadataOnly;
            CachedAtUtc = source.CachedAtUtc;
            ExpiresAtUtc = source.ExpiresAtUtc;
            ETag = source.ETag;
            LastModified = source.LastModified;
            ResponseUrl = source.ResponseUrl;
            VaryHeaders = source.VaryHeaders;
            VaryKey = source.VaryKey;
            StaleWhileRevalidate = source.StaleWhileRevalidate;
            AlwaysValidate = source.AlwaysValidate;
            NoStaleReuse = source.NoStaleReuse;
            Trailers = trailers;
            HasMonotonicAnchor = source.HasMonotonicAnchor;
            MonotonicAnchorUtc = source.MonotonicAnchorUtc;
            MonotonicAnchorTimestamp = source.MonotonicAnchorTimestamp;
        }

        /// <summary>
        /// Returns true when the entry can be served without foreground revalidation.
        /// </summary>
        public bool IsFresh(DateTime utcNow)
        {
            return !AlwaysValidate && !IsExpired(utcNow);
        }

        /// <summary>
        /// Returns true when the entry freshness lifetime has elapsed.
        /// </summary>
        public bool IsExpired()
        {
            return IsExpired(DateTime.UtcNow);
        }

        /// <summary>
        /// Returns true when <paramref name="utcNow"/> is on/after <see cref="ExpiresAtUtc"/>.
        /// </summary>
        public bool IsExpired(DateTime utcNow)
        {
            if (!ExpiresAtUtc.HasValue)
                return false;

            return EnsureUtc(utcNow) >= ExpiresAtUtc.Value;
        }

        /// <summary>
        /// Returns true if this entry has a validator for a conditional request: a non-empty <see cref="ETag"/>, or a
        /// <see cref="LastModified"/> that is an HTTP-date (RFC 9110 section 5.6.7: IMF-fixdate, or the obsolete RFC 850
        /// and asctime forms). Any other <see cref="LastModified"/> is not a validator: an origin ignores it (section
        /// 13.1.3), so it is never sent.
        /// </summary>
        public bool CanRevalidate()
        {
            return HasValidator(ETag, LastModified);
        }

        // The rule of CanRevalidate for fields that are not an entry yet (the store decision). The Last-Modified part is
        // the rule of CacheInterceptor.TryFormatIfModifiedSince, so a true result always yields a conditional request.
        internal static bool HasValidator(string eTag, string lastModified)
        {
            return !string.IsNullOrEmpty(eTag) || CacheInterceptor.TryParseHttpDate(lastModified, out _);
        }

        /// <summary>
        /// Returns true when the entry is stale but still inside the stale-while-revalidate window.
        /// </summary>
        public bool IsStaleWhileRevalidate(DateTime utcNow)
        {
            if (AlwaysValidate || NoStaleReuse || !ExpiresAtUtc.HasValue || !StaleWhileRevalidate.HasValue || !CanRevalidate())
                return false;

            var now = EnsureUtc(utcNow);
            if (now < ExpiresAtUtc.Value)
                return false;

            // The window is peer-controlled delta-seconds (RFC 5861 section 3) and the constructor accepts any TimeSpan
            // (custom ICacheStorage implementations build entries too): clamp it to [0, 2^31 s] (RFC 9111 section
            // 1.2.2) and add without overflowing DateTime, so this check never throws.
            var window = CacheDeltaSeconds.ClampLifetime(StaleWhileRevalidate.Value);
            return now < CacheDeltaSeconds.AddClamped(ExpiresAtUtc.Value, window);
        }

        /// <summary>
        /// Creates a copy with its own headers and trailers, which may be changed. The body memory is shared, not copied:
        /// treat it as read-only.
        /// <see cref="ICacheStorage"/> implementations use it to hand out and keep independent snapshots.
        /// </summary>
        public CacheEntry Clone()
        {
            return new CacheEntry(
                this,
                Key,
                Headers.Clone(),
                Trailers.Count == 0 ? HttpHeaders.Empty : Trailers.Clone(),
                Body,
                BodyLength,
                IsMetadataOnly);
        }

        /// <summary>
        /// Creates a read-only copy without the body, for <see cref="ICacheMetadataStorage.GetMetadataAsync"/>:
        /// <see cref="IsMetadataOnly"/> is true and <see cref="Body"/> is empty. Changing its headers or trailers throws
        /// <see cref="InvalidOperationException"/>, so a storage may keep one copy and return it to every caller. It
        /// describes a stored response and cannot be stored itself.
        /// </summary>
        /// <param name="bodyLength">The length of the stored body in bytes. A storage that did not load the body builds
        /// the entry with an empty one and passes the length it recorded.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bodyLength"/> is negative.</exception>
        public CacheEntry WithoutBody(int bodyLength)
        {
            if (bodyLength < 0)
                throw new ArgumentOutOfRangeException(nameof(bodyLength), bodyLength, "Must not be negative.");

            return new CacheEntry(
                this,
                Key,
                Headers.ToFrozen(),
                Trailers.ToFrozen(),
                ReadOnlyMemory<byte>.Empty,
                bodyLength,
                isMetadataOnly: true);
        }

        /// <summary>
        /// A copy under <paramref name="key"/> that nothing can change: its headers and trailers are frozen, so a storage
        /// can hand the same instance to every reader (#488).
        /// </summary>
        internal CacheEntry ToReadOnly(string key)
        {
            return new CacheEntry(
                this, key, Headers.ToFrozen(), Trailers.ToFrozen(), Body, BodyLength, IsMetadataOnly);
        }

        private static DateTime EnsureUtc(DateTime value)
        {
            if (value.Kind == DateTimeKind.Utc)
                return value;

            if (value.Kind == DateTimeKind.Unspecified)
                return DateTime.SpecifyKind(value, DateTimeKind.Utc);

            return value.ToUniversalTime();
        }

        private static IReadOnlyList<string> NormalizeVaryHeaders(IReadOnlyList<string> varyHeaders)
        {
            if (varyHeaders == null || varyHeaders.Count == 0)
                return Array.Empty<string>();

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < varyHeaders.Count; i++)
            {
                var raw = varyHeaders[i];
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var trimmed = raw.Trim();
                if (trimmed.Length == 0)
                    continue;

                set.Add(trimmed);
            }

            if (set.Count == 0)
                return Array.Empty<string>();

            var normalized = new string[set.Count];
            set.CopyTo(normalized);
            Array.Sort(normalized, StringComparer.OrdinalIgnoreCase);
            // Not the array itself: a storage may share the entry, and a caller could cast the list back.
            return Array.AsReadOnly(normalized);
        }
    }
}
