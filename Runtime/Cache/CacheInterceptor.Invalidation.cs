using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Cache
{
    // Application-driven invalidation (#498). RFC 9111 section 4.4 covers unsafe requests through this cache; these cover
    // what the application learns another way (a push message, a logout).
    public sealed partial class CacheInterceptor
    {
        // Stands for every partition of a target in _invalidatedAtUtc. A partition token is hex, so no base key has it.
        private const string AllPartitionsToken = "*";

        // Marks an invalidation mutation whose caller wants storage failures reported.
        private static readonly object s_reportFailures = new object();

        /// <summary>
        /// Removes every stored response of <paramref name="uri"/> (GET and HEAD, all <c>Vary</c> variants) and leaves
        /// other URIs cached. A response to a request sent before this call is not stored afterwards.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The URI is matched like a request URI: scheme, host and percent-encoding are normalized, the query is
        /// significant and the fragment is ignored. The removal is ordered with the stores of the same URI, and a request
        /// for it sent afterwards waits for the removal. A request being answered from the cache meanwhile may still get
        /// the old response.
        /// </para>
        /// <para>
        /// With a <see cref="CachePolicy.PartitionKeyProvider"/> this covers every partition. A storage cannot be searched
        /// by URI, so a response of a partition this interceptor does not track at the time of the call is not used any
        /// more but may stay in the storage until that partition requests the URI again. Only this interceptor knows
        /// that: another one on the same storage, for example after a restart, can still use the response.
        /// <see cref="ClearAsync"/> removes those responses too.
        /// </para>
        /// </remarks>
        /// <param name="uri">The absolute URI whose stored responses are removed.</param>
        /// <param name="cancellationToken">Stops waiting; the removal still runs.</param>
        /// <returns>A task that completes when the responses have been removed. It fails with the storage's exception when a
        /// storage call failed; the other removals were still attempted. It is cancelled when the interceptor is disposed
        /// meanwhile.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="uri"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="uri"/> is not absolute.</exception>
        /// <exception cref="ObjectDisposedException">The interceptor is disposed.</exception>
        public Task InvalidateAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            if (uri == null)
                throw new ArgumentNullException(nameof(uri));
            if (!uri.IsAbsoluteUri)
                throw new ArgumentException("The URI must be absolute.", nameof(uri));
            ThrowIfDisposed();
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);

            var invalidatedAtUtc = GetUtcNow();
            var invalidations = new List<Task>();
            QueueTargetInvalidation(BuildBaseKey(HttpMethod.GET, uri), invalidatedAtUtc, invalidations);
            QueueTargetInvalidation(BuildBaseKey(HttpMethod.HEAD, uri), invalidatedAtUtc, invalidations);
            return WaitForCallerAsync(Task.WhenAll(invalidations), cancellationToken);
        }

        /// <summary>
        /// Removes every stored response. A response to a request sent before this call is not stored afterwards.
        /// </summary>
        /// <remarks>
        /// Clears the whole <see cref="CachePolicy.Storage"/> with <see cref="ICacheStorage.ClearAsync"/>, including what
        /// other interceptors sharing it stored; prefer this method over clearing the storage directly, which can neither
        /// wait for the stores in progress nor stop a late one. It runs after the storage changes queued before it, and
        /// requests sent afterwards wait for it. A request being answered from the cache meanwhile may still get the old
        /// response.
        /// </remarks>
        /// <param name="cancellationToken">Stops waiting; the storage is still cleared.</param>
        /// <returns>A task that completes when the storage is cleared. It fails with the storage's exception when clearing
        /// failed, and is cancelled when the interceptor is disposed meanwhile.</returns>
        /// <exception cref="ObjectDisposedException">The interceptor is disposed.</exception>
        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);

            RecordInvalidationOfEverything(GetUtcNow());

            // Exclusive among the mutations: it waits for all queued before it, and every later one waits for it.
            var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            List<Task> earlier;
            lock (_pendingMutationLock)
            {
                earlier = new List<Task>(_pendingMutations.Count + 1);
                earlier.AddRange(_pendingMutations.Values);
                if (_pendingClear != null)
                    earlier.Add(_pendingClear);

                _pendingMutations.Clear();
                _pendingClear = completion.Task;
            }

            var clear = RunClearAsync(earlier, completion);
            // As for an invalidation: dispose waits for it, and its fault reaches the caller instead of the log.
            QueueBackgroundWork(clear, null);
            return WaitForCallerAsync(clear, cancellationToken);
        }

        private async Task RunClearAsync(List<Task> earlier, TaskCompletionSource<object> completion)
        {
            try
            {
                for (int i = 0; i < earlier.Count; i++)
                    await AwaitIgnoringFaultAsync(earlier[i]).ConfigureAwait(false);

                _backgroundWorkToken.ThrowIfCancellationRequested();
                await _policy.Storage.ClearAsync(_backgroundWorkToken).ConfigureAwait(false);

                // No mutation runs until completion, so the index has nothing the storage still holds. A failed clear
                // keeps it: it is the way to the variants that are left.
                lock (_indexLock)
                {
                    _variantIndex.Clear();
                    _variantLru.Clear();
                }
            }
            finally
            {
                lock (_pendingMutationLock)
                {
                    if (ReferenceEquals(_pendingClear, completion.Task))
                        _pendingClear = null;
                }

                completion.SetResult(null);
            }
        }

        // targetKey: the unpartitioned base key of the target.
        private void QueueTargetInvalidation(string targetKey, DateTime invalidatedAtUtc, List<Task> invalidations)
        {
            QueueBaseKeyInvalidation(targetKey, invalidatedAtUtc, invalidations, reportFailures: true);
            if (_policy.PartitionKeyProvider == null)
                return;

            // Before the scan: a store of a partition it misses starts later, finds this mark and is dropped. An entry the
            // scan misses (its bucket was evicted, or was never loaded after a restart) is refused at its next lookup.
            RecordAllPartitionsInvalidation(targetKey, invalidatedAtUtc);
            foreach (var baseKey in FindPartitionedBaseKeys(targetKey))
                QueueBaseKeyInvalidation(baseKey, invalidatedAtUtc, invalidations, reportFailures: true);
        }

        // Pending mutations first: a store that ends in between has registered its key in the index by then.
        private HashSet<string> FindPartitionedBaseKeys(string targetKey)
        {
            var suffix = " " + targetKey;
            var found = new HashSet<string>(StringComparer.Ordinal);
            lock (_pendingMutationLock)
            {
                foreach (var baseKey in _pendingMutations.Keys)
                {
                    if (IsPartitionOf(baseKey, suffix))
                        found.Add(baseKey);
                }
            }

            lock (_indexLock)
            {
                foreach (var baseKey in _variantIndex.Keys)
                {
                    if (IsPartitionOf(baseKey, suffix))
                        found.Add(baseKey);
                }
            }

            return found;
        }

        // A base key has no space but the ones BuildBaseKey adds, so the suffix is the whole "METHOD uri".
        private static bool IsPartitionOf(string baseKey, string suffix)
        {
            return baseKey.StartsWith(PartitionKeyPrefix, StringComparison.Ordinal)
                   && baseKey.EndsWith(suffix, StringComparison.Ordinal);
        }

        // The key under which InvalidateAsync records a target for all partitions, or null for an unpartitioned base key.
        private static string BuildAllPartitionsKey(string baseKey)
        {
            if (!baseKey.StartsWith(PartitionKeyPrefix, StringComparison.Ordinal))
                return null;

            return PartitionKeyPrefix + AllPartitionsToken + baseKey.Substring(baseKey.IndexOf(' '));
        }

        private void RecordAllPartitionsInvalidation(string targetKey, DateTime invalidatedAtUtc)
        {
            lock (_invalidationLock)
            {
                RecordInvalidation(PartitionKeyPrefix + AllPartitionsToken + " " + targetKey, invalidatedAtUtc);
                if (_latestAllPartitionsInvalidationUtc < invalidatedAtUtc)
                    _latestAllPartitionsInvalidationUtc = invalidatedAtUtc;
            }
        }

        // Whether InvalidateAsync covered this stored entry of a partition. An entry received in the clock tick of the
        // call counts as older, as in PrecedesInvalidation. Unpartitioned entries need no check: their keys are known, so
        // InvalidateAsync removes them itself.
        private bool IsInvalidatedInAllPartitions(string baseKey, CacheEntry entry)
        {
            if (_policy.PartitionKeyProvider == null)
                return false;

            lock (_invalidationLock)
            {
                // No mark is later than this one, so a usable entry normally ends here without building a key.
                if (_latestAllPartitionsInvalidationUtc == DateTime.MinValue
                    || entry.CachedAtUtc > _latestAllPartitionsInvalidationUtc)
                {
                    return false;
                }

                var allPartitionsKey = BuildAllPartitionsKey(baseKey);
                if (allPartitionsKey == null)
                    return false;

                return (_allPartitionsFloorUtc != DateTime.MinValue && entry.CachedAtUtc <= _allPartitionsFloorUtc)
                       || (_invalidatedAtUtc.TryGetValue(allPartitionsKey, out var invalidatedAtUtc)
                           && entry.CachedAtUtc <= invalidatedAtUtc);
            }
        }

        private void RecordInvalidationOfEverything(DateTime invalidatedAtUtc)
        {
            lock (_invalidationLock)
            {
                if (_latestInvalidationUtc < invalidatedAtUtc)
                    _latestInvalidationUtc = invalidatedAtUtc;

                ClearInvalidationTableUnsafe();
            }
        }

        private static async Task WaitForCallerAsync(Task work, CancellationToken cancellationToken)
        {
            // Observes the fault of work the caller stops waiting for.
            _ = work.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            await WaitForCompletionAsync(work, cancellationToken).ConfigureAwait(false);
            await work.ConfigureAwait(false);
        }
    }
}
