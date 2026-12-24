using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;
using TurboHTTP.Core;

namespace TurboHTTP.Cache
{
    /// <summary>
    /// Configuration policy for caching behavior.
    /// </summary>
    public sealed class CachePolicy
    {
        private long _maxCacheableResponseBodyBytes = 8L * 1024 * 1024;
        private int _variantIndexCapacity;
        // The storage this policy created as its default, or null for a snapshot (#472). Owned by the first
        // interceptor built from this policy while it is still the policy's Storage (_createdStorageClaimed, Interlocked).
        private readonly MemoryCacheStorage _createdStorage;
        private int _createdStorageClaimed;

        /// <summary>
        /// Initializes a policy with the defaults, including a new <see cref="MemoryCacheStorage"/> as
        /// <see cref="Storage"/>.
        /// </summary>
        public CachePolicy()
        {
            _createdStorage = new MemoryCacheStorage();
            Storage = _createdStorage;
        }

        // Snapshot taken by CacheInterceptor (#472): every setting copied, the storage captured as it is now.
        private CachePolicy(CachePolicy source)
        {
            EnableCache = source.EnableCache;
            CacheHeadRequests = source.CacheHeadRequests;
            EnableRevalidation = source.EnableRevalidation;
            DoNotCacheWithoutFreshness = source.DoNotCacheWithoutFreshness;
            EnableHeuristicFreshness = source.EnableHeuristicFreshness;
            HeuristicFreshnessLifetime = source.HeuristicFreshnessLifetime;
            AllowPrivateResponses = source.AllowPrivateResponses;
            AllowCacheForAuthorizedRequests = source.AllowCacheForAuthorizedRequests;
            AllowSetCookieResponses = source.AllowSetCookieResponses;
            AllowVaryCookie = source.AllowVaryCookie;
            AllowVaryAuthorization = source.AllowVaryAuthorization;
            InvalidateOnUnsafeMethods = source.InvalidateOnUnsafeMethods;
            _maxCacheableResponseBodyBytes = source._maxCacheableResponseBodyBytes;
            Storage = source.Storage;
            PartitionKeyProvider = source.PartitionKeyProvider;
            AddXCacheHeader = source.AddXCacheHeader;
            AddCacheStatusHeader = source.AddCacheStatusHeader;
            _variantIndexCapacity = source._variantIndexCapacity;
        }

        /// <summary> Gets or sets whether caching is enabled. Default true. </summary>
        public bool EnableCache { get; set; } = true;
        /// <summary> Gets or sets whether to cache HEAD requests. </summary>
        public bool CacheHeadRequests { get; set; }
        /// <summary> Gets or sets whether to revalidate stale entries. Default true. </summary>
        public bool EnableRevalidation { get; set; } = true;
        /// <summary>
        /// Gets or sets whether a response without explicit freshness (<c>max-age</c>, <c>Expires</c>; <c>s-maxage</c> applies
        /// only to shared caches and is ignored) and
        /// without a heuristic lifetime (<see cref="EnableHeuristicFreshness"/>) is not stored. Default true. A response
        /// with <c>no-cache</c>/<c>must-revalidate</c> and a validator is stored regardless and revalidated before every
        /// use. With this false such a response is stored only if it has a validator (<c>ETag</c>, or
        /// a <c>Last-Modified</c> that is an HTTP-date), as already stale, and revalidated before every reuse unless a
        /// request's <c>max-stale</c> accepts it stale.
        /// </summary>
        public bool DoNotCacheWithoutFreshness { get; set; } = true;
        /// <summary>
        /// Gets or sets whether a response without explicit freshness gets a heuristic freshness lifetime (RFC 9111
        /// section 4.2.2). Default false. The heuristic applies only to a response with a <c>Last-Modified</c> and a
        /// heuristically cacheable status code (200, 203, 204, 300, 301, 308, 404, 405, 410, 414, 501; RFC 9110 section
        /// 15.1). Its lifetime is 10 % of the time between <c>Last-Modified</c> and <c>Date</c>, capped by
        /// <see cref="HeuristicFreshnessLifetime"/>; such a response is stored whatever
        /// <see cref="DoNotCacheWithoutFreshness"/> says.
        /// </summary>
        public bool EnableHeuristicFreshness { get; set; }
        /// <summary>
        /// Gets or sets the upper bound of the heuristic freshness lifetime applied when
        /// <see cref="EnableHeuristicFreshness"/> is set. Default one minute.
        /// </summary>
        public TimeSpan HeuristicFreshnessLifetime { get; set; } = TimeSpan.FromMinutes(1);
        /// <summary> Gets or sets whether private responses can be cached. Default true. </summary>
        public bool AllowPrivateResponses { get; set; } = true;
        /// <summary> Gets or sets whether requests with Authorization headers can be cached. </summary>
        public bool AllowCacheForAuthorizedRequests { get; set; }
        /// <summary> Gets or sets whether responses with Set-Cookie can be cached. </summary>
        public bool AllowSetCookieResponses { get; set; }
        /// <summary> Gets or sets whether to allow caching when Vary: Cookie is present. </summary>
        public bool AllowVaryCookie { get; set; }
        /// <summary> Gets or sets whether to allow caching when Vary: Authorization is present. </summary>
        public bool AllowVaryAuthorization { get; set; }
        /// <summary> Gets or sets whether to invalidate cache on unsafe methods like POST, PUT, DELETE. Default true. </summary>
        public bool InvalidateOnUnsafeMethods { get; set; } = true;
        /// <summary>
        /// Gets or sets the maximum response body size retained for cache writes. Default 8 MiB. A smaller limit reported
        /// by <see cref="Storage"/> through <see cref="ICacheStorageLimits"/> applies instead.
        /// </summary>
        public long MaxCacheableResponseBodyBytes
        {
            get => _maxCacheableResponseBodyBytes;
            set
            {
                if (value <= 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Must be > 0.");

                _maxCacheableResponseBodyBytes = value;
            }
        }
        /// <summary> Gets or sets the storage backend. Defaults to a <see cref="MemoryCacheStorage"/> this policy creates. </summary>
        /// <remarks>
        /// A storage you assign is owned by you: no <see cref="CacheInterceptor"/> disposes it, and one storage can be
        /// shared by several interceptors. The default storage the policy created is owned by the first
        /// <see cref="CacheInterceptor"/> constructed from this policy and is disposed with it; another interceptor
        /// built from the same policy shares that storage without owning it, so assign a storage of your own to share
        /// one across interceptors with independent lifetimes.
        /// </remarks>
        public ICacheStorage Storage { get; set; }
        /// <summary>
        /// Gets or sets the number of URIs (cache base keys) whose stored <c>Vary</c> variants a
        /// <see cref="CacheInterceptor"/> tracks in memory. Default 0: automatic, the entry limit of a
        /// <see cref="MemoryCacheStorage"/> assigned as <see cref="Storage"/>, else 4096.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Beyond the bound the least recently used URI leaves the index. With an explicit value, or with a
        /// <see cref="MemoryCacheStorage"/> assigned as <see cref="Storage"/>, its <c>Vary</c> variants (not its unvaried
        /// response) are also removed from <see cref="Storage"/>, so no variant stays in storage that unsafe-method
        /// invalidation (RFC 9111 section 4.4) could not reach. With the automatic value and any other
        /// <see cref="ICacheStorage"/>, the eviction removes nothing from storage: the URI's variants stay, and
        /// lookups and invalidation reach them through the variant record the interceptor keeps in storage
        /// (only a variant the record may not list, after a failed record read or write, is removed). Set an explicit
        /// value to bound what a custom storage keeps, for example the entry limit of a storage that decorates a
        /// <see cref="MemoryCacheStorage"/>. Each tracked URI costs a small in-memory record.
        /// </para>
        /// <para>Read once, when a <see cref="CacheInterceptor"/> is constructed from this policy.</para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
        public int VariantIndexCapacity
        {
            get => _variantIndexCapacity;
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Must be 0 (automatic) or greater.");

                _variantIndexCapacity = value;
            }
        }
        /// <summary>
        /// Gets or sets whether a response served by the cache gets an <c>X-Cache</c> header field with its provenance:
        /// <c>HIT</c>, <c>STALE</c> (a stale response served while revalidating in the background, or accepted by the
        /// request's <c>max-stale</c>), <c>REVALIDATED</c> or <c>MISS</c>
        /// (the <c>504</c> answer to <c>only-if-cached</c>). Default true. An <c>X-Cache</c> field the stored response
        /// already carries (set by the origin or a CDN) is never replaced. The provenance is also recorded in the request
        /// context under <see cref="CacheInterceptor.ProvenanceStateKey"/>, whatever this property says.
        /// </summary>
        public bool AddXCacheHeader { get; set; } = true;
        /// <summary>
        /// Gets or sets whether each response that passes the cache gets a <c>Cache-Status</c> member (RFC 9211) that says
        /// how the cache handled the request. Default false. It is independent of <see cref="AddXCacheHeader"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The member is appended after the ones the response already carries (an origin's or a CDN's), which are never
        /// changed; read the whole list with <c>Headers.GetCombined("Cache-Status")</c>. It is one of:
        /// </para>
        /// <list type="bullet">
        /// <item><description><c>TurboHTTP; hit; ttl=60</c>: served from the cache without contacting the server.
        /// <c>ttl</c> is the remaining freshness lifetime in seconds, negative for a stale response (served while
        /// revalidating in the background, or accepted by the request's <c>max-stale</c>).</description></item>
        /// <item><description><c>TurboHTTP; fwd=stale; fwd-status=304</c>: the server validated the stored response, which
        /// was then served.</description></item>
        /// <item><description><c>TurboHTTP; fwd=reason</c>: the response came from the server. The reason is
        /// <c>miss</c> (no usable stored response), <c>stale</c> (the stored response needed validation),
        /// <c>request</c> (the request's <c>Cache-Control</c> or <c>Pragma</c> refused a fresh stored response),
        /// <c>method</c> (the method is not cacheable) or <c>bypass</c> (the cache is off or does not handle such
        /// requests, for example with <c>Range</c>).</description></item>
        /// </list>
        /// <para>
        /// The <c>504</c> answer to <c>only-if-cached</c> gets no member: it is not based on a stored response. The member
        /// never contains the cache key or any part of the URL.
        /// </para>
        /// </remarks>
        public bool AddCacheStatusHeader { get; set; }
        /// <summary>
        /// Gets or sets a delegate that returns the cache partition of a request, for example the signed-in user's or
        /// account's id. Default null: every request shares one partition.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The partition is part of the cache key (RFC 9111 section 2): a response stored under one partition is never
        /// returned for a request of another, so one interceptor can serve several identities without handing one
        /// user's response to the next (for example after logout and login on one device). A null or empty result
        /// selects the shared partition, the same one used when this property is null.
        /// </para>
        /// <para>
        /// The partition id reaches storage keys and persisted records only as a truncated SHA-256 hash, and never
        /// timeline events. The delegate runs once per cacheable or unsafe request on the calling thread, must be fast
        /// and thread-safe, and its exceptions propagate to the caller.
        /// </para>
        /// <para>
        /// An unsafe request (RFC 9111 section 4.4) invalidates the target in its own partition and in the shared one;
        /// entries of other partitions stay until they expire, are replaced or invalidated with
        /// <see cref="CacheInterceptor.InvalidateAsync"/>, or the cache is cleared.
        /// </para>
        /// </remarks>
        public Func<UHttpRequest, string> PartitionKeyProvider { get; set; }

        internal CachePolicy Snapshot()
        {
            return new CachePolicy(this);
        }

        // True once, for the first caller, when storage is the one this policy created (#472).
        internal bool TryClaimCreatedStorage(ICacheStorage storage)
        {
            return _createdStorage != null
                   && ReferenceEquals(storage, _createdStorage)
                   && Interlocked.CompareExchange(ref _createdStorageClaimed, 1, 0) == 0;
        }
    }

    /// <summary>
    /// RFC-aware cache interceptor with conditional revalidation support.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Storage writes and removals of one cache key run one at a time, in order; the interceptor never calls
    /// <see cref="ICacheStorage"/> while it holds one of its own locks, so a slow or blocking storage call delays only
    /// the requests of its own key.
    /// </para>
    /// <para>
    /// Stores, stale-while-revalidate revalidations and unsafe-method invalidations continue in the background after
    /// the response reaches the caller. <see cref="Dispose"/> cancels them; <see cref="DisposeAsync"/> also waits for
    /// them (bounded) before it completes.
    /// </para>
    /// <para>
    /// Request <c>Cache-Control</c> directives (RFC 9111 section 5.2.1): <c>no-cache</c> (and <c>Pragma: no-cache</c>)
    /// validates a stored response before use; <c>no-store</c> keeps the response out of storage; <c>max-age</c> and
    /// <c>min-fresh</c> accept a stored response only while its age is at most max-age and it stays fresh for at least
    /// min-fresh, otherwise it is validated (no stale-while-revalidate answer is given for them); <c>only-if-cached</c>
    /// never contacts the network and answers a request without a usable stored response with <c>504 (Gateway
    /// Timeout)</c>. <c>max-stale</c> (section 5.2.1.2) serves a stale stored response without validating it, marked
    /// <c>X-Cache: STALE</c>, while its staleness (the time since it expired) is at most the argument, or at any
    /// staleness without an argument; an invalid argument accepts none. It never applies to a stored response with
    /// <c>no-cache</c> or <c>must-revalidate</c> (section 4.2.4), to a request with <c>no-cache</c>, or past the
    /// request's <c>max-age</c> or with any <c>min-fresh</c>; with <c>only-if-cached</c> such a response answers instead
    /// of the <c>504</c>. It works whatever <see cref="CachePolicy.EnableRevalidation"/> says.
    /// </para>
    /// <para>
    /// A request whose <c>Host</c> header differs from the authority of its URI bypasses the cache: it is neither
    /// answered from nor stored in it, because the cache key is built from the URI.
    /// </para>
    /// </remarks>
    public sealed partial class CacheInterceptor : IHttpInterceptor, IDisposable, IAsyncDisposable, IInterceptorRole
    {
        /// <summary>
        /// The <see cref="RequestContext"/> state key under which the interceptor records, as a string, the provenance
        /// of a response it answers itself: <c>HIT</c>, <c>STALE</c>, <c>REVALIDATED</c> or <c>MISS</c> (the <c>504</c>
        /// answer to <c>only-if-cached</c>). Absent when the response came from the network. Read it with
        /// <c>context.GetState&lt;string&gt;(CacheInterceptor.ProvenanceStateKey)</c>.
        /// </summary>
        public const string ProvenanceStateKey = "TurboHTTP.Cache.Provenance";

        // Pipeline ordering role, checked by UHttpClient (#55).
        InterceptorRole IInterceptorRole.Role => InterceptorRole.Cache;

        private const string EmptyVaryKeyToken = "~";
        private const int MaxVaryHeaders = 32;

        private static readonly string[] HopByHopHeaderNames =
        {
            "Connection",
            "Keep-Alive",
            "Proxy-Authenticate",
            "Proxy-Authorization",
            "Proxy-Connection",
            "TE",
            "Trailer",
            "Transfer-Encoding",
            "Upgrade"
        };

        // RFC 9111 section 3.2: fields a 304 never writes into the stored response. Content-Length is never updated;
        // Content-Encoding describes the processing the stored (decoded) body went through; Content-Range is
        // processed and removed by the recipient; Transfer-Encoding is hop-by-hop framing.
        private static readonly string[] NotModifiedMergeExcludedHeaders =
        {
            "Content-Length",
            "Content-Encoding",
            "Content-Range",
            "Transfer-Encoding"
        };

        private readonly CachePolicy _policy;
        private readonly bool _ownsStorage;
        // The storage's optional interface, or null: then every read returns whole entries and the variant record is
        // rewritten without a comparison (#1346).
        private readonly ICacheMetadataStorage _metadataStorage;
        // The storage's own body limit when it is smaller than the policy's, else long.MaxValue (#1725).
        private readonly long _maxStorageBodyBytes;
        private readonly object _indexLock = new object();
        // Variant index: the only route from a base key to its Vary storage keys. Entries are ref-counted
        // per signature and cleaned up as storage keys are removed or invalidated. Each bucket mirrors a
        // variant record persisted through ICacheStorage, so a restarted interceptor (or an evicted bucket)
        // finds its variants again (#470, CacheInterceptor.Variants.cs).
        // Storage evicts silently, so the index is also bounded LRU-style by
        // _variantIndexCapacity (#60); _variantLru orders the buckets (head = least recent).
        // Each bucket holds at most _maxVariantsPerBaseKey Vary variants (#469).
        // All of them are guarded by _indexLock.
        private readonly Dictionary<string, VariantBucket> _variantIndex = new Dictionary<string, VariantBucket>(StringComparer.Ordinal);
        private readonly LinkedList<string> _variantLru = new LinkedList<string>();
        private int _variantIndexCapacity;
        // True under the automatic bound with a storage that is not a MemoryCacheStorage (#1593): an evicted bucket
        // leaves the index only, and its variants and record stay in storage.
        private bool _variantEvictionIndexOnly;
        // Base keys whose mutation is running. With index-only eviction they are never the victim, so a mutation's
        // bucket outlives its record load, register and record write (#1387, #1593).
        private readonly HashSet<string> _mutatingBaseKeys = new HashSet<string>(StringComparer.Ordinal);
        private int _maxVariantsPerBaseKey = DefaultMaxVariantsPerBaseKey;
        // Guards _pendingMutations and _pendingClear only. A mutation is queued under it and started after it is released (#493): no
        // interceptor lock is held across an ICacheStorage call.
        private readonly object _pendingMutationLock = new object();
        // Base keys with a stale-while-revalidate background revalidation in flight (#475), guarded by
        // _backgroundRevalidationLock. Bounded by _maxBackgroundRevalidations; each key is released by its task's finally.
        private readonly object _backgroundRevalidationLock = new object();
        private readonly HashSet<string> _backgroundRevalidations = new HashSet<string>(StringComparer.Ordinal);
        private int _maxBackgroundRevalidations = DefaultMaxBackgroundRevalidations;
        private readonly Dictionary<string, Task> _pendingMutations = new Dictionary<string, Task>(StringComparer.Ordinal);
        // Completes (never faults) when the last ClearAsync has run; null without one. Every base key without a newer
        // mutation waits for it (#498).
        private Task _pendingClear;
        private readonly CancellationTokenSource _backgroundWorkCancellation = new CancellationTokenSource();
        // Captured once: CancellationTokenSource.Token throws after Dispose, the captured token does not.
        private readonly CancellationToken _backgroundWorkToken;
        // Background tasks not yet completed (stores, revalidations, eviction removals, invalidations; #490), guarded by
        // _backgroundWorkLock. _backgroundWorkDrained is created by dispose and completed when the count reaches zero.
        private readonly object _backgroundWorkLock = new object();
        private int _backgroundWorkCount;
        private TaskCompletionSource<object> _backgroundWorkDrained;
        // Completed by the dispose that won _disposed, once owned storage is released.
        private readonly TaskCompletionSource<object> _disposeCompletion =
            new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Ticks; Interlocked (a 64-bit field on 32-bit IL2CPP). Replaced only by tests.
        private long _disposeDrainTimeoutTicks = DefaultDisposeDrainTimeout.Ticks;
        // RFC 9111 section 4.4 (#491): when each base key was last invalidated by an unsafe method, guarded by
        // _invalidationLock. A store whose request started before that time is dropped. Bounded by
        // MaxTrackedInvalidations: when full it is cleared and _invalidationFloorUtc (the latest invalidation it held)
        // applies to every base key instead.
        private readonly object _invalidationLock = new object();
        private readonly Dictionary<string, DateTime> _invalidatedAtUtc = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private DateTime _invalidationFloorUtc = DateTime.MinValue;
        private DateTime _latestInvalidationUtc = DateTime.MinValue;
        // The same two times for the all-partitions marks of InvalidateAsync only, which also decide lookups (#498): an
        // unsafe request must not make the entries of other partitions unusable when the table overflows.
        private DateTime _allPartitionsFloorUtc = DateTime.MinValue;
        private DateTime _latestAllPartitionsInvalidationUtc = DateTime.MinValue;
        // Given the announced body length, or null when it is unknown. Replaced only by tests.
        private Func<long?, IStreamingCacheAccumulator> _streamingAccumulatorFactory =
            static bodyLength => ExactLengthStreamingCacheAccumulator.Supports(bodyLength)
                ? new ExactLengthStreamingCacheAccumulator((int)bodyLength.Value)
                : (IStreamingCacheAccumulator)new SegmentedBufferStreamingCacheAccumulator();
        // Clock for freshness and age (lookup, store, 304 merge, served Age). Replaced only by tests.
        private Func<DateTime> _utcNow = static () => DateTime.UtcNow;
        // Monotonic clock (Stopwatch ticks) for the resident time of entries this process stored (#471). Replaced only
        // by tests.
        private Func<long> _monotonicTimestamp = static () => Stopwatch.GetTimestamp();
        private int _disposed;

        // What a lookup tries when only the unvaried key can match. Shared: never written to.
        private static readonly string[] UnvariedSignatures = { string.Empty };

        private sealed class VariantBucket
        {
            // The keys of SignatureRefCounts in ordinal order. Lookups read the array outside _indexLock, so a change
            // replaces it and never writes to it (#468).
            public string[] Signatures = Array.Empty<string>();
            // Every registered storage key; a Vary key maps to its node in VariedKeyOrder, the
            // unvaried key maps to null (it is reachable without the index and never evicted here).
            public readonly Dictionary<string, LinkedListNode<string>> StorageKeys =
                new Dictionary<string, LinkedListNode<string>>(StringComparer.Ordinal);
            // Vary storage keys, head = least recently stored; bounded by _maxVariantsPerBaseKey (#469).
            public readonly LinkedList<string> VariedKeyOrder = new LinkedList<string>();
            // Variants this bucket evicted to stay under the bound; at the bound, new variants are refused.
            public int VariantEvictions;
            public readonly Dictionary<string, string> SignatureByStorageKey = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> SignatureRefCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            public LinkedListNode<string> LruNode;
            // True once the persisted variant record was loaded into this bucket (#470); until then the record
            // is neither trusted to be complete nor rewritten.
            public bool RecordSynced;
            // True from a Vary register until the record write that follows it succeeds, and while the last record
            // write of this bucket failed (#462): the record may miss a variant the bucket lists, so an index-only
            // eviction removes the bucket's variants instead of leaving them untracked (#1593).
            public bool RecordStale;
            // Vary storage keys a lookup found missing from storage while a shared record may still list them, or null.
            // Never in StorageKeys too. Only with ICacheMetadataStorage; at most _maxVariantsPerBaseKey (#1346).
            public HashSet<string> MissingKeys;
        }

        private sealed class PendingMutationState
        {
            public readonly CacheInterceptor Owner;
            public readonly string BaseKey;

            public PendingMutationState(CacheInterceptor owner, string baseKey)
            {
                Owner = owner;
                BaseKey = baseKey;
            }
        }

        // Owns the pooled body until StoreResponseAsync takes it over; disposed by
        // RunQueuedMutationAsync when the store is skipped (#71).
        private sealed class StoreResponseState : IDisposable
        {
            public readonly HttpMethod RequestMethod;
            public readonly Uri RequestUri;
            public readonly HttpHeaders RequestHeaders;
            public readonly int StatusCode;
            public readonly HttpHeaders ResponseHeaders;
            public readonly HttpHeaders Trailers;
            public readonly DateTime? ResponseTimeUtc;
            public readonly DateTime? RequestTimeUtc;
            public readonly CacheStoreBody Body;
            public readonly HttpHeaders LookupRequestHeaders;

            public StoreResponseState(
                HttpMethod requestMethod,
                Uri requestUri,
                HttpHeaders requestHeaders,
                int statusCode,
                HttpHeaders responseHeaders,
                HttpHeaders trailers,
                DateTime? responseTimeUtc,
                DateTime? requestTimeUtc,
                CacheStoreBody body,
                HttpHeaders lookupRequestHeaders)
            {
                RequestMethod = requestMethod;
                RequestUri = requestUri;
                RequestHeaders = requestHeaders;
                StatusCode = statusCode;
                ResponseHeaders = responseHeaders;
                Trailers = trailers;
                ResponseTimeUtc = responseTimeUtc;
                RequestTimeUtc = requestTimeUtc;
                Body = body;
                LookupRequestHeaders = lookupRequestHeaders;
            }

            public void Dispose()
            {
                Body.Dispose();
            }
        }

        private sealed class ReplacementState
        {
            public readonly PreparedCacheEntry Prepared;
            public readonly string ExistingStorageKey;
            public readonly CacheEntry ExistingEntry;

            public ReplacementState(PreparedCacheEntry prepared, string existingStorageKey, CacheEntry existingEntry)
            {
                Prepared = prepared;
                ExistingStorageKey = existingStorageKey;
                ExistingEntry = existingEntry;
            }
        }

        private sealed class RemovalState
        {
            public readonly string StorageKey;
            public readonly CacheEntry ExpectedEntry;

            public RemovalState(string storageKey, CacheEntry expectedEntry)
            {
                StorageKey = storageKey;
                ExpectedEntry = expectedEntry;
            }
        }

        private sealed class BackgroundWorkState
        {
            public readonly CacheInterceptor Owner;
            public readonly string Operation;

            public BackgroundWorkState(CacheInterceptor owner, string operation)
            {
                Owner = owner;
                Operation = operation;
            }
        }

        private readonly struct CacheLookupResult
        {
            public readonly CacheEntry Entry;
            public readonly string StorageKey;

            public CacheLookupResult(CacheEntry entry, string storageKey)
            {
                Entry = entry;
                StorageKey = storageKey;
            }
        }

        internal readonly struct PreparedCacheEntry
        {
            public readonly CacheEntry Entry;
            public readonly string Signature;

            public PreparedCacheEntry(CacheEntry entry, string signature)
            {
                Entry = entry;
                Signature = signature;
            }
        }

        // What TryEvaluateFields derives from the header fields of a storable response.
        private readonly struct EvaluatedFields
        {
            public readonly string[] VaryHeaders;
            public readonly DateTime ReceivedAtUtc;
            public readonly DateTime? ExpiresAtUtc;
            public readonly string ETag;
            public readonly string LastModified;
            public readonly TimeSpan? StaleWhileRevalidate;
            public readonly bool AlwaysValidate;
            public readonly bool NoStaleReuse;

            public EvaluatedFields(
                string[] varyHeaders,
                DateTime receivedAtUtc,
                DateTime? expiresAtUtc,
                string eTag,
                string lastModified,
                TimeSpan? staleWhileRevalidate,
                bool alwaysValidate,
                bool noStaleReuse)
            {
                VaryHeaders = varyHeaders;
                ReceivedAtUtc = receivedAtUtc;
                ExpiresAtUtc = expiresAtUtc;
                ETag = eTag;
                LastModified = lastModified;
                StaleWhileRevalidate = staleWhileRevalidate;
                AlwaysValidate = alwaysValidate;
                NoStaleReuse = noStaleReuse;
            }
        }

        internal readonly struct CacheControlDirectives
        {
            public readonly bool NoStore;
            public readonly bool NoCache;
            public readonly bool Private;
            public readonly bool Public;
            public readonly bool MustRevalidate;
            public readonly TimeSpan? MaxAge;
            // A present max-age whose (first) value is not delta-seconds: the response is stale (#458).
            public readonly bool MaxAgeInvalid;
            public readonly TimeSpan? StaleWhileRevalidate;
            // Request-only directives (RFC 9111 sections 5.2.1.3 and 5.2.1.7, #474).
            public readonly TimeSpan? MinFresh;
            public readonly bool OnlyIfCached;
            // Request max-stale (RFC 9111 section 5.2.1.2, #1490): without an argument (any staleness) or with a valid
            // delta-seconds limit. Neither is set for an absent or invalid max-stale.
            public readonly bool MaxStaleUnlimited;
            public readonly TimeSpan? MaxStale;

            public CacheControlDirectives(
                bool noStore,
                bool noCache,
                bool @private,
                bool @public,
                bool mustRevalidate,
                TimeSpan? maxAge,
                bool maxAgeInvalid,
                TimeSpan? staleWhileRevalidate,
                TimeSpan? minFresh,
                bool onlyIfCached,
                bool maxStaleUnlimited,
                TimeSpan? maxStale)
            {
                NoStore = noStore;
                NoCache = noCache;
                Private = @private;
                Public = @public;
                MustRevalidate = mustRevalidate;
                MaxAge = maxAge;
                MaxAgeInvalid = maxAgeInvalid;
                StaleWhileRevalidate = staleWhileRevalidate;
                MinFresh = minFresh;
                OnlyIfCached = onlyIfCached;
                MaxStaleUnlimited = maxStaleUnlimited;
                MaxStale = maxStale;
            }
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="CacheInterceptor"/> with an optional policy.
        /// </summary>
        /// <remarks>
        /// The policy is copied: changing it afterwards does not change this interceptor. The storage is captured once;
        /// this interceptor disposes it only when it is the default storage the policy created and no other
        /// interceptor built from the policy claimed it first (see <see cref="CachePolicy.Storage"/>).
        /// </remarks>
        /// <exception cref="ArgumentNullException"><see cref="CachePolicy.Storage"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="CachePolicy.HeuristicFreshnessLifetime"/> or the
        /// storage's <see cref="ICacheStorageLimits.MaxEntryBodyBytes"/> is negative.</exception>
        public CacheInterceptor(CachePolicy policy = null)
            : this(policy ?? new CachePolicy(), ownsStorage: false)
        {
        }

        // ownsStorage: the interceptor disposes the storage whoever created it (tests). Otherwise it owns only the
        // storage the policy created itself, claimed once per policy (#472).
        internal CacheInterceptor(CachePolicy policy, bool ownsStorage)
        {
            if (policy == null)
                throw new ArgumentNullException(nameof(policy));

            // Validated on the snapshot, so a concurrent change to the caller's policy cannot slip past the checks.
            var snapshot = policy.Snapshot();
            if (snapshot.Storage == null)
                throw new ArgumentNullException(nameof(policy), "CachePolicy.Storage cannot be null.");
            if (snapshot.HeuristicFreshnessLifetime < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(policy),
                    snapshot.HeuristicFreshnessLifetime,
                    "CachePolicy.HeuristicFreshnessLifetime must not be negative.");
            }

            _maxStorageBodyBytes = ResolveMaxStorageBodyBytes(snapshot);
            _policy = snapshot;
            _metadataStorage = snapshot.Storage as ICacheMetadataStorage;
            _ownsStorage = policy.TryClaimCreatedStorage(snapshot.Storage) || ownsStorage;

            _backgroundWorkToken = _backgroundWorkCancellation.Token;
            // The policy's bound when set (#473). Otherwise every live bucket holds at least one storage entry, so
            // the entry limit of a MemoryCacheStorage bounds the live index; storages with no known limit get a fixed cap.
            _variantIndexCapacity = ResolveVariantIndexCapacity(_policy);
            _variantEvictionIndexOnly = IsVariantEvictionIndexOnly(_policy);
        }

        private static long ResolveMaxStorageBodyBytes(CachePolicy policy)
        {
            if (!(policy.Storage is ICacheStorageLimits limits))
                return long.MaxValue;

            var maxBodyBytes = limits.MaxEntryBodyBytes;
            if (maxBodyBytes < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(policy),
                    maxBodyBytes,
                    "ICacheStorageLimits.MaxEntryBodyBytes must not be negative.");
            }

            return maxBodyBytes < policy.MaxCacheableResponseBodyBytes ? maxBodyBytes : long.MaxValue;
        }

        // Automatic bound with a storage whose limits the interceptor cannot know: the index never removes from it (#1593).
        internal static bool IsVariantEvictionIndexOnly(CachePolicy policy)
        {
            return policy.VariantIndexCapacity == 0 && !(policy.Storage is MemoryCacheStorage);
        }

        // CachePolicy.VariantIndexCapacity, 0 meaning automatic (#473).
        internal static int ResolveVariantIndexCapacity(CachePolicy policy)
        {
            if (policy.VariantIndexCapacity > 0)
                return policy.VariantIndexCapacity;

            return policy.Storage is MemoryCacheStorage memoryStorage
                ? memoryStorage.MaxEntries
                : DefaultVariantIndexCapacity;
        }

        /// <summary>
        /// Wraps <paramref name="next"/> with cache lookup, conditional revalidation and storage of cacheable responses.
        /// </summary>
        /// <param name="next">The next pipeline stage.</param>
        /// <returns>The caching dispatch delegate.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="next"/> is null.</exception>
        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return async (request, handler, context, cancellationToken) =>
            {
                ThrowIfDisposed();

                if (IsUnsafeMethod(request.Method))
                {
                    await HandleUnsafeInvalidationAsync(request, handler, context, next, cancellationToken).ConfigureAwait(false);
                    return;
                }

                // RFC 9111 section 3.3: this cache does not store partial content, so a Range/If-Range request
                // is neither answered from a stored response nor allowed to store its (possibly 206) response.
                // RFC 9110 section 7.1: a caller Host that differs from the URI authority makes the target URI one the
                // key does not describe, so such a request bypasses the cache (#467).
                if (!CanCacheMethod(request.Method)
                    || !_policy.EnableCache
                    || IsRangeRequest(request.Headers)
                    || HasForeignHostHeader(request))
                {
                    await next(
                        request,
                        ReportForwarded(handler, GetUncachedForwardReason(request.Method)),
                        context,
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                var requestCacheControl = ParseCacheControl(request.Headers.GetValues("Cache-Control"));
                var forceRevalidation = requestCacheControl.NoCache || HasPragmaNoCache(request.Headers);
                // RFC 9111 section 5.2.1.7: only-if-cached never contacts the network; a request without a usable
                // stored response gets a 504 instead (#474).
                var onlyIfCached = requestCacheControl.OnlyIfCached;
                var baseKey = BuildBaseKey(request.Method, request.Uri, ResolvePartitionToken(request));
                var lookup = await TryLookupAsync(request, baseKey, cancellationToken).ConfigureAwait(false);
                // The decisions below need no body; one that serves the entry does (#1346). They run again on the complete
                // entry, which is another one when the stored entry was replaced since the lookup, or a miss when it is gone.
                if (lookup.Entry != null
                    && lookup.Entry.IsMetadataOnly
                    && !forceRevalidation
                    && SelectReuse(lookup.Entry, requestCacheControl, GetEntryNowUtc(lookup.Entry)) != StoredReuse.None)
                {
                    lookup = await LoadCompleteEntryAsync(baseKey, lookup, cancellationToken).ConfigureAwait(false);
                }

                var forwardReason = ForwardedMiss;
                if (lookup.Entry != null)
                {
                    var nowUtc = GetEntryNowUtc(lookup.Entry);
                    var isFresh = lookup.Entry.IsFresh(nowUtc);
                    forwardReason = isFresh ? ForwardedRequest : ForwardedStale;
                    if (forceRevalidation)
                    {
                        if (!onlyIfCached && _policy.EnableRevalidation && lookup.Entry.CanRevalidate())
                        {
                            await RevalidateAsync(
                                request,
                                ReportForwarded(handler, forwardReason),
                                context,
                                next,
                                cancellationToken,
                                baseKey,
                                lookup).ConfigureAwait(false);
                            return;
                        }
                    }
                    else
                    {
                        var reuse = SelectReuse(lookup.Entry, requestCacheControl, nowUtc);
                        if (reuse == StoredReuse.Fresh)
                        {
                            context.RecordEvent("CacheHit", new Dictionary<string, object>
                            {
                                { "key", BuildEventKey(baseKey) }
                            });
                            await ServeCachedEntryAsync(
                                handler,
                                lookup.Entry,
                                request,
                                context,
                                "HIT",
                                cacheStatusMember: FormatHitMember(lookup.Entry, nowUtc)).ConfigureAwait(false);
                            return;
                        }

                        if (reuse == StoredReuse.StaleWhileRevalidate)
                        {
                            context.RecordEvent("CacheHit", new Dictionary<string, object>
                            {
                                { "key", BuildEventKey(baseKey) }
                            });
                            // One background revalidation per base key and at most _maxBackgroundRevalidations in total
                            // (#475); a stale hit that finds its key in flight or the bound reached is served STALE only.
                            // The request is cloned before the response starts: the caller may dispose it from then on
                            // (#476). The clone and the slot are released here if serving fails.
                            var revalidationRequest = TryBeginBackgroundRevalidation(baseKey)
                                ? CloneForBackgroundRevalidation(request, baseKey)
                                : null;
                            try
                            {
                                await ServeCachedEntryAsync(
                                    handler,
                                    lookup.Entry,
                                    request,
                                    context,
                                    "STALE",
                                    cacheStatusMember: FormatHitMember(lookup.Entry, nowUtc)).ConfigureAwait(false);
                            }
                            catch
                            {
                                if (revalidationRequest != null)
                                    AbandonBackgroundRevalidation(revalidationRequest, baseKey);
                                throw;
                            }

                            if (revalidationRequest != null)
                                StartBackgroundRevalidation(revalidationRequest, next, baseKey, lookup, context.TimeoutOverride);
                            return;
                        }

                        // RFC 9111 section 5.2.1.2 (#1490): the request accepts this stale entry, so it is served as it
                        // is, without a revalidation, whatever EnableRevalidation says; with only-if-cached it answers
                        // instead of the 504. A request no-cache never gets here (forceRevalidation).
                        if (reuse == StoredReuse.MaxStale)
                        {
                            context.RecordEvent("CacheHit", new Dictionary<string, object>
                            {
                                { "key", BuildEventKey(baseKey) }
                            });
                            await ServeCachedEntryAsync(
                                handler,
                                lookup.Entry,
                                request,
                                context,
                                "STALE",
                                cacheStatusMember: FormatHitMember(lookup.Entry, nowUtc)).ConfigureAwait(false);
                            return;
                        }

                        if (!onlyIfCached && _policy.EnableRevalidation && lookup.Entry.CanRevalidate())
                        {
                            await RevalidateAsync(
                                request,
                                ReportForwarded(handler, forwardReason),
                                context,
                                next,
                                cancellationToken,
                                baseKey,
                                lookup).ConfigureAwait(false);
                            return;
                        }

                        // A fresh entry this request's max-age/min-fresh excludes stays for other requests, and
                        // only-if-cached leaves storage alone; the network response replaces the entry anyway.
                        if (!isFresh && !onlyIfCached)
                        {
                            await RemoveUnusableEntryBestEffortAsync(baseKey, lookup, cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }
                }

                context.RecordEvent("CacheMiss", new Dictionary<string, object>
                {
                    { "key", BuildEventKey(baseKey) }
                });

                if (onlyIfCached)
                {
                    await ServeGatewayTimeoutAsync(handler, request, context).ConfigureAwait(false);
                    return;
                }

                await next(
                    request,
                    new CacheStoringHandler(ReportForwarded(handler, forwardReason), this, request, baseKey),
                    context,
                    cancellationToken).ConfigureAwait(false);
            };
        }

        private Task HandleUnsafeInvalidationAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            DispatchFunc next,
            CancellationToken cancellationToken)
        {
            handler = ReportForwarded(handler, GetUncachedForwardReason(request.Method));
            if (!_policy.InvalidateOnUnsafeMethods)
                return next(request, handler, context, cancellationToken);

            // The response streams through untouched; invalidation runs when the status is known.
            return next(
                request,
                new UnsafeInvalidationHandler(this, handler, request.Uri, ResolvePartitionToken(request), cancellationToken),
                context,
                cancellationToken);
        }

        // RFC 9110 section 5.6.7: a sender generates IMF-fixdate, so a stored RFC 850 or asctime Last-Modified is
        // re-formatted (#1590). One that is not an HTTP-date is not sent: the origin would ignore it (section 13.1.3).
        // The same rule as FileDownloader.SelectStrongValidator for If-Range (#460).
        internal static bool TryFormatIfModifiedSince(string lastModified, out string ifModifiedSince)
        {
            if (TryParseHttpDate(lastModified, out var utc))
            {
                ifModifiedSince = utc.ToString("r", CultureInfo.InvariantCulture);
                return true;
            }

            ifModifiedSince = null;
            return false;
        }

        private async Task RevalidateAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            DispatchFunc next,
            CancellationToken cancellationToken,
            string baseKey,
            CacheLookupResult lookup)
        {
            context.RecordEvent("CacheRevalidate", new Dictionary<string, object>
            {
                { "key", BuildEventKey(baseKey) }
            });

            // The validation response is not buffered: RevalidationHandler sees the status first, serves the
            // merged stored entry for 304 and streams any other response to the caller (teeing it into the
            // store when storable). StreamingResponseRequested is left as the caller set it.
            var revalidationHandler = new RevalidationHandler(this, handler, request, baseKey, lookup, cancellationToken);

            // CreateDerived copies the request headers; the conditional fields go into that copy.
            var conditionalRequest = request.CreateDerived();
            try
            {
                if (!string.IsNullOrEmpty(lookup.Entry.ETag))
                    conditionalRequest.WithHeader("If-None-Match", lookup.Entry.ETag);
                if (TryFormatIfModifiedSince(lookup.Entry.LastModified, out var ifModifiedSince))
                    conditionalRequest.WithHeader("If-Modified-Since", ifModifiedSince);

                await context
                    .DispatchDerivedAsync(next, request, conditionalRequest, revalidationHandler, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                conditionalRequest.Dispose();
            }

            if (!revalidationHandler.RefetchRequired)
                return;

            // RFC 9111 section 4.3.4: the 304 named another representation than the stored one, so it updates nothing
            // (#485). Drop the entry and fetch the resource without the cache's validators, exactly like a miss; the
            // queued removal runs before the replacement's store (both keyed by baseKey).
            try
            {
                await RemoveStoredEntryAsync(baseKey, lookup.StorageKey, lookup.Entry, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Validator-mismatch removal failed", ex);
            }

            await next(
                request,
                new CacheStoringHandler(handler, this, request, baseKey),
                context,
                cancellationToken).ConfigureAwait(false);
        }

        // Called with the base key's background slot held (TryBeginBackgroundRevalidation); the slot is released here
        // when the clone fails.
        private UHttpRequest CloneForBackgroundRevalidation(UHttpRequest request, string baseKey)
        {
            try
            {
                return request.Clone();
            }
            catch
            {
                EndBackgroundRevalidation(baseKey);
                throw;
            }
        }

        private void AbandonBackgroundRevalidation(UHttpRequest revalidationRequest, string baseKey)
        {
            try
            {
                revalidationRequest.Dispose();
            }
            finally
            {
                EndBackgroundRevalidation(baseKey);
            }
        }

        // Takes over the clone and the base key's background slot: RunBackgroundRevalidationAsync disposes the one and
        // releases the other in its finally, on every path.
        private void StartBackgroundRevalidation(
            UHttpRequest revalidationRequest,
            DispatchFunc next,
            string baseKey,
            CacheLookupResult lookup,
            TimeoutOverride timeoutOverride)
        {
            QueueBackgroundWork(
                RunBackgroundRevalidationAsync(
                    revalidationRequest,
                    next,
                    baseKey,
                    lookup,
                    timeoutOverride,
                    _backgroundWorkToken),
                "revalidation");
        }

        // Claims the background-revalidation slot of baseKey. False when one is already in flight for it, the global
        // bound is reached or the interceptor is disposed. Every true result is paired with EndBackgroundRevalidation.
        private bool TryBeginBackgroundRevalidation(string baseKey)
        {
            lock (_backgroundRevalidationLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _backgroundRevalidations.Count >= _maxBackgroundRevalidations)
                    return false;

                return _backgroundRevalidations.Add(baseKey);
            }
        }

        private void EndBackgroundRevalidation(string baseKey)
        {
            lock (_backgroundRevalidationLock)
            {
                _backgroundRevalidations.Remove(baseKey);
            }
        }

        private async Task RunBackgroundRevalidationAsync(
            UHttpRequest request,
            DispatchFunc next,
            string baseKey,
            CacheLookupResult lookup,
            TimeoutOverride timeoutOverride,
            CancellationToken cancellationToken)
        {
            RequestContext context = null;
            try
            {
                // Detach from the foreground cache-hit path onto the thread pool. Task.Yield would resume
                // on the caller's SynchronizationContext (Unity main thread), which may not be pumping (#245).
                await new ThreadPoolHop();

                // Checked inside the try so the cloned request is disposed on cancel-before-start too.
                if (cancellationToken.IsCancellationRequested)
                    return;

                context = RequestContext.CreateForBackground(request, timeoutOverride);
                await RevalidateAsync(
                    request,
                    new BackgroundRevalidationSink(cancellationToken),
                    context,
                    next,
                    cancellationToken,
                    baseKey,
                    lookup).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Background revalidation failed", ex);
            }
            finally
            {
                try
                {
                    context?.Stop();
                    context?.Clear();
                    request.Dispose();
                }
                finally
                {
                    // Released even if cleanup throws, or the base key stays blocked and the global count leaks.
                    EndBackgroundRevalidation(baseKey);
                }
            }
        }

        // Queues the invalidation of uri in the requester's partition and, when that is not the shared one, in the
        // shared partition too (#466). The removals run on the background token (#463): the non-error response has
        // arrived, so RFC 9111 section 4.4 requires them whatever the caller does next; only dispose cancels them.
        // Each base key also records the invalidation time, which drops the store of a GET that started before it (#491).
        private void QueueUriInvalidation(Uri uri, string partitionToken, DateTime invalidatedAtUtc, List<Task> invalidations)
        {
            QueueUriInvalidationInPartition(uri, partitionToken, invalidatedAtUtc, invalidations);
            if (partitionToken != null)
                QueueUriInvalidationInPartition(uri, null, invalidatedAtUtc, invalidations);
        }

        private void QueueUriInvalidationInPartition(
            Uri uri,
            string partitionToken,
            DateTime invalidatedAtUtc,
            List<Task> invalidations)
        {
            QueueBaseKeyInvalidation(BuildBaseKey(HttpMethod.GET, uri, partitionToken), invalidatedAtUtc, invalidations);
            QueueBaseKeyInvalidation(BuildBaseKey(HttpMethod.HEAD, uri, partitionToken), invalidatedAtUtc, invalidations);
        }

        // reportFailures: the task faults with the first failed storage call, after every removal was attempted.
        private void QueueBaseKeyInvalidation(
            string baseKey,
            DateTime invalidatedAtUtc,
            List<Task> invalidations,
            bool reportFailures = false)
        {
            RecordInvalidation(baseKey, invalidatedAtUtc);
            var invalidation = QueueMutationAsync(
                baseKey,
                static (owner, key, token, state) => owner.InvalidateBaseKeyCoreAsync(key, state != null, token),
                _backgroundWorkToken,
                reportFailures ? s_reportFailures : null);
            // Owned by the background tracker too, so dispose waits for it after the caller stops waiting. Its
            // faults reach the caller, which logs them; the tracker does not log them again.
            QueueBackgroundWork(invalidation, null);
            invalidations.Add(invalidation);
        }

        private void RecordInvalidation(string baseKey, DateTime invalidatedAtUtc)
        {
            lock (_invalidationLock)
            {
                if (_invalidatedAtUtc.Count >= MaxTrackedInvalidations && !_invalidatedAtUtc.ContainsKey(baseKey))
                {
                    // Bounded: the floor stands in for every cleared key. It can only drop more stores, never keep
                    // one that precedes an invalidation.
                    ClearInvalidationTableUnsafe();
                }

                if (!_invalidatedAtUtc.TryGetValue(baseKey, out var previous) || previous < invalidatedAtUtc)
                    _invalidatedAtUtc[baseKey] = invalidatedAtUtc;
                if (_latestInvalidationUtc < invalidatedAtUtc)
                    _latestInvalidationUtc = invalidatedAtUtc;
            }
        }

        private void ClearInvalidationTableUnsafe()
        {
            _invalidationFloorUtc = _latestInvalidationUtc;
            _allPartitionsFloorUtc = _latestAllPartitionsInvalidationUtc;
            _invalidatedAtUtc.Clear();
        }

        // RFC 9111 section 4.4 (#491): a response to a request that started before the last invalidation of its base key
        // may predate the unsafe change, so storing it would bring the invalidated representation back. A request stamped
        // in the same clock tick as the invalidation has an unknown order, so it is treated as preceding it (<=): the
        // conservative choice only skips a store, it never keeps an invalidated representation.
        private bool PrecedesInvalidation(string baseKey, DateTime requestTimeUtc)
        {
            var allPartitionsKey = BuildAllPartitionsKey(baseKey);
            lock (_invalidationLock)
            {
                if (allPartitionsKey != null
                    && _invalidatedAtUtc.TryGetValue(allPartitionsKey, out var allInvalidatedAtUtc)
                    && requestTimeUtc <= allInvalidatedAtUtc)
                {
                    return true;
                }

                if (_invalidationFloorUtc != DateTime.MinValue && requestTimeUtc <= _invalidationFloorUtc)
                    return true;

                return _invalidatedAtUtc.TryGetValue(baseKey, out var invalidatedAtUtc) && requestTimeUtc <= invalidatedAtUtc;
            }
        }

        private async Task<CacheLookupResult> TryLookupAsync(
            UHttpRequest request,
            string baseKey,
            CancellationToken cancellationToken)
        {
            await AwaitPendingMutationAsync(baseKey, cancellationToken).ConfigureAwait(false);

            var signatures = GetSignatureSnapshot(baseKey, out var consultRecord);
            if (signatures.Length == 0)
                signatures = UnvariedSignatures;

            // RFC 9111 section 4.1: when several stored responses match, the most recent one is used (#479).
            CacheLookupResult selected = default;
            for (int i = 0; ; i++)
            {
                if (i == signatures.Length)
                {
                    // No synced bucket (e.g. after a restart): the persisted variant record names the Vary
                    // signatures the index cannot know (#470). Read only after the indexed keys missed.
                    if (selected.Entry != null || !consultRecord)
                        return selected;

                    consultRecord = false;
                    signatures = await ReadRecordedSignaturesAsync(baseKey, signatures, cancellationToken)
                        .ConfigureAwait(false);
                    i = -1;
                    continue;
                }

                var signature = signatures[i];
                var varyHeaders = ParseSignature(signature);
                var varyKey = BuildVaryKey(request.Headers, varyHeaders);
                var storageKey = BuildStorageKey(baseKey, varyKey);

                CacheEntry entry;
                try
                {
                    entry = await ReadMetadataAsync(storageKey, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    // RFC 9111 section 3: a cache may always decline to use a stored response, so a storage
                    // fault is a miss and the request goes to the network (#462). An entry found under another
                    // signature is not used either: the unreadable one may be the more recent response.
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Lookup failed; treating as a miss", ex);
                    return default;
                }

                if (entry == null)
                {
                    UnregisterStoredVariant(baseKey, storageKey, foundMissing: true);
                    continue;
                }

                if (IsInvalidatedInAllPartitions(baseKey, entry))
                {
                    await RemoveUnusableEntryBestEffortAsync(
                        baseKey, new CacheLookupResult(entry, storageKey), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (selected.Entry == null || IsMoreRecent(entry, selected.Entry))
                    selected = new CacheLookupResult(entry, storageKey);
            }
        }

        // The entry of storageKey for a decision, without its body when the storage can leave it out (#1346).
        private Task<CacheEntry> ReadMetadataAsync(string storageKey, CancellationToken cancellationToken)
        {
            return _metadataStorage != null
                ? _metadataStorage.GetMetadataAsync(storageKey, cancellationToken)
                : _policy.Storage.GetAsync(storageKey, cancellationToken);
        }

        // The complete entry stored now under the key of a metadata-only lookup (#1346): the looked-up entry, a newer one
        // that replaced it, or default when there is none to use. The metadata read before is dropped, so a body is never
        // paired with the fields of another entry. The key holds the request's Vary values, so whatever is stored under it
        // still matches the request (RFC 9111 section 4.1); its freshness is for the caller to decide again. As in the
        // lookup, a storage fault is a miss.
        private async Task<CacheLookupResult> LoadCompleteEntryAsync(
            string baseKey,
            CacheLookupResult lookup,
            CancellationToken cancellationToken)
        {
            CacheEntry entry;
            try
            {
                entry = await _policy.Storage.GetAsync(lookup.StorageKey, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Body read failed; treating as a miss", ex);
                return default;
            }

            if (entry == null)
            {
                UnregisterStoredVariant(baseKey, lookup.StorageKey, foundMissing: true);
                return default;
            }

            return entry.IsMetadataOnly || IsInvalidatedInAllPartitions(baseKey, entry)
                ? default
                : new CacheLookupResult(entry, lookup.StorageKey);
        }

        // RFC 9111 section 4.1: "most recent" as determined by the Date header field; the receive time breaks a tie
        // (Date has one-second resolution) and stands in for a Date that does not parse.
        private static bool IsMoreRecent(CacheEntry candidate, CacheEntry current)
        {
            var candidateDate = TryParseHttpDate(candidate.Headers?.Get("Date"), out var parsedCandidate)
                ? parsedCandidate
                : candidate.CachedAtUtc;
            var currentDate = TryParseHttpDate(current.Headers?.Get("Date"), out var parsedCurrent)
                ? parsedCurrent
                : current.CachedAtUtc;
            if (candidateDate != currentDate)
                return candidateDate > currentDate;

            return candidate.CachedAtUtc > current.CachedAtUtc;
        }

        /// <summary>The entry of a full response, or default when it must not be stored.</summary>
        /// <param name="responseHeaders">The fields as received, handed over: they are changed and become the entry's
        /// headers (#488).</param>
        internal PreparedCacheEntry PrepareEntryForStorage(
            Uri requestUri,
            HttpHeaders requestHeaders,
            HttpStatusCode statusCode,
            HttpHeaders responseHeaders,
            ReadOnlyMemory<byte> bodySnapshot,
            HttpHeaders trailers,
            DateTime? responseTimeUtc,
            DateTime? requestTimeUtc,
            Uri responseUrl,
            string baseKey,
            HttpHeaders lookupRequestHeaders)
        {
            // requestHeaders are the effective request's (as it left the pipeline, #495); lookupRequestHeaders are
            // the headers the cache looked up with, or null when they are the same request.
            requestHeaders = requestHeaders ?? new HttpHeaders();

            // The shared builder evaluates responseHeaders as received, then strips them (#481, #486).
            return BuildEntryForStorage(
                requestHeaders,
                lookupRequestHeaders,
                statusCode,
                responseHeaders ?? new HttpHeaders(),
                bodySnapshot,
                trailers,
                responseUrl ?? requestUri,
                responseTimeUtc,
                requestTimeUtc,
                baseKey);
        }

        /// <summary>
        /// The one storability decision and entry builder (#486), shared by a full response
        /// (<see cref="PrepareEntryForStorage"/>) and a stored response freshened by a 304
        /// (<see cref="MergeNotModifiedEntry"/>, RFC 9111 section 4.3.4), so the same header fields give the same
        /// decision on both paths. Returns default when the response must not be stored.
        /// </summary>
        /// <param name="requestHeaders">The effective request's headers, as it left the pipeline (#495): the storage
        /// rules and the Vary check read them.</param>
        /// <param name="lookupRequestHeaders">The headers the cache looked up with, or null when they are
        /// <paramref name="requestHeaders"/>: they select the variant (the key).</param>
        /// <param name="headers">The response fields to store, a copy this method owns: evaluated as received, then
        /// stripped of hop-by-hop fields and given a Date and the corrected Age; they become the entry's headers.</param>
        /// <param name="responseTimeUtc">response_time (RFC 9111 section 4.2.3); null means now, without a response
        /// delay.</param>
        private PreparedCacheEntry BuildEntryForStorage(
            HttpHeaders requestHeaders,
            HttpHeaders lookupRequestHeaders,
            HttpStatusCode statusCode,
            HttpHeaders headers,
            ReadOnlyMemory<byte> body,
            HttpHeaders trailers,
            Uri responseUrl,
            DateTime? responseTimeUtc,
            DateTime? requestTimeUtc,
            string baseKey)
        {
            if (!TryEvaluateFields(
                    requestHeaders,
                    lookupRequestHeaders,
                    statusCode,
                    headers,
                    responseTimeUtc,
                    requestTimeUtc,
                    out var fields))
            {
                return default;
            }

            var varyKey = BuildVaryKey(lookupRequestHeaders ?? requestHeaders, fields.VaryHeaders);
            var storageKey = BuildStorageKey(baseKey, varyKey);
            var signature = BuildSignature(fields.VaryHeaders);

            var entry = new CacheEntry(
                key: storageKey,
                statusCode: statusCode,
                body: body,
                cachedAtUtc: fields.ReceivedAtUtc,
                expiresAtUtc: fields.ExpiresAtUtc,
                eTag: fields.ETag,
                lastModified: fields.LastModified,
                responseUrl: responseUrl,
                varyHeaders: fields.VaryHeaders,
                varyKey: varyKey,
                staleWhileRevalidate: fields.StaleWhileRevalidate,
                alwaysValidate: fields.AlwaysValidate,
                noStaleReuse: fields.NoStaleReuse,
                trailers: trailers,
                ownedHeaders: headers).WithMonotonicAnchor(_utcNow(), _monotonicTimestamp());

            return new PreparedCacheEntry(entry, signature);
        }

        /// <summary>
        /// Whether the header fields of a full response allow storing it, known before its body is read (#492). The
        /// same evaluation <see cref="PrepareEntryForStorage"/> runs, on a copy: <paramref name="responseHeaders"/>
        /// stay as received.
        /// </summary>
        internal bool FieldsAllowStorage(
            HttpHeaders requestHeaders,
            HttpHeaders lookupRequestHeaders,
            int statusCode,
            HttpHeaders responseHeaders,
            DateTime responseTimeUtc,
            DateTime requestTimeUtc)
        {
            return TryEvaluateFields(
                requestHeaders,
                lookupRequestHeaders,
                (HttpStatusCode)statusCode,
                responseHeaders.Clone(),
                responseTimeUtc,
                requestTimeUtc,
                out _);
        }

        /// <summary>
        /// The header-only storability decision (RFC 9111 sections 3 and 4.1) and what it derives from the fields.
        /// Parameters as in <see cref="BuildEntryForStorage"/>; <paramref name="headers"/> are changed in place into
        /// the fields to store. The decision does not depend on the clock, only the derived times do.
        /// </summary>
        private bool TryEvaluateFields(
            HttpHeaders requestHeaders,
            HttpHeaders lookupRequestHeaders,
            HttpStatusCode statusCode,
            HttpHeaders headers,
            DateTime? responseTimeUtc,
            DateTime? requestTimeUtc,
            out EvaluatedFields fields)
        {
            fields = default;

            // RFC 9110 section 7.6.1, RFC 9111 section 3.1: Cache-Control, Set-Cookie, Vary and Pragma are evaluated on
            // the fields as received; a field the Connection header names is dropped only from the stored copy (#481).
            var cacheControl = ParseCacheControl(headers.GetValues("Cache-Control"));
            // A 304 can make the stored response unstorable (no-store, private) or arrive for a request that forbids
            // storing (no-store, Authorization): the same rules as a full response (#487).
            if (!PassesStorageRules(requestHeaders, headers, cacheControl))
                return false;

            if (!TryResolveVary(headers, out var varyHeaders, out var varyIsWildcard))
                return false;
            if (varyIsWildcard)
                return false;

            if (TryResolveSensitiveVaryFlags(varyHeaders, out var hasCookieVary, out var hasAuthVary))
            {
                if ((hasCookieVary && !_policy.AllowVaryCookie) || (hasAuthVary && !_policy.AllowVaryAuthorization))
                    return false;
            }

            var pragmaNoCache = HasPragmaNoCache(headers);
            StripHopByHopHeaders(headers);

            // response_time (RFC 9111 section 4.2.3): when the response (or the 304) arrived, not when this store runs;
            // its Age is corrected by its request's response_delay.
            var nowUtc = responseTimeUtc ?? _utcNow();
            EnsureDateHeader(headers, nowUtc);
            if (responseTimeUtc.HasValue)
                ApplyResponseDelay(headers, requestTimeUtc, responseTimeUtc.Value);
            var expiresAtUtc = ResolveExpiry(nowUtc, cacheControl, headers);
            var eTag = headers.Get("ETag");
            var lastModified = headers.Get("Last-Modified");
            // no-cache validates before every reuse (RFC 9111 section 5.2.2.4); must-revalidate only forbids stale reuse
            // (section 5.2.2.2), so a fresh must-revalidate response is a HIT.
            var alwaysValidate = cacheControl.NoCache || pragmaNoCache;
            var noStaleReuse = cacheControl.MustRevalidate;

            if (!expiresAtUtc.HasValue
                && !TryResolveMissingFreshness(
                    nowUtc,
                    statusCode,
                    headers,
                    alwaysValidate,
                    noStaleReuse,
                    eTag,
                    lastModified,
                    out expiresAtUtc))
            {
                return false;
            }

            // RFC 9111 section 4.1: a stored response is selected by the lookup-time headers of later requests, but
            // it answers the effective request. Store only when both agree on every Vary-nominated header (#495);
            // the key is then the one a later lookup computes.
            if (lookupRequestHeaders != null &&
                !VaryNominatedHeadersMatch(lookupRequestHeaders, requestHeaders, varyHeaders, headers))
            {
                return false;
            }

            fields = new EvaluatedFields(
                varyHeaders,
                nowUtc,
                expiresAtUtc,
                eTag,
                lastModified,
                cacheControl.StaleWhileRevalidate,
                alwaysValidate,
                noStaleReuse);
            return true;
        }

        // RFC 9111 sections 3, 5.2.1.5, 5.2.2.3, 5.2.2.5 and 3.5 plus the policy: the request and response rules every
        // stored response passes, whether it is a full response or a stored one freshened by a 304 (#487).
        private bool PassesStorageRules(
            HttpHeaders requestHeaders,
            HttpHeaders responseHeaders,
            in CacheControlDirectives responseCacheControl)
        {
            if (!_policy.AllowSetCookieResponses && responseHeaders.Contains("Set-Cookie"))
                return false;

            if (!_policy.AllowCacheForAuthorizedRequests
                && requestHeaders.Contains("Authorization")
                && !responseCacheControl.Public)
            {
                return false;
            }

            if (responseCacheControl.NoStore)
                return false;

            if (responseCacheControl.Private && !_policy.AllowPrivateResponses)
                return false;

            return !ParseCacheControl(requestHeaders.GetValues("Cache-Control")).NoStore;
        }

        // A response without explicit freshness (no max-age/s-maxage/Expires). Returns false when it must not be stored.
        // - heuristic freshness on, a heuristically cacheable status and a Last-Modified: the heuristic lifetime of
        //   RFC 9111 section 4.2.2, whatever DoNotCacheWithoutFreshness says (#484).
        // - no-cache with a validator: stored without an expiry; AlwaysValidate makes every use revalidate.
        // - must-revalidate with a validator: stored even under DoNotCacheWithoutFreshness, with a zero lifetime; never a
        //   null expiry: must-revalidate alone allows fresh HITs, so null would be a HIT forever.
        // - DoNotCacheWithoutFreshness: not stored.
        // - otherwise the freshness lifetime is zero (RFC 9111 section 4.2: no explicit or heuristic lifetime means stale),
        //   exactly like max-age=0: stored only with a validator and revalidated before every reuse. A null expiry would
        //   mean "never expires" (CacheEntry.IsExpired) and serve the response as a HIT forever.
        private bool TryResolveMissingFreshness(
            DateTime nowUtc,
            HttpStatusCode statusCode,
            HttpHeaders headers,
            bool alwaysValidate,
            bool noStaleReuse,
            string eTag,
            string lastModified,
            out DateTime? expiresAtUtc)
        {
            expiresAtUtc = null;
            if (_policy.EnableHeuristicFreshness && TryGetHeuristicLifetime(statusCode, headers, out var heuristicLifetime))
            {
                // Like an explicit lifetime, counted from the corrected initial age (RFC 9111 section 4.2.3).
                // Whole-second Age (an int): exact on every runtime, second resolution by design (#1557).
                expiresAtUtc = AddClamped(nowUtc, heuristicLifetime - TimeSpan.FromSeconds(ParseAgeSeconds(headers)));
                return true;
            }

            var hasValidator = CacheEntry.HasValidator(eTag, lastModified);
            var revalidateOnEveryUse = alwaysValidate && hasValidator;
            if (!(hasValidator && (alwaysValidate || noStaleReuse)) && _policy.DoNotCacheWithoutFreshness)
                return false;

            if (revalidateOnEveryUse)
                return true;

            // A stale entry without a validator can never be reused (it is removed on lookup), so it is not stored.
            if (!hasValidator)
                return false;

            expiresAtUtc = nowUtc;
            return true;
        }

        // RFC 9111 section 4.2.2: a heuristic applies only to a status code defined as heuristically cacheable (RFC 9110
        // section 15.1; 206 is never stored here) and is a fraction of the time since Last-Modified: 10 % of
        // Date - Last-Modified, capped by HeuristicFreshnessLifetime. A Last-Modified at or after Date gives zero (stale).
        // Without a valid Last-Modified there is no heuristic. headers carry a Date (EnsureDateHeader ran).
        private bool TryGetHeuristicLifetime(HttpStatusCode statusCode, HttpHeaders headers, out TimeSpan lifetime)
        {
            lifetime = TimeSpan.Zero;
            if (!IsHeuristicallyCacheable(statusCode)
                || !TryParseHttpDate(headers.Get("Last-Modified"), out var lastModifiedUtc)
                || !TryParseHttpDate(headers.Get("Date"), out var dateUtc))
            {
                return false;
            }

            if (dateUtc > lastModifiedUtc)
                lifetime = TimeSpan.FromTicks((dateUtc - lastModifiedUtc).Ticks / 10);

            var cap = CacheDeltaSeconds.ClampLifetime(_policy.HeuristicFreshnessLifetime);
            if (lifetime > cap)
                lifetime = cap;

            return true;
        }

        // storageRequestHeaders: the conditional request as it was sent (#495), for the storage rules and the Vary check;
        // request.Headers still select the variant (the lookup-time headers).
        internal PreparedCacheEntry MergeNotModifiedEntry(
            UHttpRequest request,
            HttpHeaders storageRequestHeaders,
            CacheEntry existing,
            HttpHeaders notModifiedHeaders,
            string baseKey,
            DateTime requestTimeUtc,
            DateTime responseTimeUtc)
        {
            var mergedHeaders = existing.Headers.Clone();
            // The stored Age and Date describe the old response; the 304 is the new response (RFC 9111 section 4.2.3:
            // age is counted from the last validation). Keep only the 304's own values, or the receive time as Date.
            mergedHeaders.Remove("Age");
            mergedHeaders.Remove("Date");
            foreach (var field in notModifiedHeaders.Fields)
            {
                var name = field.Name;

                // RFC 9111 section 3.2. The stored body is whatever the inner pipeline produced (e.g. decoded by
                // Decompression), so a 304 repeating Content-Encoding must not relabel it. Content-Type is updated:
                // the stored bytes are not parsed by the cache.
                if (IsNotModifiedMergeExcluded(name))
                    continue;

                // A cookie the policy keeps out of storage stays out when a 304 carries it; the revalidating
                // consumer still receives it (ServeCachedEntryAsync), later hits never replay it.
                if (!_policy.AllowSetCookieResponses && string.Equals(name, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    continue;

                mergedHeaders.Remove(name);
                var values = field.Values;
                for (int j = 0; j < values.Count; j++)
                    mergedHeaders.Add(name, values[j]);
            }

            // The merged fields go through the same decision and builder as a full response (#486): the storage rules
            // and the Vary check read the conditional request as it was sent, request.Headers select the variant.
            var effectiveHeaders = storageRequestHeaders ?? request.Headers;
            return BuildEntryForStorage(
                effectiveHeaders,
                ReferenceEquals(effectiveHeaders, request.Headers) ? null : request.Headers,
                existing.StatusCode,
                mergedHeaders,
                existing.Body,
                existing.Trailers,
                existing.ResponseUrl,
                responseTimeUtc,
                requestTimeUtc,
                baseKey);
        }

        private async Task ServeCachedEntryAsync(
            IHttpHandler handler,
            CacheEntry entry,
            UHttpRequest request,
            RequestContext context,
            string provenance,
            IReadOnlyList<string> responseSetCookies = null,
            string cacheStatusMember = null)
        {
            // The one header copy of a hit (#488): the entry may be the storage's own instance and is never changed.
            var headers = entry.Headers.Clone();
            var ageSeconds = ComputeCurrentAgeSeconds(entry, GetEntryNowUtc(entry));
            headers.Set("Age", ageSeconds.ToString(CultureInfo.InvariantCulture));
            ReportProvenance(headers, context, provenance);
            // RFC 9211 section 2: after the members the stored response carries. A validated entry has none here: its
            // request went forward, so CacheStatusHandler adds the member.
            if (cacheStatusMember != null)
                headers.Add(CacheStatusFieldName, cacheStatusMember);

            // A revalidating 304's own Set-Cookie belongs to this response only (never merged into storage when the
            // policy refuses Set-Cookie responses).
            if (responseSetCookies != null && responseSetCookies.Count > 0)
            {
                headers.Remove("Set-Cookie");
                for (int i = 0; i < responseSetCookies.Count; i++)
                    headers.Add("Set-Cookie", responseSetCookies[i]);
            }

            // Cache hits synthesize the same handler lifecycle as a network response.
            // OnRequestStart here means "response delivery begins", not "socket dispatch started".
            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync(
                (int)entry.StatusCode,
                headers,
                new BufferedResponseBodySource(entry.Body, entry.Trailers.Count == 0 ? null : entry.Trailers),
                context).ConfigureAwait(false);
        }

        // RFC 9111 section 5.2.1.7: only-if-cached without a usable stored response is answered with 504 (Gateway
        // Timeout), a normal response (CLAUDE.md section 3), with the handler lifecycle of a network response.
        private async Task ServeGatewayTimeoutAsync(IHttpHandler handler, UHttpRequest request, RequestContext context)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Length", "0");
            ReportProvenance(headers, context, "MISS");
            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync(
                (int)HttpStatusCode.GatewayTimeout,
                headers,
                new BufferedResponseBodySource(ReadOnlyMemory<byte>.Empty),
                context).ConfigureAwait(false);
        }

        // #489: the provenance of a response the cache answers itself always goes to the request context; the X-Cache
        // field only when the policy asks for it and never over one the stored response carries (an origin's or a CDN's).
        private void ReportProvenance(HttpHeaders headers, RequestContext context, string provenance)
        {
            context.SetState(ProvenanceStateKey, provenance);
            if (_policy.AddXCacheHeader && !headers.Contains("X-Cache"))
                headers.Set("X-Cache", provenance);
        }

        // How a stored entry answers a request without a validation first.
        private enum StoredReuse
        {
            None,
            Fresh,
            StaleWhileRevalidate,
            MaxStale
        }

        // For a request without no-cache. Reads only the entry's metadata.
        private StoredReuse SelectReuse(CacheEntry entry, in CacheControlDirectives requestCacheControl, DateTime nowUtc)
        {
            var isFresh = entry.IsFresh(nowUtc);
            if (isFresh && SatisfiesRequestFreshness(entry, requestCacheControl, nowUtc))
                return StoredReuse.Fresh;

            // RFC 9111 sections 5.2.1.1 and 5.2.1.3: max-age and min-fresh exclude stale responses, so the
            // stale-while-revalidate answer is not taken for them (#474); only-if-cached allows no revalidation.
            if (!requestCacheControl.OnlyIfCached
                && !requestCacheControl.MaxAge.HasValue
                && !requestCacheControl.MinFresh.HasValue
                && _policy.EnableRevalidation
                && entry.IsStaleWhileRevalidate(nowUtc))
            {
                return StoredReuse.StaleWhileRevalidate;
            }

            return !isFresh && AcceptsStaleEntry(entry, requestCacheControl, nowUtc) ? StoredReuse.MaxStale : StoredReuse.None;
        }

        // RFC 9111 sections 5.2.1.1 and 5.2.1.3 (#474): a fresh entry still answers only a request whose max-age admits
        // its current age and whose min-fresh its remaining freshness. The age is the exact one (the corrected initial
        // age plus the resident time, not rounded down), so max-age=0, the reload idiom, validates any entry that has
        // aged at all.
        private static bool SatisfiesRequestFreshness(
            CacheEntry entry,
            in CacheControlDirectives requestCacheControl,
            DateTime nowUtc)
        {
            if (requestCacheControl.MaxAge.HasValue)
            {
                var residentTime = nowUtc > entry.CachedAtUtc ? nowUtc - entry.CachedAtUtc : TimeSpan.Zero;
                // Whole-second Age (an int): exact on every runtime, second resolution by design (#1557).
                var age = TimeSpan.FromSeconds(ParseAgeSeconds(entry.Headers)) + residentTime;
                if (age > requestCacheControl.MaxAge.Value)
                    return false;
            }

            // An entry without an expiry never expires, so it satisfies any min-fresh.
            if (requestCacheControl.MinFresh.HasValue
                && entry.ExpiresAtUtc.HasValue
                && entry.ExpiresAtUtc.Value - nowUtc < requestCacheControl.MinFresh.Value)
            {
                return false;
            }

            return true;
        }

        // RFC 9111 section 5.2.1.2 (#1490): a request max-stale accepts a stale entry whose staleness (the time since it
        // expired) is at most its argument, or any staleness without one. Section 4.2.4 forbids it for an entry that
        // must not be served stale: no-cache (AlwaysValidate) or must-revalidate (NoStaleReuse); an entry without an
        // expiry never goes stale. The request's max-age still bounds the entry's age (section 5.2.1.1), and min-fresh
        // asks for remaining freshness a stale entry does not have (section 5.2.1.3), so SatisfiesRequestFreshness
        // refuses it for any min-fresh.
        private static bool AcceptsStaleEntry(
            CacheEntry entry,
            in CacheControlDirectives requestCacheControl,
            DateTime nowUtc)
        {
            if (!requestCacheControl.MaxStaleUnlimited && !requestCacheControl.MaxStale.HasValue)
                return false;
            if (entry.AlwaysValidate || entry.NoStaleReuse || !entry.ExpiresAtUtc.HasValue)
                return false;
            if (!entry.IsExpired(nowUtc) || !SatisfiesRequestFreshness(entry, requestCacheControl, nowUtc))
                return false;
            if (requestCacheControl.MaxStaleUnlimited)
                return true;

            var staleness = nowUtc - entry.ExpiresAtUtc.Value;
            return staleness <= CacheDeltaSeconds.ClampLifetime(requestCacheControl.MaxStale.Value);
        }

        // RFC 9110 section 7.1: Host carries the authority of the target URI. One the caller set to anything other than
        // the request URI's authority (or several Host lines) names a target the cache key does not hold (#467).
        private static bool HasForeignHostHeader(UHttpRequest request)
        {
            var values = request.Headers.GetValues("Host");
            if (values.Count == 0)
                return false;

            if (values.Count > 1 || request.Uri == null || !request.Uri.IsAbsoluteUri)
                return true;

            var host = values[0]?.Trim();
            if (string.IsNullOrEmpty(host))
                return true;

            var uri = request.Uri;
            return !string.Equals(host, uri.Authority, StringComparison.OrdinalIgnoreCase)
                   && !string.Equals(
                       host,
                       uri.Host + ":" + uri.Port.ToString(CultureInfo.InvariantCulture),
                       StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldConsiderForStorage(HttpMethod requestMethod, HttpStatusCode responseStatusCode)
        {
            var numericStatusCode = (int)responseStatusCode;

            // RFC 9111 section 3.3: a cache that does not implement partial-content storage MUST NOT store
            // a 206 response.
            if (numericStatusCode == 206)
                return false;

            return ((numericStatusCode >= 200 && numericStatusCode < 300)
                    || IsRfc9111CacheableByDefault(responseStatusCode))
                   && requestMethod != HttpMethod.OPTIONS;
        }

        private static bool IsRangeRequest(HttpHeaders headers)
        {
            return headers != null && (headers.Contains("Range") || headers.Contains("If-Range"));
        }

        private bool CanCacheMethod(HttpMethod method)
        {
            if (method == HttpMethod.GET)
                return true;

            return _policy.CacheHeadRequests && method == HttpMethod.HEAD;
        }

        private static bool IsUnsafeMethod(HttpMethod method)
        {
            return method == HttpMethod.POST
                   || method == HttpMethod.PUT
                   || method == HttpMethod.PATCH
                   || method == HttpMethod.DELETE;
        }

        /// <summary>
        /// Cancels background work (stores, stale-while-revalidate revalidations, invalidations) and returns without
        /// waiting for it. A storage this interceptor created is disposed once that work has finished, or after
        /// 5 seconds if it has not; use <see cref="DisposeAsync"/> to wait for that.
        /// A storage the caller assigned to <see cref="CachePolicy.Storage"/> is owned by the caller and is not disposed.
        /// </summary>
        public void Dispose()
        {
            if (!TryBeginDispose())
                return;

            // Owned by _disposeCompletion: CompleteDisposeAsync catches and logs its own faults.
            _ = CompleteDisposeAsync();
        }

        /// <summary>
        /// Cancels background work (stores, stale-while-revalidate revalidations, invalidations) and completes once
        /// that work has finished, or after 5 seconds if it has not, and a storage this
        /// interceptor owns (the default storage its policy created) has been disposed. A storage the caller assigned to
        /// <see cref="CachePolicy.Storage"/> is owned by the caller: dispose it after this completes so no background
        /// store reaches a disposed storage.
        /// Calling it again, or after <see cref="Dispose"/>, returns the same completion.
        /// </summary>
        /// <returns>A task that completes when the interceptor has finished disposing.</returns>
        public ValueTask DisposeAsync()
        {
            if (TryBeginDispose())
                return new ValueTask(CompleteDisposeAsync());

            return new ValueTask(_disposeCompletion.Task);
        }

        // The longest time dispose waits for background work before it disposes a storage this interceptor created. The
        // work is cancelled first, so it normally finishes well before.
        internal static readonly TimeSpan DefaultDisposeDrainTimeout = TimeSpan.FromSeconds(5);

        // Bound of _invalidatedAtUtc (#491).
        internal const int MaxTrackedInvalidations = 1024;

        private bool TryBeginDispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return false;

            try
            {
                _backgroundWorkCancellation.Cancel();
            }
            finally
            {
                // Background work holds _backgroundWorkToken, which stays readable (and cancelled).
                _backgroundWorkCancellation.Dispose();
            }

            return true;
        }

        // #490: owned storage is disposed only after the background work drained or the bound elapsed, so a store
        // in flight never reaches a disposed storage. Never throws; completes _disposeCompletion on every path.
        private async Task CompleteDisposeAsync()
        {
            try
            {
                var drained = BeginBackgroundWorkDrain();
                if (!drained.IsCompleted)
                {
                    using (var delayCancellation = new CancellationTokenSource())
                    {
                        var bound = Task.Delay(
                            TimeSpan.FromTicks(Interlocked.Read(ref _disposeDrainTimeoutTicks)),
                            delayCancellation.Token);
                        var first = await Task.WhenAny(drained, bound).ConfigureAwait(false);
                        delayCancellation.Cancel();
                        if (!ReferenceEquals(first, drained))
                            TurboDiagnostics.Log("[TurboHTTP][Cache] Background work did not finish before dispose");
                    }
                }

                if (_ownsStorage && _policy.Storage is IDisposable disposableStorage)
                    disposableStorage.Dispose();
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Dispose failed", ex);
            }
            finally
            {
                _disposeCompletion.TrySetResult(null);
            }
        }

        private Task BeginBackgroundWorkDrain()
        {
            TaskCompletionSource<object> drained;
            lock (_backgroundWorkLock)
            {
                drained = _backgroundWorkDrained ??=
                    new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_backgroundWorkCount != 0)
                    return drained.Task;
            }

            drained.TrySetResult(null);
            return drained.Task;
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(CacheInterceptor));
        }

        /// <summary>Stores a response in the background, after the mutations of its base key queued before it.</summary>
        /// <remarks>The header collections are handed over: the caller must not change them again, and
        /// <paramref name="responseHeaders"/> are changed into the stored fields (#488).</remarks>
        internal void QueueStoreResponse(
            HttpMethod requestMethod,
            Uri requestUri,
            HttpHeaders requestHeaders,
            string baseKey,
            int statusCode,
            HttpHeaders responseHeaders,
            CacheStoreBody body,
            HttpHeaders trailers = null,
            DateTime? responseTimeUtc = null,
            DateTime? requestTimeUtc = null,
            HttpHeaders lookupRequestHeaders = null)
        {
            QueueBackgroundWork(
                QueueMutationAsync(
                    baseKey,
                    static (owner, key, token, state) =>
                    {
                        var storeState = (StoreResponseState)state;
                        return owner.StoreResponseAsync(
                            storeState.RequestMethod,
                            storeState.RequestUri,
                            storeState.RequestHeaders,
                            key,
                            storeState.StatusCode,
                            storeState.ResponseHeaders,
                            storeState.Trailers,
                            storeState.ResponseTimeUtc,
                            storeState.RequestTimeUtc,
                            storeState.Body,
                            storeState.LookupRequestHeaders,
                            token);
                    },
                    _backgroundWorkToken,
                    new StoreResponseState(
                        requestMethod,
                        requestUri,
                        requestHeaders,
                        statusCode,
                        responseHeaders,
                        trailers,
                        responseTimeUtc,
                        requestTimeUtc,
                        body,
                        lookupRequestHeaders)),
                "store");
        }

        /// <summary>
        /// Queues the removal of what a storable response supersedes when its body is above the storage's own limit
        /// (#1725): the entry under its key and the variants of every other Vary signature, exactly what storing it would
        /// replace. Best-effort like a store: a failure is logged.
        /// </summary>
        /// <remarks>The header collections are handed over, as for <see cref="QueueStoreResponse"/>.</remarks>
        internal void QueueSupersededRemoval(
            HttpMethod requestMethod,
            Uri requestUri,
            HttpHeaders requestHeaders,
            string baseKey,
            int statusCode,
            HttpHeaders responseHeaders,
            DateTime responseTimeUtc,
            DateTime requestTimeUtc,
            HttpHeaders lookupRequestHeaders)
        {
            try
            {
                QueueStoreResponse(
                    requestMethod,
                    requestUri,
                    requestHeaders,
                    baseKey,
                    statusCode,
                    responseHeaders,
                    CacheStoreBody.TooLargeForStorage,
                    trailers: null,
                    responseTimeUtc,
                    requestTimeUtc,
                    lookupRequestHeaders);
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Failed to queue the removal of a superseded response", ex);
            }
        }

        private async Task StoreResponseAsync(
            HttpMethod requestMethod,
            Uri requestUri,
            HttpHeaders requestHeaders,
            string baseKey,
            int statusCode,
            HttpHeaders responseHeaders,
            HttpHeaders trailers,
            DateTime? responseTimeUtc,
            DateTime? requestTimeUtc,
            CacheStoreBody body,
            HttpHeaders lookupRequestHeaders,
            CancellationToken cancellationToken)
        {
            // Detach from the response completion callback (QueueMutationAsync starts this mutation
            // inline on the caller's thread) onto the thread pool before snapshotting the body.
            // Task.Yield would resume on the caller's SynchronizationContext, and a foreground lookup
            // of this key waits on this task (#245).
            await new ThreadPoolHop();

            try
            {
                // Checked inside the try so the pooled body is returned on cancel-before-start too.
                if (cancellationToken.IsCancellationRequested)
                    return;

                // Runs after every invalidation of this key queued before it (#491).
                if (requestTimeUtc.HasValue && PrecedesInvalidation(baseKey, requestTimeUtc.Value))
                    return;

                var statusCodeForStorage = (HttpStatusCode)statusCode;
                if (!ShouldConsiderForStorage(requestMethod, statusCodeForStorage))
                    return;

                var prepared = PrepareEntryForStorage(
                    requestUri,
                    requestHeaders,
                    statusCodeForStorage,
                    responseHeaders,
                    body.ToEntryBody(),
                    trailers,
                    responseTimeUtc,
                    requestTimeUtc,
                    requestUri,
                    baseKey,
                    lookupRequestHeaders);
                if (prepared.Entry == null)
                    return;

                await StorePreparedEntryAsync(baseKey, prepared, body.IsTooLargeForStorage, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                body.Dispose();
            }
        }

        private async Task StorePreparedEntryAsync(
            string baseKey,
            PreparedCacheEntry prepared,
            bool removeSupersededOnly,
            CancellationToken cancellationToken)
        {
            try
            {
                if (removeSupersededOnly)
                    await RemoveSupersededEntriesCoreAsync(baseKey, prepared, cancellationToken).ConfigureAwait(false);
                else
                    await StorePreparedEntryCoreAsync(baseKey, prepared, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested || _backgroundWorkToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Store failed", ex);
            }
        }

        // RFC 9111 section 4.3.4: the 304 freshens the stored response it validated, and only that one (#477). The
        // merge is skipped when the entry under existingStorageKey is no longer the looked-up one (replaced by a newer
        // response, invalidated or removed meanwhile): a late 304 never overwrites a newer stored entry.
        private Task ReplaceStoredEntryAsync(
            string baseKey,
            PreparedCacheEntry prepared,
            string existingStorageKey,
            CacheEntry existingEntry,
            CancellationToken cancellationToken)
        {
            return QueueMutationAsync(
                baseKey,
                static (owner, key, token, state) =>
                {
                    var replacementState = (ReplacementState)state;
                    return owner.ReplaceStoredEntryIfCurrentCoreAsync(
                        key,
                        replacementState.Prepared,
                        replacementState.ExistingStorageKey,
                        replacementState.ExistingEntry,
                        token);
                },
                cancellationToken,
                new ReplacementState(prepared, existingStorageKey, existingEntry));
        }

        // Every removal of a looked-up entry runs through the base key's mutation queue and only while the stored
        // entry is still the looked-up one (#477): a newer entry stored since the lookup is kept.
        private Task RemoveStoredEntryAsync(
            string baseKey,
            string storageKey,
            CacheEntry expectedEntry,
            CancellationToken cancellationToken)
        {
            return QueueMutationAsync(
                baseKey,
                static (owner, key, token, state) =>
                {
                    var removalState = (RemovalState)state;
                    return owner.RemoveStoredEntryIfCurrentCoreAsync(
                        key,
                        removalState.StorageKey,
                        removalState.ExpectedEntry,
                        token);
                },
                cancellationToken,
                new RemovalState(storageKey, expectedEntry));
        }

        private async Task StorePreparedEntryCoreAsync(
            string baseKey,
            PreparedCacheEntry prepared,
            CancellationToken cancellationToken)
        {
            // Before the admission check, so the bound counts the variants stored before a restart (#470).
            var shared = CreateSharedRecord();
            var recordSynced = await EnsureVariantRecordLoadedAsync(baseKey, shared, cancellationToken).ConfigureAwait(false);
            if (!ShouldStoreVariant(baseKey, prepared.Signature, prepared.Entry.Key))
                return;

            await _policy.Storage
                .SetAsync(prepared.Entry.Key, prepared.Entry, cancellationToken)
                .ConfigureAwait(false);
            shared?.MarkStored(baseKey, prepared);
            var evictedVariant = RegisterStoredVariant(
                baseKey, prepared.Signature, prepared.Entry.Key, recordSynced, out var recreated);
            if (evictedVariant != null)
                await RemoveEvictedVariantAsync(evictedVariant, shared).ConfigureAwait(false);

            var supersededRemoved = await RemoveSupersededVariantsAsync(baseKey, prepared.Signature, shared).ConfigureAwait(false);

            // Rewritten on every Vary store, not only when the list changes, so an LRU store keeps the record at
            // least as recent as the variant it lists. A re-created bucket (#1387) replaces the record too: the
            // variants the old record lists are queued for removal.
            if (shared != null)
            {
                if ((prepared.Signature.Length != 0 || evictedVariant != null || supersededRemoved)
                    && !await ReplaceSharedRecordAsync(baseKey, shared).ConfigureAwait(false)
                    && prepared.Signature.Length != 0
                    // Another interceptor over this storage could not find the variant to invalidate it (RFC 9111
                    // section 4.4), so it is not kept.
                    && await TryRemoveSharedVariantAsync(prepared.Entry.Key, shared).ConfigureAwait(false))
                {
                    UnregisterStoredVariant(baseKey, prepared.Entry.Key);
                }

                return;
            }

            if (recordSynced && (prepared.Signature.Length != 0 || evictedVariant != null || recreated || supersededRemoved))
                await WriteVariantRecordAsync(baseKey).ConfigureAwait(false);
        }

        // StorePreparedEntryCoreAsync without the entry (#1725): prepared carries only the key and the signature.
        private async Task RemoveSupersededEntriesCoreAsync(
            string baseKey,
            PreparedCacheEntry prepared,
            CancellationToken cancellationToken)
        {
            var shared = CreateSharedRecord();
            var recordSynced = await EnsureVariantRecordLoadedAsync(baseKey, shared, cancellationToken).ConfigureAwait(false);
            if (!ShouldStoreVariant(baseKey, prepared.Signature, prepared.Entry.Key))
                return;

            await _policy.Storage.RemoveAsync(prepared.Entry.Key, cancellationToken).ConfigureAwait(false);
            shared?.MarkRemoved(prepared.Entry.Key);
            UnregisterStoredVariant(baseKey, prepared.Entry.Key);
            var supersededRemoved = await RemoveSupersededVariantsAsync(baseKey, prepared.Signature, shared).ConfigureAwait(false);
            if (prepared.Signature.Length != 0 || supersededRemoved)
                await UpdateVariantRecordAsync(baseKey, shared, recordSynced).ConfigureAwait(false);
        }

        // RFC 9111 section 4.1 (#479): a response stored with one Vary signature supersedes the stored responses of
        // every other signature for its target (the origin changed what it varies on). Runs inside the base key's
        // mutation. Each entry leaves storage before the index, so a failed removal keeps it tracked (and reachable
        // by unsafe-method invalidation); the lookup then still prefers the most recent response. Like the variant
        // record write, only interceptor disposal cancels it, so a caller's cancellation after SetAsync never leaves
        // the record behind the index.
        private async Task<bool> RemoveSupersededVariantsAsync(string baseKey, string signature, SharedVariantRecord shared)
        {
            var superseded = GetOtherSignatureStorageKeys(baseKey, signature);
            if (superseded == null)
                return false;

            var removed = false;
            for (int i = 0; i < superseded.Length; i++)
            {
                try
                {
                    await _policy.Storage.RemoveAsync(superseded[i], _backgroundWorkToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, _backgroundWorkToken))
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Removal of a superseded variant failed", ex);
                    continue;
                }

                shared?.MarkRemoved(superseded[i]);
                UnregisterStoredVariant(baseKey, superseded[i]);
                removed = true;
            }

            return removed;
        }

        // The evicted variant has already left the index. A skipped storage removal would leave it
        // reachable by its signature but invisible to unsafe-method invalidation (RFC 9111 section 4.4),
        // so the caller's token (the request token on the 304 merge path) must not cancel it after
        // SetAsync. Only interceptor disposal does.
        private Task RemoveEvictedVariantAsync(string evictedVariant, SharedVariantRecord shared)
        {
            return shared != null
                ? TryRemoveSharedVariantAsync(evictedVariant, shared)
                : _policy.Storage.RemoveAsync(evictedVariant, _backgroundWorkToken);
        }

        private async Task ReplaceStoredEntryIfCurrentCoreAsync(
            string baseKey,
            PreparedCacheEntry prepared,
            string existingStorageKey,
            CacheEntry existingEntry,
            CancellationToken cancellationToken)
        {
            var current = await ReadMetadataAsync(existingStorageKey, cancellationToken).ConfigureAwait(false);
            if (!IsSameStoredEntry(current, existingEntry))
                return;

            // Merging would give the invalidated entry a new CachedAtUtc, and lookups would use it again (#498).
            if (IsInvalidatedInAllPartitions(baseKey, current))
            {
                await RemoveStoredEntryCoreAsync(baseKey, existingStorageKey, cancellationToken).ConfigureAwait(false);
                return;
            }

            await StorePreparedEntryCoreAsync(baseKey, prepared, cancellationToken).ConfigureAwait(false);

            if (!string.Equals(existingStorageKey, prepared.Entry.Key, StringComparison.Ordinal))
                await RemoveStoredEntryCoreAsync(baseKey, existingStorageKey, cancellationToken).ConfigureAwait(false);
        }

        private async Task RemoveStoredEntryIfCurrentCoreAsync(
            string baseKey,
            string storageKey,
            CacheEntry expectedEntry,
            CancellationToken cancellationToken)
        {
            // A missing entry is still unregistered (and its record updated); only a different entry is kept.
            var current = await ReadMetadataAsync(storageKey, cancellationToken).ConfigureAwait(false);
            if (current != null && !IsSameStoredEntry(current, expectedEntry))
                return;

            await RemoveStoredEntryCoreAsync(baseKey, storageKey, cancellationToken).ConfigureAwait(false);
        }

        // Storages may return copies (ICacheStorage ownership rule), so identity is by value: a later store of the same
        // key gets a new CachedAtUtc, and the validators and body length catch a store within the same clock tick.
        private static bool IsSameStoredEntry(CacheEntry current, CacheEntry expected)
        {
            return current != null
                   && expected != null
                   && current.CachedAtUtc == expected.CachedAtUtc
                   && current.ExpiresAtUtc == expected.ExpiresAtUtc
                   && string.Equals(current.ETag, expected.ETag, StringComparison.Ordinal)
                   && string.Equals(current.LastModified, expected.LastModified, StringComparison.Ordinal)
                   && current.BodyLength == expected.BodyLength;
        }

        private async Task RemoveStoredEntryCoreAsync(
            string baseKey,
            string storageKey,
            CancellationToken cancellationToken)
        {
            var shared = CreateSharedRecord();
            var recordSynced = await EnsureVariantRecordLoadedAsync(baseKey, shared, cancellationToken).ConfigureAwait(false);
            await _policy.Storage.RemoveAsync(storageKey, cancellationToken).ConfigureAwait(false);
            shared?.MarkRemoved(storageKey);
            UnregisterStoredVariant(baseKey, storageKey);
            if (!string.Equals(storageKey, BuildStorageKey(baseKey, string.Empty), StringComparison.Ordinal))
                await UpdateVariantRecordAsync(baseKey, shared, recordSynced).ConfigureAwait(false);
        }

        // Caller cancellation propagates; every other storage fault is best-effort on the foreground path (#462).
        // One filtered clause instead of a rethrowing OperationCanceledException clause before a catch-all (#320).
        private static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken)
        {
            return exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
        }

        // An invalidated entry, or a stale one that cannot be revalidated, is dropped before the request goes to the
        // network. Storage is best-effort on the foreground path (#462): a failed removal is logged and the entry stays
        // indexed, so unsafe-method invalidation still reaches it and the network response's store replaces it.
        // Queued like every other removal and skipped when a newer entry replaced the looked-up one (#477).
        private async Task RemoveUnusableEntryBestEffortAsync(
            string baseKey,
            CacheLookupResult lookup,
            CancellationToken cancellationToken)
        {
            try
            {
                await RemoveStoredEntryAsync(baseKey, lookup.StorageKey, lookup.Entry, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Removal of an unusable entry failed", ex);
            }
        }

        private async Task InvalidateBaseKeyCoreAsync(string baseKey, bool reportFailures, CancellationToken cancellationToken)
        {
            ExceptionDispatchInfo failure = null;
            var keys = new HashSet<string>(StringComparer.Ordinal)
            {
                BuildStorageKey(baseKey, string.Empty)
            };

            foreach (var key in TakeStorageKeys(baseKey))
                keys.Add(key);

            if (_metadataStorage != null)
            {
                failure = await InvalidateSharedVariantsAsync(baseKey, keys, cancellationToken).ConfigureAwait(false);
                if (reportFailures)
                    failure?.Throw();
                return;
            }

            // The persisted record lists the variants a fresh or partial index does not know (#470). Read even
            // when the bucket is synced: it is the authority after a restart, and invalidation is rare.
            var recordKey = BuildVariantRecordKey(baseKey);
            bool removeRecord;
            try
            {
                var record = await _policy.Storage.GetAsync(recordKey, cancellationToken).ConfigureAwait(false);
                removeRecord = record != null;
                var recorded = ParseVariantRecord(record);
                if (recorded != null)
                {
                    for (int i = 0; i < recorded.Count; i++)
                        keys.Add(BuildStorageKey(baseKey, recorded[i].VaryKey));
                }
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                // The record may still exist; removing it is all that is left to do.
                TurboDiagnostics.Log("[TurboHTTP][Cache] Variant record read failed", ex);
                removeRecord = true;
                failure = ExceptionDispatchInfo.Capture(ex);
            }

            var removals = new List<string>(keys);
            // Last, so a run cut short by cancellation leaves the record for the next invalidation.
            if (removeRecord)
                removals.Add(recordKey);

            var removalFailure = await RemoveInvalidatedKeysAsync(removals, cancellationToken).ConfigureAwait(false);
            if (reportFailures)
                (failure ?? removalFailure)?.Throw();
        }

        // Every key is attempted: one failed removal must not leave the remaining variants stored (#462). Returns the
        // first failure, or null.
        private async Task<ExceptionDispatchInfo> RemoveInvalidatedKeysAsync(
            IEnumerable<string> storageKeys,
            CancellationToken cancellationToken)
        {
            ExceptionDispatchInfo failure = null;
            foreach (var key in storageKeys)
            {
                try
                {
                    await _policy.Storage.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Invalidation removal failed", ex);
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                }
            }

            return failure;
        }

        private Task QueueMutationAsync(
            string baseKey,
            Func<CacheInterceptor, string, CancellationToken, object, Task> mutation,
            CancellationToken cancellationToken,
            object state = null)
        {
            if (string.IsNullOrEmpty(baseKey))
                throw new ArgumentException("Base key cannot be null or empty.", nameof(baseKey));
            if (mutation == null)
                throw new ArgumentNullException(nameof(mutation));

            // #493: the slot is reserved under the lock, but the mutation (and so any ICacheStorage call) starts only
            // once the lock is released: RunQueuedMutationAsync first awaits startGate, which is completed below. The
            // gate's continuation runs inline, so the mutation still starts on this thread, just outside the lock.
            var startGate = new TaskCompletionSource<object>();
            Task queuedTask;
            lock (_pendingMutationLock)
            {
                if (!_pendingMutations.TryGetValue(baseKey, out var previousTask))
                    previousTask = _pendingClear;
                queuedTask = RunQueuedMutationAsync(baseKey, startGate.Task, previousTask, mutation, state, cancellationToken);
                _pendingMutations[baseKey] = queuedTask;
            }

            startGate.SetResult(null);

            _ = queuedTask.ContinueWith(
                static (task, mutationState) =>
                {
                    var pendingState = (PendingMutationState)mutationState;
                    pendingState.Owner.ClearPendingMutation(pendingState.BaseKey, task);
                },
                new PendingMutationState(this, baseKey),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return queuedTask;
        }

        private async Task AwaitPendingMutationAsync(string baseKey, CancellationToken cancellationToken)
        {
            Task pendingTask;
            lock (_pendingMutationLock)
            {
                if (!_pendingMutations.TryGetValue(baseKey, out pendingTask))
                    pendingTask = _pendingClear;
            }

            if (pendingTask == null)
                return;

            await WaitForCompletionAsync(pendingTask, cancellationToken).ConfigureAwait(false);
            await AwaitIgnoringFaultAsync(pendingTask).ConfigureAwait(false);
        }

        // Completes when task completes (whatever its outcome, which the caller observes) or throws when
        // cancellationToken is cancelled first; task itself keeps running.
        private static async Task WaitForCompletionAsync(Task task, CancellationToken cancellationToken)
        {
            if (task.IsCompleted || !cancellationToken.CanBeCanceled)
            {
                await AwaitIgnoringFaultAsync(task).ConfigureAwait(false);
                return;
            }

            var cancellationTask = new TaskCompletionSource<object>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(
                       static state => ((TaskCompletionSource<object>)state).TrySetCanceled(),
                       cancellationTask))
            {
                var completedTask = await Task.WhenAny(task, cancellationTask.Task).ConfigureAwait(false);
                if (!ReferenceEquals(completedTask, task))
                    await cancellationTask.Task.ConfigureAwait(false);
            }
        }

        private static async Task AwaitIgnoringFaultAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // Background cache mutations are best-effort. Reads should wait for
                // sequencing but must not fail just because a prior store/remove faulted.
            }
        }

        private async Task RunQueuedMutationAsync(
            string baseKey,
            Task startGate,
            Task previousTask,
            Func<CacheInterceptor, string, CancellationToken, object, Task> mutation,
            object state,
            CancellationToken cancellationToken)
        {
            // Returns to QueueMutationAsync (still under _pendingMutationLock) here; resumes after the lock is released.
            await startGate.ConfigureAwait(false);

            if (previousTask != null)
            {
                try
                {
                    await previousTask.ConfigureAwait(false);
                }
                catch
                {
                    // Later mutations must still run so the queue cannot stall on a prior failure.
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                // The mutation never runs, so release what its state owns (the pooled store body, #71).
                (state as IDisposable)?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }

            var pinned = PinMutatingBaseKey(baseKey);
            try
            {
                await mutation(this, baseKey, cancellationToken, state).ConfigureAwait(false);
            }
            finally
            {
                DropEmptyVariantBucket(baseKey);
                if (pinned)
                    UnpinMutatingBaseKey(baseKey);
            }
        }

        private void ClearPendingMutation(string baseKey, Task completedTask)
        {
            lock (_pendingMutationLock)
            {
                if (_pendingMutations.TryGetValue(baseKey, out var currentTask)
                    && ReferenceEquals(currentTask, completedTask))
                {
                    _pendingMutations.Remove(baseKey);
                }
            }
        }

        // Takes ownership of a background task (#490): it is counted until it completes, dispose waits for the count to
        // reach zero before it disposes owned storage, and its fault is logged under operation (null: the foreground
        // caller observes and logs it).
        private void QueueBackgroundWork(Task task, string operation)
        {
            if (task.IsCompleted)
            {
                LogBackgroundFault(task, operation);
                return;
            }

            lock (_backgroundWorkLock)
            {
                _backgroundWorkCount++;
            }

            _ = task.ContinueWith(
                static (t, state) =>
                {
                    var workState = (BackgroundWorkState)state;
                    workState.Owner.EndBackgroundWork(t, workState.Operation);
                },
                new BackgroundWorkState(this, operation),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void EndBackgroundWork(Task task, string operation)
        {
            LogBackgroundFault(task, operation);

            TaskCompletionSource<object> drained = null;
            lock (_backgroundWorkLock)
            {
                _backgroundWorkCount--;
                if (_backgroundWorkCount == 0)
                    drained = _backgroundWorkDrained;
            }

            drained?.TrySetResult(null);
        }

        private static void LogBackgroundFault(Task task, string operation)
        {
            if (operation == null || !task.IsFaulted)
                return;

            var ex = task.Exception?.GetBaseException();
            if (ex != null)
                TurboDiagnostics.Log("[TurboHTTP][Cache] Background " + operation + " failed", ex);
        }

        internal long MaxCacheableResponseBodyBytes => _policy.MaxCacheableResponseBodyBytes;

        internal long MaxStorageBodyBytes => _maxStorageBodyBytes;

        /// <summary>Background token; stays cancelled (not throwing) after <see cref="Dispose"/>. For tests.</summary>
        internal CancellationToken BackgroundWorkToken => _backgroundWorkToken;

        /// <summary>Global bound on concurrent stale-while-revalidate background revalidations.</summary>
        internal const int DefaultMaxBackgroundRevalidations = 8;

        /// <summary>Test seam: the global background-revalidation bound. Set before the first request.</summary>
        internal int MaxBackgroundRevalidations
        {
            get
            {
                lock (_backgroundRevalidationLock)
                {
                    return _maxBackgroundRevalidations;
                }
            }
            set
            {
                if (value < 1)
                    throw new ArgumentOutOfRangeException(nameof(value));
                lock (_backgroundRevalidationLock)
                {
                    _maxBackgroundRevalidations = value;
                }
            }
        }

        internal int BackgroundRevalidationCount
        {
            get
            {
                lock (_backgroundRevalidationLock)
                {
                    return _backgroundRevalidations.Count;
                }
            }
        }

        internal int BackgroundWorkCount
        {
            get
            {
                lock (_backgroundWorkLock)
                {
                    return _backgroundWorkCount;
                }
            }
        }

        /// <summary>Test seam: how long dispose waits for background work before it disposes owned storage.</summary>
        internal TimeSpan DisposeDrainTimeout
        {
            get => TimeSpan.FromTicks(Interlocked.Read(ref _disposeDrainTimeoutTicks));
            set => Interlocked.Exchange(ref _disposeDrainTimeoutTicks, value.Ticks);
        }

        /// <summary>Test seam (#493): true when the calling thread holds one of the interceptor's locks.</summary>
        internal bool IsHoldingInterceptorLock =>
            Monitor.IsEntered(_pendingMutationLock)
            || Monitor.IsEntered(_indexLock)
            || Monitor.IsEntered(_backgroundRevalidationLock)
            || Monitor.IsEntered(_backgroundWorkLock)
            || Monitor.IsEntered(_invalidationLock);

        internal int PendingMutationCount
        {
            get
            {
                lock (_pendingMutationLock)
                {
                    return _pendingMutations.Count + (_pendingClear != null ? 1 : 0);
                }
            }
        }

        internal Func<long?, IStreamingCacheAccumulator> StreamingAccumulatorFactory
        {
            get => _streamingAccumulatorFactory;
            set => _streamingAccumulatorFactory = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>Test seam: the clock used for freshness, age and the Date appended to stored responses.</summary>
        internal Func<DateTime> UtcNowProvider
        {
            get => _utcNow;
            set => _utcNow = value ?? throw new ArgumentNullException(nameof(value));
        }

        internal DateTime GetUtcNow()
        {
            return _utcNow();
        }

        /// <summary>Test seam: the monotonic clock, in <see cref="Stopwatch"/> ticks, that ages stored entries.</summary>
        internal Func<long> MonotonicTimestampProvider
        {
            get => _monotonicTimestamp;
            set => _monotonicTimestamp = value ?? throw new ArgumentNullException(nameof(value));
        }

        // RFC 9111 section 4.2.3 (#471): "now" for the age and freshness of entry. resident_time = now - response_time,
        // and for an entry this process built the elapsed time is also measured on the monotonic clock from its anchor;
        // the later of the two "now"s is used. Moving the wall clock back therefore neither extends freshness nor lowers
        // Age, and a monotonic clock that stops while the device is suspended (it does on some platforms) does not either,
        // because wall time still ages the entry. An entry without an anchor (rebuilt by a custom or persistent storage)
        // ages by the wall clock alone. Date/Expires arithmetic stays on the wall clock (ResolveExpiry).
        private DateTime GetEntryNowUtc(CacheEntry entry)
        {
            var wallNowUtc = _utcNow();
            if (!entry.HasMonotonicAnchor)
                return wallNowUtc;

            var elapsedTimestamp = _monotonicTimestamp() - entry.MonotonicAnchorTimestamp;
            var elapsed = TimeSpan.Zero;
            if (elapsedTimestamp > 0)
            {
                var elapsedTicks = elapsedTimestamp * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency);
                elapsed = elapsedTicks >= TimeSpan.MaxValue.Ticks ? TimeSpan.MaxValue : TimeSpan.FromTicks((long)elapsedTicks);
            }

            var monotonicNowUtc = CacheDeltaSeconds.AddClamped(entry.MonotonicAnchorUtc, elapsed);
            return monotonicNowUtc > wallNowUtc ? monotonicNowUtc : wallNowUtc;
        }

        /// <param name="bodyLength">The announced length, already checked against the storage limit, or null.</param>
        internal IStreamingCacheAccumulator CreateStreamingAccumulator(long? bodyLength)
        {
            return _streamingAccumulatorFactory(bodyLength);
        }

        internal static bool ShouldConsiderForStorage(HttpMethod requestMethod, int statusCode)
        {
            return statusCode > 0 && ShouldConsiderForStorage(requestMethod, (HttpStatusCode)statusCode);
        }
    }
}
