using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.RateLimit
{
    /// <summary>
    /// Limits concurrent operations on a per-host basis using semaphores.
    /// Also enforces a global concurrency limit across all hosts.
    /// Thread-safe and disposable.
    /// <para><b>Leases:</b> <see cref="AcquireLeaseAsync(string, CancellationToken)"/> returns the
    /// permit as an <see cref="IDisposable"/> lease; disposing it releases the per-host and the global
    /// permit exactly once, however often it is disposed. A failed or cancelled acquire returns no lease
    /// and holds nothing. The older <see cref="AcquireAsync"/> / <see cref="Release"/> pair still works
    /// but is obsolete: it identifies the permit only by its host key (#509, #1492).</para>
    /// <para>Host entries are reference-counted: an entry is pinned from the moment an acquire looks it
    /// up until its release (or the failed acquire) unpins it, and only unpinned entries are evicted. A
    /// release therefore always returns its permit to the same semaphore it was taken from, and two
    /// semaphores never exist for one host at the same time (#73).</para>
    /// <para><b>Release accounting:</b> each host entry counts the permits it holds. A
    /// <see cref="Release"/> without a matching successful <see cref="AcquireAsync"/> (a double
    /// release, a release after a failed or cancelled acquire, an unknown host) is a no-op, so the
    /// per-host and global limits never exceed their configured values (#509).</para>
    /// <para><b>Waiting:</b> by default a permit wait is unbounded, and the request
    /// <see cref="UHttpRequest.Timeout"/> does not cover it (the timeout starts in the transport, after
    /// the permit). Build the limiter with
    /// <see cref="ConcurrencyLimiter(int, int, int, TimeSpan)"/> to bound the number of waiters
    /// (<see cref="UHttpErrorType.LimitExceeded"/>) and the wait itself
    /// (<see cref="UHttpErrorType.Timeout"/>); a <see cref="ConcurrencyInterceptor"/> then also ends a
    /// request's permit wait at that request's own <see cref="UHttpRequest.Timeout"/> (#506).</para>
    /// </summary>
    public sealed class ConcurrencyLimiter : IDisposable
    {
        internal const int MaxHostSemaphoreEntries = 1024;

        // Owned by _hostLock: the dictionary and every HostEntry.RefCount.
        private readonly object _hostLock = new object();
        private readonly Dictionary<string, HostEntry> _hostSemaphores
            = new Dictionary<string, HostEntry>(StringComparer.OrdinalIgnoreCase);

        private readonly SemaphoreSlim _globalSemaphore;
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private readonly int _maxConnectionsPerHost;
        private readonly int _maxQueueLength;
        private readonly TimeSpan _maxWait;
        private int _disposing;
        private int _activeOperations;
        private int _disposed;

        // Acquire calls currently waiting for a permit (not admitted on the synchronous path).
        // Interlocked only.
        private int _queuedWaiters;

        /// <summary>
        /// Maximum concurrent connections allowed per host.
        /// </summary>
        public int MaxConnectionsPerHost => _maxConnectionsPerHost;

        /// <summary>
        /// Maximum total concurrent connections across all hosts.
        /// </summary>
        public int MaxTotalConnections { get; }

        /// <summary>
        /// Maximum number of acquire calls (<see cref="AcquireLeaseAsync(string, CancellationToken)"/>)
        /// that may wait for a permit at once, across all hosts; 0 means unbounded (the default). A call
        /// that would exceed it fails at once with a <see cref="UHttpException"/> of type
        /// <see cref="UHttpErrorType.LimitExceeded"/>. Calls admitted without waiting do not count.
        /// </summary>
        public int MaxQueueLength => _maxQueueLength;

        /// <summary>
        /// Longest time an acquire call (<see cref="AcquireLeaseAsync(string, CancellationToken)"/>)
        /// waits for its per-host and global permits; <see cref="Timeout.InfiniteTimeSpan"/> means
        /// unbounded (the default). A wait that runs out fails with a <see cref="UHttpException"/> of
        /// type <see cref="UHttpErrorType.Timeout"/> and holds no permit.
        /// </summary>
        public TimeSpan MaxWait => _maxWait;

        /// <summary>Number of acquire calls currently waiting for a permit.</summary>
        internal int QueuedWaiters => Volatile.Read(ref _queuedWaiters);

        /// <summary>
        /// Creates a new concurrency limiter.
        /// </summary>
        /// <param name="maxConnectionsPerHost">Maximum concurrent connections per host. Default 6 (matching browser behavior).</param>
        /// <param name="maxTotalConnections">Maximum total concurrent connections. Default 64.</param>
        /// <exception cref="ArgumentOutOfRangeException">Either parameter is less than 1.</exception>
        public ConcurrencyLimiter(int maxConnectionsPerHost = 6, int maxTotalConnections = 64)
        {
            if (maxConnectionsPerHost < 1)
                throw new ArgumentOutOfRangeException(nameof(maxConnectionsPerHost), maxConnectionsPerHost,
                    "Must be at least 1.");
            if (maxTotalConnections < 1)
                throw new ArgumentOutOfRangeException(nameof(maxTotalConnections), maxTotalConnections,
                    "Must be at least 1.");

            _maxConnectionsPerHost = maxConnectionsPerHost;
            MaxTotalConnections = maxTotalConnections;
            _maxWait = Timeout.InfiniteTimeSpan;
            _globalSemaphore = new SemaphoreSlim(maxTotalConnections, maxTotalConnections);
        }

        /// <summary>
        /// Creates a concurrency limiter whose permit waits are bounded (#506).
        /// </summary>
        /// <param name="maxConnectionsPerHost">Maximum concurrent connections per host.</param>
        /// <param name="maxTotalConnections">Maximum total concurrent connections.</param>
        /// <param name="maxQueueLength">Maximum number of calls waiting for a permit at once, across all
        /// hosts (see <see cref="MaxQueueLength"/>); 0 means unbounded.</param>
        /// <param name="maxWait">Longest permit wait (see <see cref="MaxWait"/>), or
        /// <see cref="Timeout.InfiniteTimeSpan"/> for no bound.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConnectionsPerHost"/> or
        /// <paramref name="maxTotalConnections"/> is less than 1, <paramref name="maxQueueLength"/> is
        /// negative, or <paramref name="maxWait"/> is neither <see cref="Timeout.InfiniteTimeSpan"/> nor
        /// between 1 millisecond and <see cref="int.MaxValue"/> milliseconds.</exception>
        public ConcurrencyLimiter(int maxConnectionsPerHost, int maxTotalConnections, int maxQueueLength, TimeSpan maxWait)
            : this(maxConnectionsPerHost, maxTotalConnections)
        {
            if (maxQueueLength < 0)
                throw new ArgumentOutOfRangeException(nameof(maxQueueLength), maxQueueLength,
                    "Must be 0 (unbounded) or more.");
            if (maxWait != Timeout.InfiniteTimeSpan &&
                (maxWait < TimeSpan.FromMilliseconds(1) || maxWait.TotalMilliseconds > int.MaxValue))
            {
                throw new ArgumentOutOfRangeException(nameof(maxWait), maxWait,
                    "Must be Timeout.InfiniteTimeSpan or between 1 ms and int.MaxValue ms.");
            }

            _maxQueueLength = maxQueueLength;
            _maxWait = maxWait;
        }

        /// <summary>
        /// Acquire a concurrency permit for the given host.
        /// Blocks asynchronously until both a per-host and global permit are available. The per-host
        /// permit is taken first, so waiters queued behind a saturated host hold no global permit.
        /// The caller MUST call <see cref="Release"/> when the operation completes.
        /// Obsolete: use <see cref="AcquireLeaseAsync(string, CancellationToken)"/> and dispose the lease,
        /// which cannot release another caller's permit however often it is disposed (#509, #1492).
        /// The wait is bounded only when <see cref="MaxQueueLength"/> or <see cref="MaxWait"/> is set.
        /// </summary>
        /// <param name="host">The host key (typically hostname or host:port).</param>
        /// <param name="cancellationToken">Token to cancel the wait.</param>
        /// <exception cref="ObjectDisposedException">The limiter has been disposed.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="host"/> is null.</exception>
        /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
        /// <exception cref="UHttpException"><see cref="UHttpErrorType.LimitExceeded"/>: the call would
        /// wait while <see cref="MaxQueueLength"/> calls already wait. <see cref="UHttpErrorType.Timeout"/>:
        /// no permit within <see cref="MaxWait"/>.</exception>
        [Obsolete("AcquireAsync returns nothing that ties the permit to this call, so it can only be given back " +
            "with the obsolete Release(string). Use AcquireLeaseAsync and dispose the returned lease (#1492).")]
        public async Task AcquireAsync(string host, CancellationToken cancellationToken = default)
        {
            await AcquireCoreAsync(host, _maxWait, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Acquires a concurrency permit for the given host and returns it as a lease (#509).
        /// Waits asynchronously until both are available: the per-host permit first, so waiters queued
        /// behind a saturated host hold no global permit, then the global one. The wait is bounded only
        /// when <see cref="MaxQueueLength"/> or <see cref="MaxWait"/> is set.
        /// Disposing the lease releases the per-host and the global permit exactly once; later
        /// <see cref="IDisposable.Dispose"/> calls do nothing, and disposing it after the limiter itself
        /// was disposed does not throw. A failed or cancelled call returns no lease and holds no permit.
        /// </summary>
        /// <example>
        /// <code>
        /// using (await limiter.AcquireLeaseAsync("api.example.com", ct))
        /// {
        ///     // at most MaxConnectionsPerHost of these run per host, MaxTotalConnections in total
        /// }
        /// </code>
        /// </example>
        /// <param name="host">The host key (typically hostname or host:port), compared case-insensitively.</param>
        /// <param name="cancellationToken">Token to cancel the wait.</param>
        /// <returns>The lease holding the permit; dispose it when the operation completes.</returns>
        /// <exception cref="ObjectDisposedException">The limiter has been disposed.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="host"/> is null.</exception>
        /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
        /// <exception cref="UHttpException"><see cref="UHttpErrorType.LimitExceeded"/>: the call would
        /// wait while <see cref="MaxQueueLength"/> calls already wait. <see cref="UHttpErrorType.Timeout"/>:
        /// no permit within <see cref="MaxWait"/>.</exception>
        public async Task<IDisposable> AcquireLeaseAsync(string host, CancellationToken cancellationToken = default)
        {
            var entry = await AcquireCoreAsync(host, _maxWait, cancellationToken).ConfigureAwait(false);
            return new Lease(this, entry);
        }

        /// <summary>
        /// Acquires a permit as <see cref="AcquireLeaseAsync(string, CancellationToken)"/> does; the
        /// lease's <see cref="Lease.Dispose"/> releases it exactly once (#509). With <see cref="MaxWait"/> set,
        /// the wait also ends at <paramref name="requestTimeout"/> when that is shorter (#506).
        /// </summary>
        internal async ValueTask<Lease> AcquireLeaseAsync(string host, TimeSpan requestTimeout,
            CancellationToken cancellationToken)
        {
            var entry = await AcquireCoreAsync(host, EffectiveWait(requestTimeout), cancellationToken)
                .ConfigureAwait(false);
            return new Lease(this, entry);
        }

        // Without a configured MaxWait the permit wait stays unbounded (the documented default); with
        // one, a request never waits for a permit longer than its own Timeout either.
        private TimeSpan EffectiveWait(TimeSpan requestTimeout)
        {
            if (_maxWait == Timeout.InfiniteTimeSpan)
                return Timeout.InfiniteTimeSpan;
            if (requestTimeout <= TimeSpan.Zero || requestTimeout >= _maxWait)
                return _maxWait;
            return requestTimeout < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : requestTimeout;
        }

        private async ValueTask<HostEntry> AcquireCoreAsync(string host, TimeSpan maxWait,
            CancellationToken cancellationToken)
        {
            if (host == null)
                throw new ArgumentNullException(nameof(host));

            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();

            Interlocked.Increment(ref _activeOperations);

            bool globalAcquired = false;
            bool hostAcquired = false;
            bool queued = false;
            bool waitBounded = false;
            HostEntry hostEntry = null;

            try
            {
                if (IsDisposingOrDisposed())
                    throw new ObjectDisposedException(nameof(ConcurrencyLimiter));

                // Per-host permit first, global second: a waiter queued behind a saturated host holds
                // nothing global, so requests to idle hosts are still admitted (#508). A waiter that
                // holds a host permit while waiting for a global one only delays its own host.
                hostEntry = PinHostEntry(host);

                // Synchronous path: no waiter queue and no timer when both permits are free. A
                // SemaphoreSlim with queued waiters has no free count, so this never overtakes them.
                hostAcquired = hostEntry.Semaphore.Wait(0, cancellationToken);
                if (hostAcquired)
                    globalAcquired = _globalSemaphore.Wait(0, cancellationToken);

                if (!globalAcquired)
                {
                    EnterQueue();
                    queued = true;

                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken, _disposeCts.Token);
                    if (maxWait != Timeout.InfiniteTimeSpan)
                    {
                        waitBounded = true;
                        linkedCts.CancelAfter(maxWait);
                    }

                    if (!hostAcquired)
                    {
                        await hostEntry.Semaphore.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                        hostAcquired = true;
                    }

                    await _globalSemaphore.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                    globalAcquired = true;
                }

                lock (_hostLock)
                    hostEntry.Held++;

                return hostEntry;
            }
            catch (Exception ex)
            {
                // If the global acquire fails/cancels after the host acquire, release the host permit.
                // The entry is still pinned (unpinned in finally), so it cannot have been evicted, and
                // this operation still counts in _activeOperations, so it has not been disposed.
                if (hostAcquired && !globalAcquired)
                {
                    try
                    {
                        hostEntry.Semaphore.Release();
                    }
                    catch (ObjectDisposedException) when (IsDisposingOrDisposed())
                    {
                        // Disposer owns semaphore lifetime once shutdown starts.
                    }
                }

                // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                // caught by a later one (#320).
                if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    if (IsDisposingOrDisposed())
                        throw new ObjectDisposedException(nameof(ConcurrencyLimiter));

                    if (waitBounded)
                    {
                        throw new UHttpException(new UHttpError(UHttpErrorType.Timeout,
                            "No concurrency permit became available within " +
                            ((long)maxWait.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                            " ms.", ex));
                    }
                }

                throw;
            }
            finally
            {
                if (queued)
                    Interlocked.Decrement(ref _queuedWaiters);

                // Failed acquires still consume an active-operation slot that must be released.
                if (!globalAcquired)
                {
                    if (hostEntry != null)
                        UnpinHostEntry(hostEntry);
                    EndOperation();
                }
            }
        }

        private void EnterQueue()
        {
            int queued = Interlocked.Increment(ref _queuedWaiters);
            if (_maxQueueLength == 0 || queued <= _maxQueueLength)
                return;

            Interlocked.Decrement(ref _queuedWaiters);
            throw new UHttpException(new UHttpError(UHttpErrorType.LimitExceeded,
                "Concurrency permit queue is full (" +
                _maxQueueLength.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                " waiting)."));
        }

        /// <summary>
        /// Release a concurrency permit for the given host.
        /// Must be called exactly once per successful <see cref="AcquireAsync"/> call.
        /// The permit goes back to the host semaphore it was acquired from, even when other hosts
        /// have churned through the entry cache in between. A release while the host holds no permit
        /// (double release, failed or cancelled acquire, unknown host) does nothing (#509); because the
        /// host key is shared, an extra release while other permits of the host are held still frees
        /// one of them early. Use <see cref="AcquireLeaseAsync(string, CancellationToken)"/> and dispose
        /// the lease instead.
        /// </summary>
        /// <param name="host">The host key used in the corresponding <see cref="AcquireAsync"/> call.</param>
        /// <exception cref="ArgumentNullException"><paramref name="host"/> is null.</exception>
        [Obsolete("Release(string) identifies the permit only by its host key, so an extra call frees another " +
            "caller's permit of that host. Use AcquireLeaseAsync and dispose the returned lease (#509).")]
        public void Release(string host)
        {
            if (host == null)
                throw new ArgumentNullException(nameof(host));

            HostEntry entry;
            lock (_hostLock)
            {
                // A held permit pins its entry and a pinned entry is never evicted, so the entry of a
                // held permit is still here; no entry or no held permit means nothing to release.
                if (!_hostSemaphores.TryGetValue(host, out entry) || !TryTakeHeld_NoLock(entry))
                    return;
            }

            ReleaseTaken(entry);
        }

        // Owned by _hostLock.
        private static bool TryTakeHeld_NoLock(HostEntry entry)
        {
            if (entry.Held == 0)
                return false;

            entry.Held--;
            return true;
        }

        private void ReleaseHeld(HostEntry entry)
        {
            lock (_hostLock)
            {
                if (!TryTakeHeld_NoLock(entry))
                    return;
            }

            ReleaseTaken(entry);
        }

        // Returns one permit taken from entry.Held: the host permit, the pin, the global permit and the
        // active-operation slot, each exactly once.
        private void ReleaseTaken(HostEntry entry)
        {
            try
            {
                try
                {
                    entry.Semaphore.Release();
                }
                finally
                {
                    UnpinHostEntry(entry);
                }
            }
            catch (ObjectDisposedException) when (IsDisposingOrDisposed())
            {
                // Disposal race: semaphore already torn down.
            }
            finally
            {
                try
                {
                    _globalSemaphore.Release();
                }
                catch (ObjectDisposedException) when (IsDisposingOrDisposed())
                {
                    // Disposal race: semaphore already torn down.
                }

                EndOperation();
            }
        }

        /// <summary>
        /// Disposes all semaphores. Outstanding <see cref="AcquireAsync"/> and
        /// <see cref="AcquireLeaseAsync(string, CancellationToken)"/> calls will throw
        /// <see cref="ObjectDisposedException"/>; permits still held are released by their lease (or
        /// <see cref="Release"/>), which does not throw after disposal.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposing, 1, 0) != 0)
                return;

            _disposeCts.Cancel();
            TryFinalizeDispose();
        }

        private void ThrowIfDisposed()
        {
            if (IsDisposingOrDisposed())
                throw new ObjectDisposedException(nameof(ConcurrencyLimiter));
        }

        private bool IsDisposingOrDisposed()
        {
            return Volatile.Read(ref _disposing) != 0 || Volatile.Read(ref _disposed) != 0;
        }

        private void EndOperation()
        {
            int remaining = Interlocked.Decrement(ref _activeOperations);
            if (remaining < 0)
            {
                Interlocked.Exchange(ref _activeOperations, 0);
                remaining = 0;
            }

            if (remaining == 0)
                TryFinalizeDispose();
        }

        /// <summary>Free global permits, for tests.</summary>
        internal int AvailableGlobalPermits => _globalSemaphore.CurrentCount;

        /// <summary>Pin count and free permits of a cached host entry (-1, -1 when absent), for tests.</summary>
        internal void GetHostStateForTest(string host, out int refCount, out int availablePermits)
        {
            lock (_hostLock)
            {
                if (_hostSemaphores.TryGetValue(host, out var entry))
                {
                    refCount = entry.RefCount;
                    availablePermits = entry.Semaphore.CurrentCount;
                    return;
                }
            }

            refCount = -1;
            availablePermits = -1;
        }

        /// <summary>Number of cached host entries (pinned or idle), for tests.</summary>
        internal int HostEntryCount
        {
            get
            {
                lock (_hostLock)
                    return _hostSemaphores.Count;
            }
        }

        private HostEntry PinHostEntry(string host)
        {
            lock (_hostLock)
            {
                if (!_hostSemaphores.TryGetValue(host, out var entry))
                {
                    entry = new HostEntry(new SemaphoreSlim(_maxConnectionsPerHost, _maxConnectionsPerHost));
                    _hostSemaphores.Add(host, entry);
                }

                entry.RefCount++;
                return entry;
            }
        }

        private void UnpinHostEntry(HostEntry entry)
        {
            List<SemaphoreSlim> evicted = null;
            lock (_hostLock)
            {
                entry.RefCount--;
                if (_hostSemaphores.Count > MaxHostSemaphoreEntries)
                    evicted = EvictIdleHostEntries_NoLock();
            }

            if (evicted == null)
                return;

            // Unpinned entries have no waiter and no permit holder: nobody can reach them again.
            for (int i = 0; i < evicted.Count; i++)
                evicted[i].Dispose();
        }

        private List<SemaphoreSlim> EvictIdleHostEntries_NoLock()
        {
            List<string> idleHosts = null;
            foreach (var kvp in _hostSemaphores)
            {
                if (kvp.Value.RefCount == 0)
                    (idleHosts ??= new List<string>()).Add(kvp.Key);
            }

            if (idleHosts == null)
                return null;

            var evicted = new List<SemaphoreSlim>(idleHosts.Count);
            for (int i = 0; i < idleHosts.Count; i++)
            {
                if (_hostSemaphores.TryGetValue(idleHosts[i], out var entry))
                {
                    _hostSemaphores.Remove(idleHosts[i]);
                    evicted.Add(entry.Semaphore);
                }
            }

            return evicted;
        }

        private void TryFinalizeDispose()
        {
            if (Volatile.Read(ref _disposing) == 0 || Volatile.Read(ref _activeOperations) != 0)
                return;

            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            _globalSemaphore.Dispose();

            lock (_hostLock)
            {
                foreach (var kvp in _hostSemaphores)
                {
                    kvp.Value.Semaphore.Dispose();
                }

                _hostSemaphores.Clear();
            }

            _disposeCts.Dispose();
        }

        internal sealed class HostEntry
        {
            public HostEntry(SemaphoreSlim semaphore)
            {
                Semaphore = semaphore;
            }

            public SemaphoreSlim Semaphore { get; }

            // Acquirers between lookup and release/failed acquire. Guarded by _hostLock.
            public int RefCount;

            // Permits taken by successful acquires and not yet released (<= RefCount). Guarded by
            // _hostLock.
            public int Held;
        }

        /// <summary>
        /// One acquired permit (#509). <see cref="Dispose"/> releases the host permit, the global permit
        /// and the pin exactly once, however often it is called.
        /// </summary>
        internal sealed class Lease : IDisposable
        {
            private readonly ConcurrencyLimiter _owner;
            private readonly HostEntry _entry;
            private int _released;

            internal Lease(ConcurrencyLimiter owner, HostEntry entry)
            {
                _owner = owner;
                _entry = entry;
            }

            /// <summary>Releases the permit; later calls do nothing.</summary>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;

                _owner.ReleaseHeld(_entry);
            }
        }
    }
}
