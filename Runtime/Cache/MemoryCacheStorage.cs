using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Cache
{
    /// <summary>
    /// Thread-safe in-memory cache with bounded size and LRU eviction. Defaults: 100 entries and 10 MiB.
    /// </summary>
    /// <remarks>
    /// <see cref="GetAsync"/> and <see cref="SetAsync"/> clone the entry, so callers and the storage never share
    /// mutable state.
    /// Entries leave only through the entry/size bounds (least recently used first) or explicit
    /// removal. Freshness is the cache middleware's decision: a stale entry with a validator is kept
    /// for conditional revalidation (RFC 9111 section 4.3).
    /// </remarks>
    public sealed class MemoryCacheStorage : ICacheStorage, IDisposable
    {
        // Deterministic fixed overhead estimate per entry for object graph metadata.
        internal const int FixedMetadataBytesPerEntry = 1024;

        private readonly Dictionary<string, CacheSlot> _entries = new Dictionary<string, CacheSlot>(StringComparer.Ordinal);
        private readonly LinkedList<string> _lruKeys = new LinkedList<string>();
        // Guards _entries, _lruKeys, _currentSizeBytes and _disposed (#502). Never held across an await or a call out of
        // this class; every operation completes synchronously under it.
        private readonly object _lock = new object();
        private static readonly Task<CacheEntry> MissingEntryTask = Task.FromResult<CacheEntry>(null);

        private readonly int _maxEntries;
        private readonly long _maxSizeBytes;
        private long _currentSizeBytes;
        private bool _disposed;

        private sealed class CacheSlot
        {
            public CacheEntry Entry;
            public LinkedListNode<string> LruNode;
            public long SizeBytes;
        }

        /// <summary>
        /// Creates an in-memory storage.
        /// </summary>
        /// <param name="maxEntries">Maximum number of entries; the least recently used entry is evicted beyond it. Default 100.</param>
        /// <param name="maxSizeBytes">Maximum estimated total size in bytes (body plus a fixed per-entry overhead); least recently used entries are evicted beyond it. Default 10 MiB.</param>
        /// <exception cref="ArgumentOutOfRangeException">A limit is not greater than 0.</exception>
        public MemoryCacheStorage(int maxEntries = 100, long maxSizeBytes = 10 * 1024 * 1024)
        {
            if (maxEntries <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "Must be greater than 0.");
            if (maxSizeBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxSizeBytes), maxSizeBytes, "Must be greater than 0.");

            _maxEntries = maxEntries;
            _maxSizeBytes = maxSizeBytes;
        }

        /// <summary>Entry limit; bounds the interceptor's in-memory variant index (#60).</summary>
        internal int MaxEntries => _maxEntries;

        /// <summary>
        /// Gets a copy of the entry for <paramref name="key"/> and marks it most recently used. Returns null when missing.
        /// The caller owns the returned clone; mutating it does not change the stored entry.
        /// </summary>
        /// <remarks>Completes synchronously, like every operation of this storage.</remarks>
        /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
        /// <exception cref="ObjectDisposedException">The storage is disposed.</exception>
        public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            if (IsDisposed())
                return Task.FromException<CacheEntry>(CreateDisposedException());
            if (string.IsNullOrEmpty(key))
                return Task.FromException<CacheEntry>(new ArgumentException("Cache key cannot be null or empty.", nameof(key)));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<CacheEntry>(cancellationToken);

            lock (_lock)
            {
                if (_disposed)
                    return Task.FromException<CacheEntry>(CreateDisposedException());
                if (!_entries.TryGetValue(key, out var slot))
                    return MissingEntryTask;

                TouchUnsafe(slot);
                return Task.FromResult(slot.Entry.Clone());
            }
        }

        /// <summary>
        /// Stores a copy of <paramref name="entry"/> under <paramref name="key"/>, replacing an existing entry, then evicts least recently
        /// used entries until both limits hold. An entry larger than the size limit is not stored.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="entry"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">The storage is disposed.</exception>
        public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
        {
            if (IsDisposed())
                return Task.FromException(CreateDisposedException());
            if (string.IsNullOrEmpty(key))
                return Task.FromException(new ArgumentException("Cache key cannot be null or empty.", nameof(key)));
            if (entry == null)
                return Task.FromException(new ArgumentNullException(nameof(entry)));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);

            // The copy and the size estimate are taken outside the lock.
            var normalized = EnsureKey(entry, key);
            var entrySizeBytes = EstimateEntrySizeBytes(normalized);

            lock (_lock)
            {
                if (_disposed)
                    return Task.FromException(CreateDisposedException());

                if (_entries.TryGetValue(key, out var existing))
                    RemoveSlotUnsafe(key, existing);

                // Cannot fit this entry under current constraints.
                if (entrySizeBytes > _maxSizeBytes)
                    return Task.CompletedTask;

                // No freshness sweep (#500): the bounds alone make room, least recently used first.
                while (_entries.Count >= _maxEntries || _currentSizeBytes + entrySizeBytes > _maxSizeBytes)
                {
                    if (!EvictOneUnsafe())
                        break;
                }

                var node = new LinkedListNode<string>(key);
                _lruKeys.AddFirst(node);

                _entries[key] = new CacheSlot
                {
                    Entry = normalized,
                    LruNode = node,
                    SizeBytes = entrySizeBytes
                };

                _currentSizeBytes += entrySizeBytes;
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// Removes the entry for <paramref name="key"/> if present.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
        /// <exception cref="ObjectDisposedException">The storage is disposed.</exception>
        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            if (IsDisposed())
                return Task.FromException(CreateDisposedException());
            if (string.IsNullOrEmpty(key))
                return Task.FromException(new ArgumentException("Cache key cannot be null or empty.", nameof(key)));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);

            lock (_lock)
            {
                if (_disposed)
                    return Task.FromException(CreateDisposedException());
                if (_entries.TryGetValue(key, out var slot))
                    RemoveSlotUnsafe(key, slot);
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// Removes all entries.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The storage is disposed.</exception>
        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            if (IsDisposed())
                return Task.FromException(CreateDisposedException());
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);

            lock (_lock)
            {
                if (_disposed)
                    return Task.FromException(CreateDisposedException());
                _entries.Clear();
                _lruKeys.Clear();
                _currentSizeBytes = 0;
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// Gets the current number of entries.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The storage is disposed.</exception>
        public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
        {
            if (IsDisposed())
                return Task.FromException<int>(CreateDisposedException());
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<int>(cancellationToken);

            lock (_lock)
            {
                if (_disposed)
                    return Task.FromException<int>(CreateDisposedException());
                return Task.FromResult(_entries.Count);
            }
        }

        /// <summary>
        /// Gets the current estimated size in bytes (bodies plus a fixed per-entry overhead).
        /// </summary>
        /// <exception cref="ObjectDisposedException">The storage is disposed.</exception>
        public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
        {
            if (IsDisposed())
                return Task.FromException<long>(CreateDisposedException());
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<long>(cancellationToken);

            lock (_lock)
            {
                if (_disposed)
                    return Task.FromException<long>(CreateDisposedException());
                return Task.FromResult(_currentSizeBytes);
            }
        }

        /// <summary>
        /// Releases the storage. An operation already running completes normally; every operation that takes the lock
        /// after this returns fails with <see cref="ObjectDisposedException"/> (#502). Safe to call more than once and
        /// concurrently with other operations.
        /// </summary>
        public void Dispose()
        {
            // Only the flag: there is no waiter to release and nothing to free, so no operation can hang or throw from
            // its cleanup because of a concurrent Dispose.
            lock (_lock)
            {
                _disposed = true;
            }
        }

        private static CacheEntry EnsureKey(CacheEntry entry, string key)
        {
            if (string.Equals(entry.Key, key, StringComparison.Ordinal))
                return entry.Clone();

            return new CacheEntry(
                key: key,
                statusCode: entry.StatusCode,
                headers: entry.Headers,
                body: entry.Body,
                cachedAtUtc: entry.CachedAtUtc,
                expiresAtUtc: entry.ExpiresAtUtc,
                eTag: entry.ETag,
                lastModified: entry.LastModified,
                responseUrl: entry.ResponseUrl,
                varyHeaders: entry.VaryHeaders,
                varyKey: entry.VaryKey,
                staleWhileRevalidate: entry.StaleWhileRevalidate,
                alwaysValidate: entry.AlwaysValidate,
                noStaleReuse: entry.NoStaleReuse,
                trailers: entry.Trailers).WithMonotonicAnchorOf(entry);
        }

        internal static long EstimateEntrySizeBytes(CacheEntry entry)
        {
            long bodyBytes = entry.BodyLength;
            long headerBytes = EstimateHeaderBytes(entry.Headers) + EstimateHeaderBytes(entry.Trailers);
            return bodyBytes + headerBytes + FixedMetadataBytesPerEntry;
        }

        private static long EstimateHeaderBytes(HttpHeaders headers)
        {
            if (headers == null || headers.Count == 0)
                return 0;

            long bytes = 0;
            foreach (var name in headers.Names)
            {
                bytes += Encoding.UTF8.GetByteCount(name);
                var values = headers.GetValues(name);
                for (int i = 0; i < values.Count; i++)
                {
                    bytes += 2; // ": "
                    bytes += Encoding.UTF8.GetByteCount(values[i] ?? string.Empty);
                    bytes += 2; // CRLF
                }
            }

            return bytes;
        }

        private bool EvictOneUnsafe()
        {
            var lruNode = _lruKeys.Last;
            if (lruNode == null)
                return false;

            var key = lruNode.Value;
            if (_entries.TryGetValue(key, out var slot))
                RemoveSlotUnsafe(key, slot);
            else
                _lruKeys.RemoveLast();

            return true;
        }

        private void RemoveSlotUnsafe(string key, CacheSlot slot)
        {
            _entries.Remove(key);
            if (slot?.LruNode != null)
                _lruKeys.Remove(slot.LruNode);

            _currentSizeBytes -= slot?.SizeBytes ?? 0;
            if (_currentSizeBytes < 0)
                _currentSizeBytes = 0;
        }

        private void TouchUnsafe(CacheSlot slot)
        {
            if (slot?.LruNode == null || slot.LruNode.List == null)
                return;

            _lruKeys.Remove(slot.LruNode);
            _lruKeys.AddFirst(slot.LruNode);
        }

        // Fast path before the lock; the authoritative check runs again under it.
        private bool IsDisposed()
        {
            return Volatile.Read(ref _disposed);
        }

        private static ObjectDisposedException CreateDisposedException()
        {
            return new ObjectDisposedException(nameof(MemoryCacheStorage));
        }
    }
}
