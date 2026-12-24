using System;
using System.Collections.Generic;
using System.Threading;

namespace TurboHTTP.Cache
{
    /// <summary>
    /// When each base key was last invalidated (RFC 9111 section 4.4, #491). A response to a request sent before that is
    /// not stored.
    /// </summary>
    /// <remarks>
    /// Interceptors over one <see cref="ICacheMetadataStorage"/> object share one instance (#1837), so an unsafe method
    /// through any of them also covers the requests in flight in the others. Bounded by
    /// <see cref="CacheInterceptor.MaxTrackedInvalidations"/>: when full, the table is cleared and the latest time it held
    /// applies to every base key instead.
    /// </remarks>
    internal sealed class CacheInvalidationTimes
    {
        // The instances interceptors share, guarded by s_sharedLock. Weak: the interceptors keep their instance alive, and
        // without an interceptor there is no request in flight to compare. For prunes the dead ones.
        private static readonly object s_sharedLock = new object();
        private static readonly List<WeakReference<CacheInvalidationTimes>> s_shared =
            new List<WeakReference<CacheInvalidationTimes>>();

        private readonly ICacheMetadataStorage _storage;
        // Guards every field below. Never held across an await or a call out of this class.
        private readonly object _lock = new object();
        private readonly Dictionary<string, DateTime> _invalidatedAtUtc = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private DateTime _floorUtc = DateTime.MinValue;
        private DateTime _latestUtc = DateTime.MinValue;
        // The same two times for the all-partitions marks of InvalidateAsync only, which also decide lookups (#498): an
        // unsafe request must not make the entries of other partitions unusable when the table overflows.
        private DateTime _allPartitionsFloorUtc = DateTime.MinValue;
        private DateTime _latestAllPartitionsUtc = DateTime.MinValue;

        private CacheInvalidationTimes(ICacheMetadataStorage storage)
        {
            _storage = storage;
        }

        /// <summary>The instance of <paramref name="storage"/>, or one for a single interceptor when it is null.</summary>
        internal static CacheInvalidationTimes For(ICacheMetadataStorage storage)
        {
            if (storage == null)
                return new CacheInvalidationTimes(null);

            lock (s_sharedLock)
            {
                CacheInvalidationTimes found = null;
                for (int i = s_shared.Count - 1; i >= 0; i--)
                {
                    if (!s_shared[i].TryGetTarget(out var times))
                        s_shared.RemoveAt(i);
                    else if (ReferenceEquals(times._storage, storage))
                        found = times;
                }

                if (found == null)
                {
                    found = new CacheInvalidationTimes(storage);
                    s_shared.Add(new WeakReference<CacheInvalidationTimes>(found));
                }

                return found;
            }
        }

        /// <summary>True when the calling thread holds the lock. For tests.</summary>
        internal bool IsLockHeld => Monitor.IsEntered(_lock);

        /// <summary>Number of tracked keys. For tests.</summary>
        internal int Count
        {
            get
            {
                lock (_lock)
                {
                    return _invalidatedAtUtc.Count;
                }
            }
        }

        internal void Record(string baseKey, DateTime invalidatedAtUtc)
        {
            lock (_lock)
            {
                RecordUnsafe(baseKey, invalidatedAtUtc);
            }
        }

        /// <param name="allPartitionsKey">The key of <see cref="CacheInterceptor.BuildAllPartitionsKey"/>.</param>
        /// <param name="invalidatedAtUtc">The time of the invalidation.</param>
        internal void RecordAllPartitions(string allPartitionsKey, DateTime invalidatedAtUtc)
        {
            lock (_lock)
            {
                RecordUnsafe(allPartitionsKey, invalidatedAtUtc);
                if (_latestAllPartitionsUtc < invalidatedAtUtc)
                    _latestAllPartitionsUtc = invalidatedAtUtc;
            }
        }

        internal void RecordEverything(DateTime invalidatedAtUtc)
        {
            lock (_lock)
            {
                if (_latestUtc < invalidatedAtUtc)
                    _latestUtc = invalidatedAtUtc;

                ClearTableUnsafe();
            }
        }

        // A response to a request that started before the last invalidation of its base key may predate the unsafe change,
        // so storing it would bring the invalidated representation back. A request stamped in the same clock tick as the
        // invalidation has an unknown order, so it is treated as preceding it (<=): the conservative choice only skips a
        // store, it never keeps an invalidated representation.
        internal bool Precedes(string baseKey, DateTime requestTimeUtc)
        {
            var allPartitionsKey = CacheInterceptor.BuildAllPartitionsKey(baseKey);
            lock (_lock)
            {
                if (allPartitionsKey != null
                    && _invalidatedAtUtc.TryGetValue(allPartitionsKey, out var allInvalidatedAtUtc)
                    && requestTimeUtc <= allInvalidatedAtUtc)
                {
                    return true;
                }

                if (_floorUtc != DateTime.MinValue && requestTimeUtc <= _floorUtc)
                    return true;

                return _invalidatedAtUtc.TryGetValue(baseKey, out var invalidatedAtUtc) && requestTimeUtc <= invalidatedAtUtc;
            }
        }

        // Whether InvalidateAsync covered an entry of a partition received at cachedAtUtc. The clock tick of the call
        // counts as older, as in Precedes.
        internal bool CoversAllPartitions(string baseKey, DateTime cachedAtUtc)
        {
            lock (_lock)
            {
                // No mark is later than this one, so a usable entry normally ends here without building a key.
                if (_latestAllPartitionsUtc == DateTime.MinValue || cachedAtUtc > _latestAllPartitionsUtc)
                    return false;

                var allPartitionsKey = CacheInterceptor.BuildAllPartitionsKey(baseKey);
                if (allPartitionsKey == null)
                    return false;

                return (_allPartitionsFloorUtc != DateTime.MinValue && cachedAtUtc <= _allPartitionsFloorUtc)
                       || (_invalidatedAtUtc.TryGetValue(allPartitionsKey, out var invalidatedAtUtc)
                           && cachedAtUtc <= invalidatedAtUtc);
            }
        }

        private void RecordUnsafe(string key, DateTime invalidatedAtUtc)
        {
            // Bounded: the floor stands in for every cleared key. It can only drop more stores, never keep one that
            // precedes an invalidation.
            if (_invalidatedAtUtc.Count >= CacheInterceptor.MaxTrackedInvalidations && !_invalidatedAtUtc.ContainsKey(key))
                ClearTableUnsafe();

            if (!_invalidatedAtUtc.TryGetValue(key, out var previous) || previous < invalidatedAtUtc)
                _invalidatedAtUtc[key] = invalidatedAtUtc;
            if (_latestUtc < invalidatedAtUtc)
                _latestUtc = invalidatedAtUtc;
        }

        private void ClearTableUnsafe()
        {
            _floorUtc = _latestUtc;
            _allPartitionsFloorUtc = _latestAllPartitionsUtc;
            _invalidatedAtUtc.Clear();
        }
    }
}
