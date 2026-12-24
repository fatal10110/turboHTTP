using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Cache
{
    // The variant record (#470) in a storage that several interceptors may share (ICacheMetadataStorage, #1346).
    // Mutations of a base key are serialized only inside one interceptor, so the record is changed with a
    // compare-and-replace, and every change keeps this rule: a stored Vary variant is listed, or the mutation that
    // stored it has yet to list it. It holds because
    //  - a variant is stored first and listed next, with a retry when the record changed in between; when it cannot be
    //    listed, also because the interceptor is disposed meanwhile, it is removed again;
    //  - a variant leaves the record only if it was removed from storage, or found missing there, after the record was
    //    read. Another interceptor that stores it again after that also writes the record again, so the replacement fails;
    //  - every written record has an ETag of its own, so a record written again with the same variants is not taken for
    //    the one that was read.
    // A listed variant that storage no longer holds would take the place of a live one under the variant bound. The lookup
    // that misses it remembers it in VariantBucket.MissingKeys, and the next mutation neither loads nor lists it.
    public sealed partial class CacheInterceptor
    {
        // Each failed attempt means that another interceptor changed the record. The bound only stops a storage that
        // never accepts a replacement.
        internal const int MaxSharedRecordAttempts = 32;

        // The record as one mutation read it, and what that mutation changed since. Used by that mutation only.
        private sealed class SharedVariantRecord
        {
            private HashSet<string> _removedKeys;
            private HashSet<string> _missingKeys;
            private RecordedVariant? _stored;
            private string _storedKey;

            // False before the first read, after a failed one and after a refused replacement.
            public bool IsCurrent { get; private set; }

            // The entry read or written last; null when there is none.
            public CacheEntry Record { get; private set; }

            // What Record lists; null when it is missing or not a record this version reads.
            public List<RecordedVariant> Variants { get; private set; }

            public void SetCurrent(CacheEntry record, List<RecordedVariant> variants)
            {
                Record = record;
                Variants = variants;
                IsCurrent = true;
                _missingKeys?.Clear();
            }

            public void Invalidate() => IsCurrent = false;

            public void MarkRemoved(string storageKey)
            {
                (_removedKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(storageKey);
                if (string.Equals(storageKey, _storedKey, StringComparison.Ordinal))
                {
                    _stored = null;
                    _storedKey = null;
                }
            }

            public void MarkStored(string baseKey, in PreparedCacheEntry prepared)
            {
                _removedKeys?.Remove(prepared.Entry.Key);
                _missingKeys?.Remove(prepared.Entry.Key);
                if (string.IsNullOrEmpty(prepared.Signature))
                    return;

                _stored = new RecordedVariant(prepared.Signature, prepared.Entry.Key.Substring(baseKey.Length + 1));
                _storedKey = prepared.Entry.Key;
            }

            public bool IsRemoved(string storageKey) => _removedKeys != null && _removedKeys.Contains(storageKey);

            // Holds for the current Record only: another interceptor may store the variant again and list it.
            public void MarkMissing(string storageKey) =>
                (_missingKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(storageKey);

            public bool IsMissing(string storageKey) => _missingKeys != null && _missingKeys.Contains(storageKey);

            // The variants to list, least recently stored first, or null for none: those of the record this mutation did
            // not remove or find missing, those only the index knows (the storage evicted the record, or an earlier write failed), then
            // the one this mutation stored.
            public List<RecordedVariant> Merge(string baseKey, List<RecordedVariant> indexed)
            {
                var merged = new List<RecordedVariant>((Variants?.Count ?? 0) + (indexed?.Count ?? 0) + 1);
                var listed = new HashSet<string>(StringComparer.Ordinal);
                if (_stored.HasValue)
                    listed.Add(_stored.Value.VaryKey);

                AddUnlisted(baseKey, Variants, merged, listed);
                AddUnlisted(baseKey, indexed, merged, listed);
                if (_stored.HasValue)
                    merged.Add(_stored.Value);

                return merged.Count == 0 ? null : merged;
            }

            private void AddUnlisted(
                string baseKey,
                List<RecordedVariant> source,
                List<RecordedVariant> merged,
                HashSet<string> listed)
            {
                if (source == null)
                    return;

                for (int i = 0; i < source.Count; i++)
                {
                    var storageKey = BuildStorageKey(baseKey, source[i].VaryKey);
                    if (!IsRemoved(storageKey) && !IsMissing(storageKey) && listed.Add(source[i].VaryKey))
                        merged.Add(source[i]);
                }
            }
        }

        // Null with a storage that cannot replace the record atomically: the mutation then takes the path of
        // WriteVariantRecordAsync.
        private SharedVariantRecord CreateSharedRecord()
        {
            return _metadataStorage != null ? new SharedVariantRecord() : null;
        }

        // False after a storage fault, which is logged (#462).
        private async Task<bool> TryReadSharedRecordAsync(
            string baseKey,
            SharedVariantRecord shared,
            CancellationToken cancellationToken)
        {
            try
            {
                var record = await _policy.Storage.GetAsync(BuildVariantRecordKey(baseKey), cancellationToken)
                    .ConfigureAwait(false);
                shared.SetCurrent(record, ParseVariantRecord(record));
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Variant record read failed", ex);
                return false;
            }

            await MarkMissingVariantsAsync(baseKey, shared, cancellationToken).ConfigureAwait(false);
            return true;
        }

        // Looks again, now that the record is read, for the variants a lookup found missing: one that is still missing may
        // leave the record, one that was stored again stays. Nothing is removed here, so a variant another interceptor
        // stored since the lookup is kept.
        private async Task MarkMissingVariantsAsync(
            string baseKey,
            SharedVariantRecord shared,
            CancellationToken cancellationToken)
        {
            HashSet<string> unlisted;
            lock (_indexLock)
            {
                if (!_variantIndex.TryGetValue(baseKey, out var bucket) || bucket.MissingKeys == null)
                    return;

                unlisted = new HashSet<string>(bucket.MissingKeys, StringComparer.Ordinal);
            }

            for (int i = 0; shared.Variants != null && i < shared.Variants.Count; i++)
            {
                var storageKey = BuildStorageKey(baseKey, shared.Variants[i].VaryKey);
                if (!unlisted.Remove(storageKey))
                    continue;

                try
                {
                    if (await _metadataStorage.GetMetadataAsync(storageKey, cancellationToken).ConfigureAwait(false) == null)
                        shared.MarkMissing(storageKey);
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Check of a missing variant failed; it stays listed", ex);
                }
            }

            // Keys the record no longer lists need no further check. The others are kept until then: this mutation may
            // end without writing the record.
            lock (_indexLock)
            {
                if (_variantIndex.TryGetValue(baseKey, out var bucket) && bucket.MissingKeys != null)
                {
                    bucket.MissingKeys.ExceptWith(unlisted);
                    if (bucket.MissingKeys.Count == 0)
                        bucket.MissingKeys = null;
                }
            }
        }

        // Runs inside a mutation of baseKey and brings the record up to date with it. Like WriteVariantRecordAsync it runs
        // on the background token and is best-effort; false when the record could not be replaced.
        private async Task<bool> ReplaceSharedRecordAsync(string baseKey, SharedVariantRecord shared)
        {
            var written = false;
            try
            {
                for (int attempt = 0; attempt < MaxSharedRecordAttempts && !written; attempt++)
                {
                    if (!shared.IsCurrent)
                    {
                        if (!await TryReadSharedRecordAsync(baseKey, shared, _backgroundWorkToken).ConfigureAwait(false))
                            break;

                        await RemoveAgainAsync(baseKey, shared).ConfigureAwait(false);
                    }

                    var variants = shared.Merge(baseKey, GetIndexedVariants(baseKey));
                    if (variants == null && shared.Record == null)
                    {
                        written = true;
                        break;
                    }

                    var replacement = variants == null
                        ? null
                        : BuildVariantRecord(baseKey, variants, eTag: Guid.NewGuid().ToString("N"));
                    written = await _metadataStorage
                        .TryReplaceAsync(BuildVariantRecordKey(baseKey), shared.Record, replacement, _backgroundWorkToken)
                        .ConfigureAwait(false);
                    if (written)
                        shared.SetCurrent(replacement, variants);
                    else
                        shared.Invalidate();
                }

                if (!written)
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Variant record update failed");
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

            return written;
        }

        // The end of StorePreparedEntryCoreAsync for a shared record: stores the entry, then lists it. What must not stay is
        // removed again: a variant that is not listed, which another interceptor could not find to invalidate (RFC 9111
        // section 4.4), and an entry whose request an invalidation overtook. The time is compared after the entry is listed
        // because the invalidation of another interceptor records its time before it reads the record: it either finds the
        // entry there or is found here (#1837).
        private async Task StoreSharedEntryAsync(
            string baseKey,
            PreparedCacheEntry prepared,
            SharedVariantRecord shared,
            bool recordSynced,
            CancellationToken cancellationToken)
        {
            if (IsOvertakenByInvalidation(baseKey, prepared))
                return;

            var varied = prepared.Signature.Length != 0;
            var stored = false;
            var listed = false;
            var kept = false;
            try
            {
                await _policy.Storage
                    .SetAsync(prepared.Entry.Key, prepared.Entry, cancellationToken)
                    .ConfigureAwait(false);
                stored = true;
                shared.MarkStored(baseKey, prepared);
                var evictedVariant = RegisterStoredVariant(
                    baseKey, prepared.Signature, prepared.Entry.Key, recordSynced, out _);
                if (evictedVariant != null)
                    await RemoveEvictedVariantAsync(evictedVariant, shared).ConfigureAwait(false);

                var supersededRemoved = await RemoveSupersededVariantsAsync(baseKey, prepared.Signature, shared)
                    .ConfigureAwait(false);

                // Rewritten on every Vary store, not only when the list changes, so an LRU store keeps the record at
                // least as recent as the variant it lists.
                if (varied || evictedVariant != null || supersededRemoved)
                    listed = await ReplaceSharedRecordAsync(baseKey, shared).ConfigureAwait(false);

                kept = (listed || !varied) && !IsOvertakenByInvalidation(baseKey, prepared);
            }
            finally
            {
                if (!kept)
                    await RemoveUnkeptEntryAsync(baseKey, prepared, shared, stored).ConfigureAwait(false);
            }

            if (!kept && varied && listed)
                await ReplaceSharedRecordAsync(baseKey, shared).ConfigureAwait(false);
        }

        private bool IsOvertakenByInvalidation(string baseKey, in PreparedCacheEntry prepared)
        {
            return prepared.RequestTimeUtc.HasValue && _invalidations.Precedes(baseKey, prepared.RequestTimeUtc.Value);
        }

        // Not cancelled by dispose, which is one of the reasons to be here: the storage may outlive this interceptor.
        // Never throws. stored: SetAsync completed. After a failed or cancelled one the entry is removed only when it is
        // there nevertheless, so an entry that was stored before stays.
        private async Task RemoveUnkeptEntryAsync(
            string baseKey,
            PreparedCacheEntry prepared,
            SharedVariantRecord shared,
            bool stored)
        {
            var storageKey = prepared.Entry.Key;
            if (!stored)
            {
                try
                {
                    var current = await _metadataStorage.GetMetadataAsync(storageKey, CancellationToken.None).ConfigureAwait(false);
                    if (!IsSameStoredEntry(current, prepared.Entry))
                        return;
                }
                catch (Exception ex)
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Check after a failed store failed", ex);
                    return;
                }
            }

            if (await TryRemoveSharedVariantAsync(storageKey, shared, CancellationToken.None).ConfigureAwait(false))
                UnregisterStoredVariant(baseKey, storageKey);
        }

        // Removes one variant from storage. Best-effort (#462): after a failure, false, the variant stays listed, and the
        // mutation goes on to list what it stored.
        private async Task<bool> TryRemoveSharedVariantAsync(
            string storageKey,
            SharedVariantRecord shared,
            CancellationToken cancellationToken)
        {
            try
            {
                await _policy.Storage.RemoveAsync(storageKey, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Removal of a variant failed", ex);
                return false;
            }

            shared.MarkRemoved(storageKey);
            return true;
        }

        // The record was read again, so another interceptor may have stored a variant this mutation removed before. It may
        // leave the record only after it is removed once more.
        private async Task RemoveAgainAsync(string baseKey, SharedVariantRecord shared)
        {
            if (shared.Variants == null)
                return;

            for (int i = 0; i < shared.Variants.Count; i++)
            {
                var storageKey = BuildStorageKey(baseKey, shared.Variants[i].VaryKey);
                if (shared.IsRemoved(storageKey))
                    await _policy.Storage.RemoveAsync(storageKey, _backgroundWorkToken).ConfigureAwait(false);
            }
        }

        // The Vary variants of the bucket, least recently stored first, or null.
        private List<RecordedVariant> GetIndexedVariants(string baseKey)
        {
            lock (_indexLock)
            {
                return _variantIndex.TryGetValue(baseKey, out var bucket) ? ListVariantsUnsafe(baseKey, bucket) : null;
            }
        }

        // InvalidateBaseKeyCoreAsync for a shared record: removes storageKeys and every variant the record lists, then the
        // record. When another interceptor changed the record meanwhile, the variants it lists now are removed too. The
        // record stays when it cannot be read or a removal failed, so the next invalidation still finds what is left.
        // Returns the first failure, or null.
        private async Task<ExceptionDispatchInfo> InvalidateSharedVariantsAsync(
            string baseKey,
            HashSet<string> storageKeys,
            CancellationToken cancellationToken)
        {
            var recordKey = BuildVariantRecordKey(baseKey);
            for (int attempt = 0; attempt < MaxSharedRecordAttempts; attempt++)
            {
                ExceptionDispatchInfo failure = null;
                CacheEntry record = null;
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    record = await _policy.Storage.GetAsync(recordKey, cancellationToken).ConfigureAwait(false);
                    var recorded = ParseVariantRecord(record);
                    if (recorded != null)
                    {
                        for (int i = 0; i < recorded.Count; i++)
                            storageKeys.Add(BuildStorageKey(baseKey, recorded[i].VaryKey));
                    }
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Variant record read failed", ex);
                    failure = ExceptionDispatchInfo.Capture(ex);
                }

                var removalFailure = await RemoveInvalidatedKeysAsync(storageKeys, cancellationToken).ConfigureAwait(false);
                failure ??= removalFailure;
                if (failure != null || record == null)
                    return failure;

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (await _metadataStorage.TryReplaceAsync(recordKey, record, null, cancellationToken).ConfigureAwait(false))
                        return null;
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Invalidation removal failed", ex);
                    return ExceptionDispatchInfo.Capture(ex);
                }
            }

            TurboDiagnostics.Log("[TurboHTTP][Cache] Variant record removal was refused; the record stays");
            return null;
        }
    }
}
