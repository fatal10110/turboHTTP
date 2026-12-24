using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Cache
{
    public sealed partial class CacheInterceptor
    {
        internal static bool TryResolveVary(HttpHeaders headers, out string[] varyHeaders, out bool wildcard)
        {
            wildcard = false;
            HashSet<string> set = null;
            var values = headers.GetFieldValues("Vary");

            for (int i = 0; i < values.Count; i++)
            {
                var line = values[i];
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                var parts = line.Split(',');
                for (int j = 0; j < parts.Length; j++)
                {
                    var token = parts[j].Trim();
                    if (token.Length == 0)
                        continue;

                    if (token == "*")
                    {
                        wildcard = true;
                        varyHeaders = Array.Empty<string>();
                        return true;
                    }

                    var normalizedToken = token.ToLowerInvariant();
                    set ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (set.Add(normalizedToken) && set.Count > MaxVaryHeaders)
                    {
                        varyHeaders = Array.Empty<string>();
                        return false;
                    }
                }
            }

            if (set == null)
            {
                varyHeaders = Array.Empty<string>();
                return true;
            }

            varyHeaders = new string[set.Count];
            set.CopyTo(varyHeaders);
            Array.Sort(varyHeaders, StringComparer.Ordinal);
            return true;
        }

        /// <summary>
        /// True when the lookup-time and the effective request carry the same values for every header the response
        /// nominates in Vary (RFC 9111 section 4.1; #495). <paramref name="varyHeaders"/> are lower-case names.
        /// </summary>
        /// <remarks>
        /// One normalization (RFC 9111 section 4.1 allows semantics-preserving ones): when the lookup request has no
        /// Accept-Encoding, any content coding is acceptable to it (RFC 9110 section 12.5.3), so an identity response
        /// (no Content-Encoding, e.g. decoded by a DecompressionInterceptor inside the cache that added
        /// Accept-Encoding) satisfies it whatever Accept-Encoding the effective request carried.
        /// </remarks>
        private static bool VaryNominatedHeadersMatch(
            HttpHeaders lookupHeaders,
            HttpHeaders effectiveHeaders,
            IReadOnlyList<string> varyHeaders,
            HttpHeaders responseHeaders)
        {
            if (varyHeaders == null || varyHeaders.Count == 0)
                return true;

            for (int i = 0; i < varyHeaders.Count; i++)
            {
                var name = varyHeaders[i];
                if (string.Equals(name, "accept-encoding", StringComparison.Ordinal) &&
                    !lookupHeaders.Contains("Accept-Encoding") &&
                    !responseHeaders.Contains("Content-Encoding"))
                {
                    continue;
                }

                var lookupValues = lookupHeaders.GetValues(name);
                var effectiveValues = effectiveHeaders.GetValues(name);
                if (lookupValues.Count != effectiveValues.Count)
                    return false;

                for (int j = 0; j < lookupValues.Count; j++)
                {
                    if (!string.Equals(lookupValues[j], effectiveValues[j], StringComparison.Ordinal))
                        return false;
                }
            }

            return true;
        }

        // Vary key: "name=<hash>;" per nominated header in signature order, "name=~;" when the request lacks it. Request
        // header values (API keys, tokens, cookies) never reach ICacheStorage keys, CacheEntry.VaryKey or persisted
        // variant records verbatim, only as a truncated SHA-256 of all the header's values (#465). The part always ends
        // with ';', so it never equals the unvaried "~" or the variant record token (#470).
        internal static string BuildVaryKey(HttpHeaders requestHeaders, IReadOnlyList<string> varyHeaders)
        {
            if (varyHeaders == null || varyHeaders.Count == 0)
                return string.Empty;

            var sb = new StringBuilder(varyHeaders.Count * (KeyHashBytes * 2 + 24));
            for (int i = 0; i < varyHeaders.Count; i++)
            {
                var name = varyHeaders[i].ToLowerInvariant();
                var values = requestHeaders.GetValues(name);

                sb.Append(name);
                sb.Append('=');

                if (values.Count == 0)
                    sb.Append(EmptyVaryKeyToken);
                else
                    AppendVaryValuesHash(sb, values);

                sb.Append(';');
            }

            return sb.ToString();
        }

        internal static string BuildSignature(IReadOnlyList<string> varyHeaders)
        {
            if (varyHeaders == null || varyHeaders.Count == 0)
                return string.Empty;

            return string.Join("\n", varyHeaders);
        }

        internal static string[] ParseSignature(string signature)
        {
            if (string.IsNullOrEmpty(signature))
                return Array.Empty<string>();

            return signature.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        // Unpartitioned: "METHOD uri". Partitioned (#466): "p:<hash> METHOD uri", the partition id hashed like a Vary
        // value so storage keys hold no user identity. A method token never starts with "p:" and a normalized URI has
        // no space, so the partitions never share a key and the prefix is unambiguous.
        private static string BuildBaseKey(HttpMethod method, Uri uri, string partitionToken = null)
        {
            var target = method.ToUpperString() + " " + NormalizeUri(uri);
            return partitionToken == null ? target : string.Concat(PartitionKeyPrefix, partitionToken, " ", target);
        }

        // Timeline events carry the base key with query values redacted and never the storage key, even though its
        // Vary part holds only hashes (#465, #478), nor the partition token (#466).
        // BuildBaseKey has no user-info, so this only redacts query values (no allocation without a query).
        private static string BuildEventKey(string baseKey)
        {
            if (baseKey.StartsWith(PartitionKeyPrefix, StringComparison.Ordinal))
            {
                var separator = baseKey.IndexOf(' ');
                if (separator >= 0)
                    baseKey = baseKey.Substring(separator + 1);
            }

            return UrlRedaction.RedactUrl(baseKey);
        }

        // The request's cache partition (CachePolicy.PartitionKeyProvider, #466) as a hash token, or null for the shared
        // partition (no provider, or it returned null or empty). Exceptions from the provider reach the caller.
        private string ResolvePartitionToken(UHttpRequest request)
        {
            var provider = _policy.PartitionKeyProvider;
            if (provider == null)
                return null;

            var partition = provider(request);
            if (string.IsNullOrEmpty(partition))
                return null;

            var sb = new StringBuilder(KeyHashBytes * 2);
            AppendStringHash(sb, partition);
            return sb.ToString();
        }

        private static string BuildStorageKey(string baseKey, string varyKey)
        {
            return baseKey + "|" + (string.IsNullOrEmpty(varyKey) ? EmptyVaryKeyToken : varyKey);
        }

        // Index cap when the storage's entry limit is unknown (custom ICacheStorage).
        internal const int DefaultVariantIndexCapacity = 4096;

        /// <summary>Number of base keys in the variant index. For tests.</summary>
        internal int VariantIndexCount
        {
            get
            {
                lock (_indexLock)
                {
                    return _variantIndex.Count;
                }
            }
        }

        // Vary variants kept per base key (#469). A header that varies per request (Vary: X-Request-Id)
        // would otherwise add one storage key per response; the least recently stored variant is evicted.
        internal const int DefaultMaxVariantsPerBaseKey = 32;

        /// <summary>Vary variants kept per base key. Test hook: set before the first request.</summary>
        internal int MaxVariantsPerBaseKey
        {
            get
            {
                lock (_indexLock)
                {
                    return _maxVariantsPerBaseKey;
                }
            }
            set
            {
                if (value <= 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Must be greater than 0.");

                lock (_indexLock)
                {
                    _maxVariantsPerBaseKey = value;
                }
            }
        }

        /// <summary>Number of Vary variants registered for a request target. For tests.</summary>
        internal int GetVariantCount(HttpMethod method, Uri uri)
        {
            var baseKey = BuildBaseKey(method, uri);
            lock (_indexLock)
            {
                return _variantIndex.TryGetValue(baseKey, out var bucket) ? bucket.VariedKeyOrder.Count : 0;
            }
        }

        /// <summary>
        /// Variant index bound. Test hook: set before the first request. Like an explicit
        /// <see cref="CachePolicy.VariantIndexCapacity"/>, an eviction then also removes the bucket's variants from storage.
        /// </summary>
        internal int VariantIndexCapacity
        {
            get
            {
                lock (_indexLock)
                {
                    return _variantIndexCapacity;
                }
            }
            set
            {
                if (value <= 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Must be greater than 0.");

                lock (_indexLock)
                {
                    _variantIndexCapacity = value;
                    _variantEvictionIndexOnly = false;
                }
            }
        }

        /// <summary>True when an evicted bucket leaves the index only (#1593). For tests.</summary>
        internal bool VariantEvictionIndexOnly
        {
            get
            {
                lock (_indexLock)
                {
                    return _variantEvictionIndexOnly;
                }
            }
        }

        /// <summary>
        /// Test hook, before the first request: a smaller automatic bound, with the eviction mode the automatic
        /// <see cref="CachePolicy.VariantIndexCapacity"/> resolves for this storage (index-only unless it is a
        /// <see cref="MemoryCacheStorage"/>).
        /// </summary>
        internal void SetAutomaticVariantIndexCapacity(int capacity)
        {
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Must be greater than 0.");

            lock (_indexLock)
            {
                _variantIndexCapacity = capacity;
                _variantEvictionIndexOnly = !(_policy.Storage is MemoryCacheStorage);
            }
        }

        // Called by RunQueuedMutationAsync around every mutation. With index-only eviction a running mutation's bucket is
        // never the victim: nothing removes its variants from storage, so a bucket dropped between the record load and
        // the record write would make that write list the new bucket only and hide the older variants (#1387, #1593).
        private bool PinMutatingBaseKey(string baseKey)
        {
            lock (_indexLock)
            {
                if (!_variantEvictionIndexOnly)
                    return false;

                // Mutations of one base key are serialized, so at most one of them is running.
                _mutatingBaseKeys.Add(baseKey);
                return true;
            }
        }

        private void UnpinMutatingBaseKey(string baseKey)
        {
            lock (_indexLock)
            {
                _mutatingBaseKeys.Remove(baseKey);
            }
        }

        // consultRecord is true when the bucket does not mirror the persisted variant record (no bucket yet, e.g.
        // after a restart, or its record read failed), so the lookup must read the record too (#470).
        // Ordinal order. The array is the bucket's own, replaced but never changed: callers must not write to it (#468).
        internal string[] GetSignatureSnapshot(string baseKey, out bool consultRecord)
        {
            lock (_indexLock)
            {
                if (!_variantIndex.TryGetValue(baseKey, out var bucket))
                {
                    consultRecord = true;
                    return Array.Empty<string>();
                }

                consultRecord = !bucket.RecordSynced;
                if (bucket.Signatures.Length == 0)
                    return Array.Empty<string>();

                TouchVariantBucketUnsafe(bucket);
                return bucket.Signatures;
            }
        }

        // The registered storage keys of baseKey whose Vary signature differs from signature, or null (#479).
        private string[] GetOtherSignatureStorageKeys(string baseKey, string signature)
        {
            signature ??= string.Empty;
            lock (_indexLock)
            {
                if (!_variantIndex.TryGetValue(baseKey, out var bucket))
                    return null;
                // signature itself is not registered when its response was too large to store (#1725).
                if (bucket.Signatures.Length == 1 && string.Equals(bucket.Signatures[0], signature, StringComparison.Ordinal))
                    return null;

                List<string> keys = null;
                foreach (var pair in bucket.SignatureByStorageKey)
                {
                    if (!string.Equals(pair.Value, signature, StringComparison.Ordinal))
                        (keys ??= new List<string>()).Add(pair.Key);
                }

                return keys?.ToArray();
            }
        }

        // Admission check before a store (#469): a new Vary variant is refused once its full bucket has
        // already evicted _maxVariantsPerBaseKey variants, so a per-request Vary value stops churning
        // storage. Existing variants (a refresh or a 304 merge) and unvaried entries are always stored.
        // Mutations of one base key are serialized, so the bucket cannot fill between this check and
        // RegisterStoredVariant.
        private bool ShouldStoreVariant(string baseKey, string signature, string storageKey)
        {
            if (string.IsNullOrEmpty(signature))
                return true;

            lock (_indexLock)
            {
                return !_variantIndex.TryGetValue(baseKey, out var bucket)
                       || bucket.StorageKeys.ContainsKey(storageKey)
                       || bucket.VariedKeyOrder.Count < _maxVariantsPerBaseKey
                       || bucket.VariantEvictions < _maxVariantsPerBaseKey;
            }
        }

        // Returns the storage key of a Vary variant evicted to keep the per-base-key bound, or null.
        // The caller is the running mutation of baseKey and removes it from storage itself, so the
        // removal is serialized with later mutations of the same key.
        // recreated is true when no bucket exists: the record read failed (recordSynced false), or a concurrent
        // mutation of another base key evicted the bucket after EnsureVariantRecordLoadedAsync (#1387). That eviction
        // queued the storage removal of every Vary variant the old bucket listed behind this mutation, and the
        // removal keeps the record while a bucket exists, so once it runs storage holds what the new bucket lists.
        // With recordSynced the new bucket mirrors the record and the caller rewrites it; left unsynced, the record
        // would never list the variant just stored, hiding it after a restart (#470).
        // An index-only eviction removes nothing, so it never takes the bucket of a running mutation (PinMutatingBaseKey);
        // there the bucket is re-created only after a lookup unregistered all of its keys, which storage no longer holds.
        private string RegisterStoredVariant(
            string baseKey,
            string signature,
            string storageKey,
            bool recordSynced,
            out bool recreated)
        {
            List<EvictedBucket> evictedBuckets;
            string evictedVariant = null;
            lock (_indexLock)
            {
                recreated = !_variantIndex.ContainsKey(baseKey);
                var bucket = GetOrAddVariantBucketUnsafe(baseKey);
                if (recreated)
                    bucket.RecordSynced = recordSynced;

                SetStorageKeySignatureUnsafe(bucket, storageKey, signature ?? string.Empty);

                // The record misses this variant until the mutation's record write succeeds (its finally clears the
                // mark); a mutation that throws before that write must not leave the bucket looking synced (#1593).
                if (bucket.RecordSynced && !string.IsNullOrEmpty(signature))
                    bucket.RecordStale = true;

                // Each register adds at most one variant, so one eviction keeps the per-key bound. The
                // just-registered variant is the most recent one and never the victim.
                if (bucket.VariedKeyOrder.Count > _maxVariantsPerBaseKey)
                    evictedVariant = EvictOldestVariantUnsafe(bucket);

                // The just-registered bucket is the most recent one and never the victim.
                evictedBuckets = EvictBucketsOverCapacityUnsafe();
            }

            if (evictedBuckets != null)
                QueueEvictedVariantRemovals(evictedBuckets);

            return evictedVariant;
        }

        private VariantBucket GetOrAddVariantBucketUnsafe(string baseKey)
        {
            if (_variantIndex.TryGetValue(baseKey, out var bucket))
            {
                TouchVariantBucketUnsafe(bucket);
                return bucket;
            }

            bucket = new VariantBucket();
            bucket.LruNode = _variantLru.AddLast(baseKey);
            _variantIndex[baseKey] = bucket;
            return bucket;
        }

        private static void SetStorageKeySignatureUnsafe(VariantBucket bucket, string storageKey, string signature)
        {
            var known = bucket.SignatureByStorageKey.TryGetValue(storageKey, out var previousSignature);
            if (!known || !string.Equals(previousSignature, signature, StringComparison.Ordinal))
            {
                if (known)
                    ReleaseSignatureRefUnsafe(bucket, previousSignature);

                bucket.SignatureByStorageKey[storageKey] = signature;
                AddSignatureRefUnsafe(bucket, signature);
            }

            bucket.MissingKeys?.Remove(storageKey);
            // Signature and vary key are empty together: an empty signature is the unvaried key.
            AddStorageKeyUnsafe(bucket, storageKey, varied: signature.Length != 0);
        }

        private static void AddStorageKeyUnsafe(VariantBucket bucket, string storageKey, bool varied)
        {
            if (bucket.StorageKeys.TryGetValue(storageKey, out var node))
            {
                // A re-store makes the variant the most recently stored one.
                if (node != null && !ReferenceEquals(node, bucket.VariedKeyOrder.Last))
                {
                    bucket.VariedKeyOrder.Remove(node);
                    bucket.VariedKeyOrder.AddLast(node);
                }

                return;
            }

            bucket.StorageKeys[storageKey] = varied ? bucket.VariedKeyOrder.AddLast(storageKey) : null;
        }

        private static bool RemoveStorageKeyUnsafe(VariantBucket bucket, string storageKey)
        {
            if (!bucket.StorageKeys.TryGetValue(storageKey, out var node))
                return false;

            bucket.StorageKeys.Remove(storageKey);
            if (node != null)
                bucket.VariedKeyOrder.Remove(node);

            if (bucket.SignatureByStorageKey.TryGetValue(storageKey, out var signature))
            {
                bucket.SignatureByStorageKey.Remove(storageKey);
                ReleaseSignatureRefUnsafe(bucket, signature);
            }

            return true;
        }

        // Drops the least recently stored Vary variant of a bucket and returns its storage key. Like a
        // whole-bucket eviction, it must leave storage too: an untracked Vary entry would be invisible
        // to unsafe-method invalidation (RFC 9111 section 4.4).
        private static string EvictOldestVariantUnsafe(VariantBucket bucket)
        {
            var victim = bucket.VariedKeyOrder.First.Value;
            RemoveStorageKeyUnsafe(bucket, victim);
            bucket.VariantEvictions++;
            return victim;
        }

        private void TouchVariantBucketUnsafe(VariantBucket bucket)
        {
            var node = bucket.LruNode;
            if (node == null || ReferenceEquals(node, _variantLru.Last))
                return;

            _variantLru.Remove(node);
            _variantLru.AddLast(node);
        }

        private void RemoveVariantBucketUnsafe(string baseKey, VariantBucket bucket)
        {
            _variantIndex.Remove(baseKey);
            if (bucket.LruNode != null)
            {
                _variantLru.Remove(bucket.LruNode);
                bucket.LruNode = null;
            }
        }

        // A bucket evicted with variants to remove from storage; the state of its removal mutation.
        private sealed class EvictedBucket
        {
            public readonly string BaseKey;
            public readonly string[] StorageKeys;
            // False for an index-only eviction: the record still lists the variants storage keeps (#1593).
            public readonly bool RemoveRecord;

            public EvictedBucket(string baseKey, string[] storageKeys, bool removeRecord)
            {
                BaseKey = baseKey;
                StorageKeys = storageKeys;
                RemoveRecord = removeRecord;
            }
        }

        // Evicts least recently used buckets while the index is over its bound (each register or record load adds at
        // most one bucket, so normally one). Returns the evictions whose variants must leave storage, or null.
        private List<EvictedBucket> EvictBucketsOverCapacityUnsafe()
        {
            List<EvictedBucket> evicted = null;
            while (_variantIndex.Count > _variantIndexCapacity)
            {
                if (!TryEvictLeastRecentBucketUnsafe(out var baseKey, out var storageKeys))
                    break;

                if (storageKeys != null)
                    (evicted ??= new List<EvictedBucket>()).Add(new EvictedBucket(baseKey, storageKeys, !_variantEvictionIndexOnly));
            }

            return evicted;
        }

        // Drops the least recently used bucket. storageKeys gets the keys to remove from storage: the ones only the
        // index can reach (Vary variants), or null. The no-Vary key is looked up and invalidated without the index, so
        // it stays in storage. An index-only eviction (#1593) skips the buckets of running mutations (false when every
        // bucket is one: the index stays over its bound until a later register) and removes nothing when the record
        // lists the bucket's variants; lookups and invalidation read the record while no bucket exists (#470). A bucket
        // whose record read or last write failed may list variants the record misses, so those still leave storage
        // (RFC 9111 section 4.4), and the record stays for the variants it lists.
        private bool TryEvictLeastRecentBucketUnsafe(out string baseKey, out string[] storageKeys)
        {
            var node = _variantLru.First;
            if (_variantEvictionIndexOnly)
            {
                while (node != null && _mutatingBaseKeys.Contains(node.Value))
                    node = node.Next;
            }

            storageKeys = null;
            if (node == null)
            {
                baseKey = null;
                return false;
            }

            baseKey = node.Value;
            var bucket = _variantIndex[baseKey];
            RemoveVariantBucketUnsafe(baseKey, bucket);
            if (_variantEvictionIndexOnly && bucket.RecordSynced && !bucket.RecordStale)
                return true;

            var unvariedKey = BuildStorageKey(baseKey, string.Empty);
            List<string> varied = null;
            foreach (var key in bucket.StorageKeys.Keys)
            {
                if (string.Equals(key, unvariedKey, StringComparison.Ordinal))
                    continue;

                (varied ??= new List<string>()).Add(key);
            }

            storageKeys = varied?.ToArray();
            return true;
        }

        // A Vary entry the index no longer tracks (and no record lists) would be invisible to unsafe-method
        // invalidation (RFC 9111 section 4.4) and could be served again once its signature is re-registered, so it is
        // removed from storage. Runs as a mutation of its base key, after any in-flight store.
        private void QueueEvictedVariantRemovals(List<EvictedBucket> evictedBuckets)
        {
            for (int i = 0; i < evictedBuckets.Count; i++)
            {
                QueueBackgroundWork(
                    QueueMutationAsync(
                        evictedBuckets[i].BaseKey,
                        static (owner, key, token, state) =>
                        {
                            var evicted = (EvictedBucket)state;
                            return owner.RemoveEvictedVariantsCoreAsync(key, evicted.StorageKeys, evicted.RemoveRecord, token);
                        },
                        _backgroundWorkToken,
                        evictedBuckets[i]),
                    "variant index eviction");
            }
        }

        private async Task RemoveEvictedVariantsCoreAsync(
            string baseKey,
            string[] storageKeys,
            bool removeRecord,
            CancellationToken cancellationToken)
        {
            // QueueMutationAsync starts mutations inline on the queuing thread, here the store that evicted the bucket;
            // detach so that store does not run another key's removals.
            await new ThreadPoolHop();

            // The record may list variants another interceptor stored after this bucket read it, so only the evicted
            // ones leave it. Read before the removals (see ReplaceSharedRecordAsync).
            var shared = removeRecord ? CreateSharedRecord() : null;
            if (shared != null)
                await TryReadSharedRecordAsync(baseKey, shared, cancellationToken).ConfigureAwait(false);

            for (int i = 0; i < storageKeys.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsStorageKeyRegistered(baseKey, storageKeys[i]))
                    continue;

                await _policy.Storage.RemoveAsync(storageKeys[i], cancellationToken).ConfigureAwait(false);
                shared?.MarkRemoved(storageKeys[i]);
            }

            if (shared != null)
            {
                await ReplaceSharedRecordAsync(baseKey, shared).ConfigureAwait(false);
                return;
            }

            // A bucket re-created since the eviction was loaded from the record and owns it now (#470).
            if (removeRecord && !HasVariantBucket(baseKey))
                await _policy.Storage.RemoveAsync(BuildVariantRecordKey(baseKey), cancellationToken).ConfigureAwait(false);
        }

        private bool IsStorageKeyRegistered(string baseKey, string storageKey)
        {
            lock (_indexLock)
            {
                return _variantIndex.TryGetValue(baseKey, out var bucket)
                       && bucket.StorageKeys.ContainsKey(storageKey);
            }
        }

        private bool HasVariantBucket(string baseKey)
        {
            lock (_indexLock)
            {
                return _variantIndex.ContainsKey(baseKey);
            }
        }

        // Persisted variant record (#470). Storage keys of Vary responses hold request header values, so a fresh
        // index (after a restart, or for a bucket the index evicted) cannot derive them. Each base key with Vary
        // variants keeps one record in ICacheStorage that lists them (signature and vary key, least recently stored
        // first), the per-URI list of varying field names RFC 9111 section 4.1 lets a cache keep. Lookup reads it
        // while the index has no synced bucket; every mutation loads it into the bucket first (they are serialized
        // per base key) and rewrites it after changing the bucket's Vary variants; invalidation removes every
        // variant it lists, then the record (RFC 9111 section 4.4).
        //
        // The record has its own key next to the unvaried response ("base|~"), so neither replaces the other.
        // A response's vary part is "~" or ends with ';' (BuildVaryKey), so lookups never build the record key.
        private const string VariantRecordToken = "~variants";
        private const string VariantRecordFormatHeader = "X-TurboHTTP-Variant-Record";
        private const string VariantRecordFormatVersion = "1";

        private readonly struct RecordedVariant
        {
            public RecordedVariant(string signature, string varyKey)
            {
                Signature = signature;
                VaryKey = varyKey;
            }

            public readonly string Signature;
            public readonly string VaryKey;
        }

        internal static string BuildVariantRecordKey(string baseKey)
        {
            return baseKey + "|" + VariantRecordToken;
        }

        /// <summary>True for the storage key of a persisted variant record.</summary>
        internal static bool IsVariantRecordKey(string storageKey)
        {
            return storageKey != null
                   && storageKey.Length > VariantRecordToken.Length
                   && storageKey[storageKey.Length - VariantRecordToken.Length - 1] == '|'
                   && storageKey.EndsWith(VariantRecordToken, StringComparison.Ordinal);
        }

        /// <summary>
        /// Whether <paramref name="entry"/>, stored under <paramref name="storageKey"/>, is a variant record that lists a
        /// response <paramref name="entries"/> holds. Another record does not count as one, whatever the entry says.
        /// </summary>
        internal static bool ListsStoredVariant<TSlot>(
            string storageKey,
            CacheEntry entry,
            Dictionary<string, TSlot> entries)
        {
            if (!IsVariantRecordKey(storageKey))
                return false;

            var recorded = ParseVariantRecord(entry);
            if (recorded == null)
                return false;

            var baseKey = storageKey.Substring(0, storageKey.Length - VariantRecordToken.Length - 1);
            for (int i = 0; i < recorded.Count; i++)
            {
                var variantKey = BuildStorageKey(baseKey, recorded[i].VaryKey);
                if (!IsVariantRecordKey(variantKey) && entries.ContainsKey(variantKey))
                    return true;
            }

            return false;
        }

        private CacheEntry BuildVariantRecord(string baseKey, List<RecordedVariant> variants, string eTag = null)
        {
            var sb = new StringBuilder(variants.Count * 64);
            for (int i = 0; i < variants.Count; i++)
            {
                AppendRecordField(sb, variants[i].Signature);
                AppendRecordField(sb, variants[i].VaryKey);
            }

            var headers = new HttpHeaders();
            headers.Set(VariantRecordFormatHeader, VariantRecordFormatVersion);
            return new CacheEntry(
                BuildVariantRecordKey(baseKey),
                HttpStatusCode.OK,
                headers,
                Encoding.UTF8.GetBytes(sb.ToString()),
                _utcNow(),
                expiresAtUtc: null,
                eTag: eTag,
                lastModified: null,
                responseUrl: null,
                varyHeaders: null,
                varyKey: null,
                staleWhileRevalidate: null,
                mustRevalidate: false);
        }

        private static void AppendRecordField(StringBuilder sb, string value)
        {
            sb.Append(value.Length.ToString(CultureInfo.InvariantCulture));
            sb.Append(':');
            sb.Append(value);
        }

        // Null when the entry is missing or not a record this version wrote; a malformed record is ignored whole.
        private static List<RecordedVariant> ParseVariantRecord(CacheEntry record)
        {
            if (record == null
                || !string.Equals(record.Headers.Get(VariantRecordFormatHeader), VariantRecordFormatVersion, StringComparison.Ordinal))
            {
                return null;
            }

            var text = Encoding.UTF8.GetString(record.Body.Span);
            var variants = new List<RecordedVariant>();
            int position = 0;
            while (position < text.Length)
            {
                if (!TryReadRecordField(text, ref position, out var signature)
                    || !TryReadRecordField(text, ref position, out var varyKey)
                    || signature.Length == 0
                    || varyKey.Length == 0)
                {
                    return null;
                }

                variants.Add(new RecordedVariant(signature, varyKey));
            }

            return variants;
        }

        private static bool TryReadRecordField(string text, ref int position, out string value)
        {
            value = null;
            int length = 0;
            int digits = 0;
            while (position < text.Length && text[position] != ':')
            {
                var c = text[position];
                if (c < '0' || c > '9' || ++digits > 9)
                    return false;

                length = (length * 10) + (c - '0');
                position++;
            }

            if (digits == 0 || position >= text.Length)
                return false;

            position++;
            if (length > text.Length - position)
                return false;

            value = text.Substring(position, length);
            position += length;
            return true;
        }

        // Lookup path (not a mutation, so the index is left alone): signatures of the recorded variants that are
        // not in alreadyTried, ordinal order. A storage fault is a miss (#462).
        private async Task<string[]> ReadRecordedSignaturesAsync(
            string baseKey,
            string[] alreadyTried,
            CancellationToken cancellationToken)
        {
            CacheEntry record;
            try
            {
                record = await _policy.Storage.GetAsync(BuildVariantRecordKey(baseKey), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Lookup failed; treating as a miss", ex);
                return Array.Empty<string>();
            }

            var recorded = ParseVariantRecord(record);
            if (recorded == null || recorded.Count == 0)
                return Array.Empty<string>();

            var signatures = new List<string>(recorded.Count);
            for (int i = 0; i < recorded.Count; i++)
            {
                var signature = recorded[i].Signature;
                if (Array.IndexOf(alreadyTried, signature) < 0 && !signatures.Contains(signature))
                    signatures.Add(signature);
            }

            signatures.Sort(StringComparer.Ordinal);
            return signatures.ToArray();
        }

        // Runs inside a mutation of baseKey. Loads the record into the bucket unless the bucket already mirrors it,
        // and returns true when it does afterwards, so the mutation may rewrite the record. False after a failed
        // read: the record then stays as stored rather than being overwritten with a partial list.
        // With shared (not null) the record is read every time: another interceptor may have changed it since.
        private async Task<bool> EnsureVariantRecordLoadedAsync(
            string baseKey,
            SharedVariantRecord shared,
            CancellationToken cancellationToken)
        {
            List<RecordedVariant> recorded;
            if (shared != null)
            {
                if (!await TryReadSharedRecordAsync(baseKey, shared, cancellationToken).ConfigureAwait(false))
                    return false;

                recorded = shared.Variants;
            }
            else
            {
                lock (_indexLock)
                {
                    if (_variantIndex.TryGetValue(baseKey, out var existing) && existing.RecordSynced)
                        return true;
                }

                try
                {
                    recorded = ParseVariantRecord(
                        await _policy.Storage.GetAsync(BuildVariantRecordKey(baseKey), cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Variant record read failed", ex);
                    return false;
                }
            }

            List<string> evictedVariants = null;
            List<EvictedBucket> evictedBuckets;
            lock (_indexLock)
            {
                var bucket = GetOrAddVariantBucketUnsafe(baseKey);
                if (recorded != null)
                {
                    for (int i = 0; i < recorded.Count; i++)
                    {
                        var storageKey = BuildStorageKey(baseKey, recorded[i].VaryKey);
                        // A key registered in this process is newer than the record.
                        if (!bucket.StorageKeys.ContainsKey(storageKey) && (shared == null || !shared.IsMissing(storageKey)))
                            SetStorageKeySignatureUnsafe(bucket, storageKey, recorded[i].Signature);
                    }
                }

                bucket.RecordSynced = true;

                // The record may list more variants than this process allows (#469).
                while (bucket.VariedKeyOrder.Count > _maxVariantsPerBaseKey)
                    (evictedVariants ??= new List<string>()).Add(EvictOldestVariantUnsafe(bucket));

                // The bucket was just touched or added, so it is the most recent one and never the victim.
                evictedBuckets = EvictBucketsOverCapacityUnsafe();
            }

            if (evictedBuckets != null)
                QueueEvictedVariantRemovals(evictedBuckets);

            if (evictedVariants != null)
            {
                for (int i = 0; i < evictedVariants.Count; i++)
                    await RemoveEvictedVariantAsync(evictedVariants[i], shared).ConfigureAwait(false);

                await UpdateVariantRecordAsync(baseKey, shared, recordSynced: true).ConfigureAwait(false);
            }

            return true;
        }

        // The bucket's Vary variants as the record lists them, least recently stored first, or null for none.
        private static List<RecordedVariant> ListVariantsUnsafe(string baseKey, VariantBucket bucket)
        {
            if (bucket.VariedKeyOrder.Count == 0)
                return null;

            var variants = new List<RecordedVariant>(bucket.VariedKeyOrder.Count);
            var prefixLength = baseKey.Length + 1;
            foreach (var storageKey in bucket.VariedKeyOrder)
                variants.Add(new RecordedVariant(bucket.SignatureByStorageKey[storageKey], storageKey.Substring(prefixLength)));

            return variants;
        }

        // Runs inside a mutation of baseKey whose EnsureVariantRecordLoadedAsync returned true. Rewrites the record
        // from the bucket's Vary variants, or removes it when there are none. Like the evicted-variant removal it
        // runs on the background token: a record that missed a stored variant would hide it from invalidation after
        // a restart. Best-effort (#462): a failure is logged and marks the bucket's record stale (#1593).
        // No bucket means no variant is left to list: the mutation's bucket can only have been dropped by a lookup that
        // found none of its keys in storage, or, under the removal-based bound, by an eviction that removes them.
        private async Task WriteVariantRecordAsync(string baseKey)
        {
            List<RecordedVariant> variants = null;
            lock (_indexLock)
            {
                if (_variantIndex.TryGetValue(baseKey, out var bucket))
                {
                    if (!bucket.RecordSynced)
                        return;

                    variants = ListVariantsUnsafe(baseKey, bucket);
                }
            }

            var recordKey = BuildVariantRecordKey(baseKey);
            var written = false;
            try
            {
                if (variants == null)
                {
                    await _policy.Storage.RemoveAsync(recordKey, _backgroundWorkToken).ConfigureAwait(false);
                }
                else
                {
                    await _policy.Storage
                        .SetAsync(recordKey, BuildVariantRecord(baseKey, variants), _backgroundWorkToken)
                        .ConfigureAwait(false);
                }

                written = true;
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, _backgroundWorkToken))
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Variant record update failed", ex);
            }
            finally
            {
                // A failed or cancelled write may leave the record behind the bucket.
                MarkVariantRecordStale(baseKey, stale: !written);
            }
        }

        // The record write of a mutation that changed the bucket's Vary variants.
        private Task UpdateVariantRecordAsync(string baseKey, SharedVariantRecord shared, bool recordSynced)
        {
            if (shared != null)
                return ReplaceSharedRecordAsync(baseKey, shared);

            return recordSynced ? WriteVariantRecordAsync(baseKey) : Task.CompletedTask;
        }

        private void MarkVariantRecordStale(string baseKey, bool stale)
        {
            lock (_indexLock)
            {
                if (_variantIndex.TryGetValue(baseKey, out var bucket))
                    bucket.RecordStale = stale;
            }
        }

        // foundMissing: a lookup found the variant gone from storage. A shared record, which every mutation reads again,
        // still lists it, so the key is remembered for the next mutation (#1346).
        private void UnregisterStoredVariant(string baseKey, string storageKey, bool foundMissing = false)
        {
            lock (_indexLock)
            {
                if (!_variantIndex.TryGetValue(baseKey, out var bucket))
                    return;

                var varied = bucket.StorageKeys.TryGetValue(storageKey, out var node) && node != null;
                if (!RemoveStorageKeyUnsafe(bucket, storageKey))
                    return;

                if (foundMissing
                    && varied
                    && _metadataStorage != null
                    && (bucket.MissingKeys?.Count ?? 0) < _maxVariantsPerBaseKey)
                {
                    (bucket.MissingKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(storageKey);
                }

                if (bucket.StorageKeys.Count == 0)
                    RemoveVariantBucketUnsafe(baseKey, bucket);
            }
        }

        // Called after every mutation. A record load adds a bucket before the mutation knows whether anything is stored
        // for baseKey; left empty (nothing was, or the storage call failed) it would take a slot of the index and evict
        // a bucket that has entries (#1725).
        private void DropEmptyVariantBucket(string baseKey)
        {
            lock (_indexLock)
            {
                if (_variantIndex.TryGetValue(baseKey, out var bucket) && bucket.StorageKeys.Count == 0)
                    RemoveVariantBucketUnsafe(baseKey, bucket);
            }
        }

        private string[] TakeStorageKeys(string baseKey)
        {
            lock (_indexLock)
            {
                if (!_variantIndex.TryGetValue(baseKey, out var bucket))
                    return Array.Empty<string>();

                RemoveVariantBucketUnsafe(baseKey, bucket);
                var storageKeys = new string[bucket.StorageKeys.Count];
                bucket.StorageKeys.Keys.CopyTo(storageKeys, 0);
                return storageKeys;
            }
        }

        // Credential-bearing request fields, from the shared Core table (#800). Every Vary value is stored only
        // hashed; of these, Vary: Cookie and Vary: Authorization are also refused unless AllowVaryCookie /
        // AllowVaryAuthorization.
        internal static bool IsSensitiveVaryHeader(string headerName) => SensitiveHeaders.IsDefaultName(headerName);

        private static bool TryResolveSensitiveVaryFlags(
            string[] varyHeaders,
            out bool hasCookieVary,
            out bool hasAuthorizationVary)
        {
            hasCookieVary = false;
            hasAuthorizationVary = false;

            if (varyHeaders == null || varyHeaders.Length == 0)
                return false;

            bool containsSensitive = false;
            for (int i = 0; i < varyHeaders.Length; i++)
            {
                var header = varyHeaders[i];
                if (!IsSensitiveVaryHeader(header))
                    continue;

                containsSensitive = true;

                if (!hasCookieVary && string.Equals(header, "cookie", StringComparison.OrdinalIgnoreCase))
                    hasCookieVary = true;

                if (!hasAuthorizationVary && string.Equals(header, "authorization", StringComparison.OrdinalIgnoreCase))
                    hasAuthorizationVary = true;
            }

            return containsSensitive;
        }
        private static void AddSignatureRefUnsafe(VariantBucket bucket, string signature)
        {
            if (!bucket.SignatureRefCounts.TryGetValue(signature, out var count))
            {
                count = 0;
                bucket.Signatures = InsertSignature(bucket.Signatures, signature);
            }

            bucket.SignatureRefCounts[signature] = count + 1;
        }

        private static void ReleaseSignatureRefUnsafe(VariantBucket bucket, string signature)
        {
            if (!bucket.SignatureRefCounts.TryGetValue(signature, out var count))
                return;

            if (count <= 1)
            {
                bucket.SignatureRefCounts.Remove(signature);
                bucket.Signatures = RemoveSignature(bucket.Signatures, signature);
                return;
            }

            bucket.SignatureRefCounts[signature] = count - 1;
        }

        // A new array: lookups hold the old one outside _indexLock.
        private static string[] InsertSignature(string[] signatures, string signature)
        {
            if (signatures.Length == 0 && signature.Length == 0)
                return UnvariedSignatures;

            var index = ~Array.BinarySearch(signatures, signature, StringComparer.Ordinal);
            var updated = new string[signatures.Length + 1];
            Array.Copy(signatures, 0, updated, 0, index);
            updated[index] = signature;
            Array.Copy(signatures, index, updated, index + 1, signatures.Length - index);
            return updated;
        }

        private static string[] RemoveSignature(string[] signatures, string signature)
        {
            if (signatures.Length == 1)
                return Array.Empty<string>();

            var index = Array.BinarySearch(signatures, signature, StringComparer.Ordinal);
            var updated = new string[signatures.Length - 1];
            Array.Copy(signatures, 0, updated, 0, index);
            Array.Copy(signatures, index + 1, updated, index, updated.Length - index);
            return updated;
        }

        // Truncated SHA-256 used for every request-derived key part (#465, #466). 128 bits keep accidental collisions
        // negligible. Unsalted on purpose: keys must stay stable across restarts (persisted variant records, #470).
        // The input is the UTF-16LE code units with a length prefix per value, so value lists never alias.
        private const int KeyHashBytes = 16;
        private const string PartitionKeyPrefix = "p:";
        private const string KeyHashHexDigits = "0123456789abcdef";

        // HashAlgorithm instances are not thread-safe; one per thread. SHA256Managed is constructed directly (no
        // CryptoConfig lookup), so IL2CPP stripping keeps it without a link.xml entry.
        [ThreadStatic]
        private static SHA256 t_keyHash;

        private static void AppendVaryValuesHash(StringBuilder sb, IReadOnlyList<string> values)
        {
            var byteCount = 0;
            for (int j = 0; j < values.Count; j++)
                byteCount += 4 + 2 * (values[j] ?? string.Empty).AsSpan().Trim().Length;

            var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(byteCount, 1));
            try
            {
                var written = 0;
                for (int j = 0; j < values.Count; j++)
                    written = WriteHashInput(buffer, written, (values[j] ?? string.Empty).AsSpan().Trim());

                AppendHashHex(sb, buffer, written);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static void AppendStringHash(StringBuilder sb, string value)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(4 + 2 * value.Length);
            try
            {
                var written = WriteHashInput(buffer, 0, value.AsSpan());
                AppendHashHex(sb, buffer, written);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static int WriteHashInput(byte[] buffer, int offset, ReadOnlySpan<char> value)
        {
            var length = value.Length;
            buffer[offset++] = (byte)length;
            buffer[offset++] = (byte)(length >> 8);
            buffer[offset++] = (byte)(length >> 16);
            buffer[offset++] = (byte)(length >> 24);
            for (int i = 0; i < value.Length; i++)
            {
                var c = value[i];
                buffer[offset++] = (byte)c;
                buffer[offset++] = (byte)(c >> 8);
            }

            return offset;
        }

        private static void AppendHashHex(StringBuilder sb, byte[] buffer, int count)
        {
            var hash = t_keyHash ??= new SHA256Managed();
            var digest = hash.ComputeHash(buffer, 0, count);
            for (int i = 0; i < KeyHashBytes; i++)
            {
                sb.Append(KeyHashHexDigits[digest[i] >> 4]);
                sb.Append(KeyHashHexDigits[digest[i] & 0xF]);
            }
        }
    }
}
