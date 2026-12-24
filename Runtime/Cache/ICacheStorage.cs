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
    /// <para><b>Optional interfaces:</b> a storage that also implements <see cref="ICacheMetadataStorage"/> is asked for
    /// a body only when it is used, and may be shared by several interceptors without losing variants;
    /// <see cref="ICacheStorageLimits"/> reports its body limit.</para>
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
    /// Optional: an <see cref="ICacheStorage"/> that also implements this answers <see cref="CacheInterceptor"/>'s
    /// freshness, revalidation and removal decisions without loading response bodies, and lets several interceptors
    /// share it without dropping each other's <c>Vary</c> variants.
    /// </summary>
    /// <remarks>
    /// <para><b>Bodies:</b> the interceptor decides on the entry <see cref="GetMetadataAsync"/> returns. When it needs the
    /// body and the entry is <see cref="CacheEntry.IsMetadataOnly"/>, it reads the whole entry with
    /// <see cref="ICacheStorage.GetAsync"/> and uses only that one: the entry may have been removed or replaced in
    /// between, so <see cref="ICacheStorage.GetAsync"/> must return the fields and the body of one stored entry, never a
    /// mix of two.</para>
    /// <para><b>Shared storage:</b> for each URL with <c>Vary</c> variants the interceptor keeps an entry that lists them,
    /// which is how an unsafe method finds every variant to invalidate (RFC 9111 section 4.4). It changes that entry
    /// only with <see cref="TryReplaceAsync"/>. With a storage that does not implement this interface the last writer
    /// wins, so use one interceptor per storage there. A storage that evicts the list while it still holds listed
    /// variants hides them from interceptors that have not seen them (<see cref="MemoryCacheStorage"/> evicts the
    /// variants first).</para>
    /// <para><b>Requests in flight:</b> interceptors that use the same storage object also share the time of the last
    /// invalidation of each URL, in memory and bounded, so a response to a request that an unsafe method through another
    /// interceptor overtook is not stored. Interceptors in different processes, or with a wrapper object each around one
    /// storage, do not share it.</para>
    /// <para>A storage that wraps another one should implement this interface when the wrapped one does. The interface is
    /// looked for once, when a <see cref="CacheInterceptor"/> is constructed.</para>
    /// </remarks>
    public interface ICacheMetadataStorage
    {
        /// <summary>
        /// Gets the entry for <paramref name="key"/> without its body (<see cref="CacheEntry.WithoutBody"/>), or null when
        /// the key is missing. A storage that has the body in memory may return the complete entry instead, which saves
        /// the second read. Every other field, and <see cref="CacheEntry.BodyLength"/>, equals the one
        /// <see cref="ICacheStorage.GetAsync"/> returns for the same stored entry. The ownership rules of
        /// <see cref="ICacheStorage"/> apply.
        /// </summary>
        Task<CacheEntry> GetMetadataAsync(string key, CancellationToken cancellationToken = default);

        /// <summary>
        /// Replaces the entry for <paramref name="key"/> only when the stored one is still <paramref name="expected"/>,
        /// as one atomic step with respect to every other operation on the key, whichever interceptor (or process, for a
        /// storage several processes share) calls it.
        /// </summary>
        /// <param name="key">The storage key.</param>
        /// <param name="expected">The entry <see cref="ICacheStorage.GetAsync"/> returned or an earlier call stored, or
        /// null when the key must be missing. The stored entry is the expected one when <see cref="CacheEntry.CachedAtUtc"/>,
        /// <see cref="CacheEntry.ETag"/> and the bytes of <see cref="CacheEntry.Body"/> are equal.</param>
        /// <param name="replacement">The complete entry to store, or null to remove the stored one.</param>
        /// <param name="cancellationToken">Cancels the operation before it changes anything.</param>
        /// <returns>True when the replacement is done; false when nothing was changed, because another entry (or none) is
        /// stored or the storage does not accept the replacement.</returns>
        Task<bool> TryReplaceAsync(
            string key,
            CacheEntry expected,
            CacheEntry replacement,
            CancellationToken cancellationToken = default);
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
