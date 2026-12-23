using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// #501: an insert into a full <see cref="MemoryCacheStorage"/> visits the entries it evicts and no other. The LRU
    /// list holds only keys, so the storage cannot look at an entry without a key lookup, which the comparer counts.
    /// </summary>
    [TestFixture]
    public sealed class MemoryCacheStorageEvictionCostTests
    {
        private const int EntryCount = 10000;
        private const int BodyBytes = 16;

        // The new key: looked up and added. The evicted one: looked up and removed.
        private const int KeyLookupsPerInsert = 4;

        [TestCase(true, TestName = "InsertAtEntryLimit_VisitsOnlyTheEvictedEntry")]
        [TestCase(false, TestName = "InsertAtSizeLimit_VisitsOnlyTheEvictedEntry")]
        public void InsertAtCapacity(bool entryLimit)
        {
            AssertAsync.Run(async () =>
            {
                var comparer = new CountingComparer();
                const long entryBytes = BodyBytes + MemoryCacheStorage.FixedMetadataBytesPerEntry;
                using var storage = entryLimit
                    ? new MemoryCacheStorage(EntryCount, long.MaxValue, comparer)
                    : new MemoryCacheStorage(int.MaxValue, EntryCount * entryBytes, comparer);
                for (int i = 0; i < EntryCount; i++)
                    await storage.SetAsync(Key(i), Entry(i));
                Assert.AreEqual(EntryCount, await storage.GetCountAsync());

                const int inserts = 1000;
                for (int i = EntryCount; i < EntryCount + inserts; i++)
                {
                    var entry = Entry(i);
                    comparer.Reset();
                    await storage.SetAsync(Key(i), entry);
                    Assert.LessOrEqual(comparer.Lookups, KeyLookupsPerInsert, "Insert " + i + " visited other entries.");
                }

                Assert.AreEqual(EntryCount, await storage.GetCountAsync());
                Assert.IsNull(await storage.GetAsync(Key(inserts - 1)), "The least recently used entries are evicted.");
                Assert.IsNotNull(await storage.GetAsync(Key(inserts)));
                Assert.IsNotNull(await storage.GetAsync(Key(EntryCount + inserts - 1)));
            });
        }

        private static string Key(int i) => "GET https://example.test/" + i + "|~";

        // Expired, so a sweep for expired entries would have something to look at.
        private static CacheEntry Entry(int i)
        {
            var cachedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return new CacheEntry(
                Key(i),
                HttpStatusCode.OK,
                new HttpHeaders(),
                new byte[BodyBytes],
                cachedAt,
                cachedAt.AddSeconds(1),
                "\"v1\"",
                null,
                null,
                null,
                null,
                null,
                false);
        }

        private sealed class CountingComparer : IEqualityComparer<string>
        {
            private int _lookups;

            internal int Lookups => Volatile.Read(ref _lookups);

            internal void Reset() => Volatile.Write(ref _lookups, 0);

            public bool Equals(string x, string y) => string.Equals(x, y, StringComparison.Ordinal);

            // A dictionary hashes the key once per lookup, add or remove.
            public int GetHashCode(string obj)
            {
                Interlocked.Increment(ref _lookups);
                return StringComparer.Ordinal.GetHashCode(obj);
            }
        }
    }
}
