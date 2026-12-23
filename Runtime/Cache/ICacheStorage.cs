using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Cache
{
    /// <summary>
    /// Storage backend for <see cref="CacheInterceptor"/> (see <see cref="CachePolicy.Storage"/>).
    /// </summary>
    /// <remarks>
    /// <para><b>Thread safety:</b> the interceptor calls the methods concurrently from several requests, so
    /// implementations must be thread-safe.</para>
    /// <para><b>Ownership:</b> a <see cref="CacheEntry"/> passed to <see cref="SetAsync"/> or returned from
    /// <see cref="GetAsync"/> must not be shared mutably with the other side. Clone with
    /// <see cref="CacheEntry.Clone"/> on the way in and out, or store immutable data
    /// (<see cref="MemoryCacheStorage"/> keeps a read-only copy and returns it as it is). The interceptor never changes
    /// an entry a storage returned. A storage the caller assigns to <see cref="CachePolicy.Storage"/> is owned by the
    /// caller; an interceptor disposes only the default storage its policy created.</para>
    /// <para><b>Expiry:</b> the storage does not evict by freshness. A stale entry that has a validator is kept for
    /// conditional revalidation (RFC 9111 section 4.3); the interceptor decides freshness and removes entries it can
    /// no longer use. Storages evict only to honour their own bounds.</para>
    /// </remarks>
    public interface ICacheStorage
    {
        /// <summary>
        /// Gets an entry by key. Returns null when key is missing.
        /// Freshness and revalidation decisions belong to <see cref="CacheInterceptor"/>, so an expired entry is
        /// still returned.
        /// </summary>
        Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default);

        /// <summary>
        /// Stores or replaces an entry for the specified key.
        /// </summary>
        Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes an entry for the specified key.
        /// </summary>
        Task RemoveAsync(string key, CancellationToken cancellationToken = default);

        /// <summary>
        /// Clears all cache entries. Called by <see cref="CacheInterceptor.ClearAsync"/>, while no other change of that
        /// interceptor is running.
        /// </summary>
        Task ClearAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the current entry count.
        /// </summary>
        Task<int> GetCountAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets total estimated cache size in bytes.
        /// </summary>
        Task<long> GetSizeAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Optional: an <see cref="ICacheStorage"/> that also implements this tells <see cref="CacheInterceptor"/> which
    /// response bodies it would not keep, so the interceptor does not collect them first.
    /// </summary>
    /// <remarks>
    /// The interceptor applies the smaller of <see cref="MaxEntryBodyBytes"/> and
    /// <see cref="CachePolicy.MaxCacheableResponseBodyBytes"/>. A storable response above this limit reaches the caller
    /// without being copied, and the stored responses it supersedes are removed with
    /// <see cref="ICacheStorage.RemoveAsync"/>. A storage that does not implement this interface gets every response
    /// within the policy's limit. A storage that wraps another one should report the limit of the wrapped one.
    /// </remarks>
    public interface ICacheStorageLimits
    {
        /// <summary>
        /// Gets the largest response body, in bytes, the storage keeps in one entry; <see cref="long.MaxValue"/> when it
        /// has no limit. The storage may still drop a smaller one. Must not be negative. Read once, when a
        /// <see cref="CacheInterceptor"/> is constructed.
        /// </summary>
        long MaxEntryBodyBytes { get; }
    }
}
