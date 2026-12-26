using System;
using System.Collections.Generic;
using System.Threading;
using TurboHTTP.Core;

namespace TurboHTTP.RateLimit
{
    /// <summary>
    /// The buckets of one policy by host and route, at most <see cref="MaxTrackedBuckets"/> of them plus a shared one.
    /// </summary>
    /// <remarks>
    /// Only idle buckets are evicted: a full bucket without a pause equals a new one, so its host loses and gains
    /// nothing. While all of them are in use, keys without a bucket share <see cref="_shared"/>, and a bucket created
    /// later starts as a copy of it, so a key that was limited there does not get a fresh full bucket either.
    /// </remarks>
    internal sealed class TokenBucketStore
    {
        internal const int MaxTrackedBuckets = 1024;

        // Owns _entries, _idleKeys and every increment of Entry.Pins (except under a global policy, see Pin).
        private readonly object _gate = new object();
        private readonly Dictionary<Key, Entry> _entries = new Dictionary<Key, Entry>(KeyComparer.Instance);
        private readonly List<Key> _idleKeys = new List<Key>();
        private readonly int _maxTracked;

        // The only bucket of a global policy; the overflow bucket of the others.
        private readonly Entry _shared;

        internal TokenBucketStore(RateLimitPolicy policy, RateLimitClock clock, int maxTracked = MaxTrackedBuckets)
        {
            _shared = new Entry(new TokenBucket(policy.MaxRequests, policy.TimeWindow, clock));
            _maxTracked = maxTracked;
        }

        internal int Count
        {
            get
            {
                lock (_gate)
                    return _entries.Count;
            }
        }

        /// <summary>
        /// Returns the bucket of <paramref name="key"/> and keeps it from being evicted until <see cref="Unpin"/>.
        /// Nothing a caller does to an unpinned bucket is certain to be seen by the next request.
        /// </summary>
        internal Entry Pin(in Key key)
        {
            if (key.IsGlobal)
            {
                // The one bucket of a global policy: never evicted or copied, so its pins need no lock.
                Interlocked.Increment(ref _shared.Pins);
                return _shared;
            }

            lock (_gate)
            {
                if (!_entries.TryGetValue(key, out var entry))
                {
                    // A pinned shared bucket may be about to lose a token to this very key: a copy would miss that.
                    if (Volatile.Read(ref _shared.Pins) != 0 || (_entries.Count >= _maxTracked && !EvictIdle_NoLock()))
                    {
                        entry = _shared;
                    }
                    else
                    {
                        entry = new Entry(_shared.Bucket.Copy());
                        _entries.Add(key, entry);
                    }
                }

                Interlocked.Increment(ref entry.Pins);
                return entry;
            }
        }

        // Outside the lock: the full fence makes the caller's changes to the bucket visible to an eviction that sees 0.
        internal void Unpin(Entry entry) => Interlocked.Decrement(ref entry.Pins);

        internal void Clear()
        {
            lock (_gate)
                _entries.Clear();
        }

        private bool EvictIdle_NoLock()
        {
            foreach (var pair in _entries)
            {
                if (Volatile.Read(ref pair.Value.Pins) == 0 && pair.Value.Bucket.IsIdle)
                    _idleKeys.Add(pair.Key);
            }

            bool any = _idleKeys.Count > 0;
            for (int i = 0; i < _idleKeys.Count; i++)
                _entries.Remove(_idleKeys[i]);
            _idleKeys.Clear();
            return any;
        }

        internal sealed class Entry
        {
            internal readonly TokenBucket Bucket;

            // Callers that hold this entry. Interlocked; incremented under the store's lock.
            internal int Pins;

            internal Entry(TokenBucket bucket)
            {
                Bucket = bucket;
            }
        }

        /// <summary>Host, port and route; a part the policy does not use is null (or 0).</summary>
        internal readonly struct Key
        {
            internal readonly string Host;
            internal readonly int Port;
            internal readonly string Route;

            private Key(string host, int port, string route)
            {
                Host = host;
                Port = port;
                Route = route;
            }

            internal bool IsGlobal => Host == null && Route == null;

            /// <summary>False when the policy's key selector exempts the request.</summary>
            internal static bool TryCreate(RateLimitPolicy policy, UHttpRequest request, out Key key)
            {
                string route = null;
                if (policy.KeySelector != null)
                {
                    route = policy.KeySelector(request);
                    if (route == null)
                    {
                        key = default;
                        return false;
                    }
                }

                // The same hosts as Uri.Authority, which ConcurrencyInterceptor uses, without building that string.
                var uri = request.Uri;
                key = policy.PerHost
                    ? new Key(uri.Host, uri.IsDefaultPort ? 0 : uri.Port, route)
                    : new Key(null, 0, route);
                return true;
            }
        }

        // Explicit, so no default comparer has to be found for the struct at run time (IL2CPP).
        internal sealed class KeyComparer : IEqualityComparer<Key>
        {
            internal static readonly KeyComparer Instance = new KeyComparer();

            public bool Equals(Key x, Key y)
            {
                return x.Port == y.Port &&
                       string.Equals(x.Host, y.Host, StringComparison.Ordinal) &&
                       string.Equals(x.Route, y.Route, StringComparison.Ordinal);
            }

            public int GetHashCode(Key key)
            {
                unchecked
                {
                    int hash = key.Host == null ? 0 : StringComparer.Ordinal.GetHashCode(key.Host);
                    hash = (hash * 397) ^ key.Port;
                    return (hash * 397) ^ (key.Route == null ? 0 : StringComparer.Ordinal.GetHashCode(key.Route));
                }
            }
        }
    }
}
