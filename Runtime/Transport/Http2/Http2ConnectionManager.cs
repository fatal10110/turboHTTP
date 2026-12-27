using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Per-host HTTP/2 connection cache. Keeps up to <see cref="Http2Options.MaxConnectionsPerOrigin"/>
    /// active Http2Connections per origin (one by default, RFC 9113 Section 9.1); another opens only
    /// when every connection of the origin is saturated. Thread-safe. A cold origin is dialed once: the
    /// first request claims the dial
    /// (<see cref="ClaimOrJoinColdDial(RouteKey, out ColdDialClaim)"/>) and the
    /// others await it instead of each opening a TCP+TLS connection (#736; through a CONNECT proxy, one
    /// tunnel per origin and proxy, #1180); the per-key init lock only serializes the HTTP/2
    /// connection preface of connections that were dialed anyway.
    /// </summary>
    internal class Http2ConnectionManager : IDisposable
    {
        private readonly Http2Options _options;
        private readonly StreamingOptions _streamingOptions;
        private readonly TimeSpan _connectionIdleTimeout;

        private readonly int _maxConnectionsPerOrigin;

        // Per key, an immutable array replaced by compare-and-swap (TryUpdate / ICollection.Remove compare
        // the array by reference), so removal stays instance-exact and the read path takes no lock.
        private readonly ConcurrentDictionary<RouteKey, Http2Connection[]> _connections
            = new ConcurrentDictionary<RouteKey, Http2Connection[]>(RouteKey.Comparer.Instance);

        // Never disposed (#718): SemaphoreSlim.Dispose neither completes async waiters nor tolerates the
        // holder's later Release. Dispose only drops them; the lifetime token wakes their waiters.
        private readonly ConcurrentDictionary<RouteKey, SemaphoreSlim> _initLocks
            = new ConcurrentDictionary<RouteKey, SemaphoreSlim>(RouteKey.Comparer.Instance);

        // Cancelled first by Dispose: fails the init-lock waits and the InitializeAsync calls in flight
        // (#718). Never disposed itself, so an init racing Dispose can still link to its token.
        private readonly CancellationTokenSource _lifetimeCts = new CancellationTokenSource();

        /// <summary>Test seam: runs after a new connection's InitializeAsync, before it is published.</summary>
        internal Action AfterInitializeForTest { get; set; }

        /// <summary>Test seam: runs when GetOrCreateAsync starts to wait for another connection's SETTINGS ACK.</summary>
        internal Action WaitingForAcknowledgementForTest { get; set; }

        /// <summary>Test seam: the tuning (a virtual clock) of the connections created from here on.</summary>
        internal Http2Connection.TestTuning ConnectionTuningForTest { get; set; }

        // Per key, the claim of the one request that currently dials an extra connection for a saturated
        // origin. TryAdd is the atomic claim: only its winner gets null from GetIfExists, every other
        // request queues on the least-queued connection, so a burst opens one extra TCP+TLS handshake at
        // a time instead of one per request. Removed instance-exact by ReleaseExtraDial.
        private readonly ConcurrentDictionary<RouteKey, ExtraDialClaim> _extraDials
            = new ConcurrentDictionary<RouteKey, ExtraDialClaim>(RouteKey.Comparer.Instance);

        // Per key, the pending dial of the first request to a cold origin (no connection accepts streams,
        // #736). TryAdd is the atomic claim: its winner dials, every later request for the key awaits the
        // claim's completion instead of dialing its own TCP+TLS connection (RFC 9113 Section 9.1), then
        // looks for a connection again (HTTP/2 published) or dials itself (the dial failed or negotiated
        // another protocol). Removed instance-exact by CompleteColdDial; completed by Dispose too.
        private readonly ConcurrentDictionary<RouteKey, ColdDialClaim> _coldDials
            = new ConcurrentDictionary<RouteKey, ColdDialClaim>(RouteKey.Comparer.Instance);

        // Keys whose last cold dial negotiated another protocol than h2 (HTTP/1.1 ALPN): their requests
        // skip the cold-dial gate, so an HTTP/1.1 origin keeps dialing in parallel. A publish for the key
        // removes it; the set is cleared once it holds MaxRememberedNonHttp2Origins keys.
        private readonly ConcurrentDictionary<RouteKey, byte> _nonHttp2Origins
            = new ConcurrentDictionary<RouteKey, byte>(RouteKey.Comparer.Instance);

        private const int MaxRememberedNonHttp2Origins = 256;

        // Origins (RouteKey.Origin, whatever proxy the connection used) that answered HTTP_1_1_REQUIRED
        // (RFC 9113 Section 7, #707): the transport uses HTTP/1.1 for them while they are remembered.
        // Guarded by lock (_http11Origins); cleared when a new origin finds it full. The count is written
        // under the lock and read with Volatile.Read, so the request path takes no lock while it is 0.
        private readonly HashSet<RouteKey> _http11Origins = new HashSet<RouteKey>(RouteKey.Comparer.Instance);
        private int _http11OriginCount;

        internal const int MaxRememberedHttp11Origins = 256;

        // Connections evicted after GOAWAY that still drain in-flight streams (RFC 9113 Section 6.8).
        // Each closes itself once drained; the manager only keeps them to dispose them on its own Dispose.
        private readonly ConcurrentDictionary<Http2Connection, byte> _draining
            = new ConcurrentDictionary<Http2Connection, byte>();
        private int _disposed;

        /// <summary>
        /// A connection without open streams closes itself after <paramref name="connectionIdleTimeout"/> and
        /// leaves the manager (#717); zero, the default, keeps idle connections.
        /// </summary>
        public Http2ConnectionManager(
            Http2Options options,
            StreamingOptions streamingOptions,
            TimeSpan connectionIdleTimeout = default)
        {
            _connectionIdleTimeout = connectionIdleTimeout;
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _streamingOptions = streamingOptions ?? throw new ArgumentNullException(nameof(streamingOptions));
            _maxConnectionsPerOrigin = Math.Max(1, options.MaxConnectionsPerOrigin);
        }

        /// <summary>
        /// True when the origin of <paramref name="route"/> answered HTTP_1_1_REQUIRED on a connection of this
        /// manager, direct or through a proxy (#707): the caller neither looks for an HTTP/2 connection nor
        /// offers <c>h2</c>.
        /// </summary>
        internal bool RequiresHttp11(RouteKey route)
        {
            if (Volatile.Read(ref _http11OriginCount) == 0)
                return false;

            lock (_http11Origins)
                return _http11Origins.Contains(route.Origin);
        }

        internal void RememberHttp11Required(RouteKey route)
        {
            var origin = route.Origin;
            lock (_http11Origins)
            {
                if (_http11Origins.Count >= MaxRememberedHttp11Origins && !_http11Origins.Contains(origin))
                    _http11Origins.Clear();
                _http11Origins.Add(origin);
                Volatile.Write(ref _http11OriginCount, _http11Origins.Count);
            }
        }

        /// <summary>
        /// Get an existing alive h2 connection for this route, or null. Never claims an extra dial:
        /// null also when every connection is saturated and fewer than
        /// <see cref="Http2Options.MaxConnectionsPerOrigin"/> are open. Fast path — no async.
        /// </summary>
        public Http2Connection GetIfExists(RouteKey route)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return null;

            var connection = SelectConnection(route, out bool openAnother);
            return openAnother ? null : connection;
        }

        /// <summary>
        /// The connection a new request for this route should use, or null when the caller has to
        /// dial. When every connection is saturated and fewer than
        /// <see cref="Http2Options.MaxConnectionsPerOrigin"/> are open, only one caller at a time gets
        /// null together with <paramref name="extraDial"/>; it owns the claim and returns it through
        /// <see cref="ReleaseExtraDial"/> once its dial ended (published, lost, failed or cancelled).
        /// The others get the least-queued connection. Fast path — no async.
        /// </summary>
        public Http2Connection GetIfExists(RouteKey route, out ExtraDialClaim extraDial)
        {
            extraDial = null;
            if (Volatile.Read(ref _disposed) != 0)
                return null;

            var connection = SelectConnection(route, out bool openAnother);
            if (!openAnother || _extraDials.ContainsKey(route))
                return connection;

            var claim = new ExtraDialClaim(route);
            if (!_extraDials.TryAdd(route, claim))
                return connection;

            extraDial = claim;
            return null;
        }

        /// <summary>
        /// Returns an extra-dial claim (idempotent: <paramref name="extraDial"/> is cleared, and removal
        /// is instance-exact, so a later claim of the same key is never released by mistake).
        /// </summary>
        public void ReleaseExtraDial(ref ExtraDialClaim extraDial)
        {
            var claim = extraDial;
            extraDial = null;
            if (claim != null)
            {
                ((ICollection<KeyValuePair<RouteKey, ExtraDialClaim>>)_extraDials).Remove(
                    new KeyValuePair<RouteKey, ExtraDialClaim>(claim.Key, claim));
            }
        }

        /// <summary>
        /// After the extra dial of <paramref name="extraDial"/> failed: releases the claim and returns the
        /// connection the request would have queued on without it (the least-queued one that still
        /// accepts streams), or null when none is left.
        /// </summary>
        public Http2Connection ReleaseExtraDialAndFallBack(ref ExtraDialClaim extraDial)
        {
            var claim = extraDial;
            ReleaseExtraDial(ref extraDial);
            if (claim == null || Volatile.Read(ref _disposed) != 0)
                return null;

            return SelectConnection(claim.Key, out _);
        }

        /// <summary>True when a connection for this route accepts new streams (saturated or not).</summary>
        internal bool HasConnection(RouteKey route)
        {
            return GetAcceptingConnection(route) != null;
        }

        /// <summary>
        /// The connection a request for this route can still queue on after its own dial failed (the
        /// least-queued one that accepts streams, saturated or not), or null when none is left.
        /// </summary>
        internal Http2Connection GetAcceptingConnection(RouteKey route)
        {
            return Volatile.Read(ref _disposed) == 0 ? SelectConnection(route, out _) : null;
        }

        /// <summary>
        /// True when a request for this route neither looks for an HTTP/2 connection nor claims or awaits a dial: the
        /// origin last negotiated another protocol than h2, or requires HTTP/1.1 (#707). A published HTTP/2
        /// connection ends the first case.
        /// </summary>
        internal bool IsKnownHttp11(RouteKey route) =>
            _nonHttp2Origins.ContainsKey(route) || RequiresHttp11(route);

        /// <summary>
        /// For a request that found no connection for this route and holds no extra-dial claim, i.e.
        /// the route is cold (#736; for a tunnel the caller establishes the CONNECT tunnel, #1180). Returns
        /// null with <paramref name="coldDial"/> set when the caller is
        /// the first and dials: it owns the claim and completes it through <see cref="CompleteColdDial"/>
        /// on every path. Returns null without a claim when the origin last negotiated another protocol
        /// than h2 (an HTTP/1.1 origin dials in parallel) or the manager is disposed: the caller dials.
        /// Otherwise returns the first caller's pending dial (await it with
        /// <see cref="WaitForColdDialAsync"/>): true when the caller should look for a connection again
        /// (the dial yielded HTTP/2, or its owner was cancelled), false when it should dial itself (the
        /// dial failed or negotiated another protocol). Fast path — no async.
        /// </summary>
        public Task<bool> ClaimOrJoinColdDial(RouteKey route, out ColdDialClaim coldDial)
        {
            coldDial = null;
            if (Volatile.Read(ref _disposed) != 0)
                return null;

            if (_nonHttp2Origins.ContainsKey(route))
                return null;

            while (true)
            {
                if (_coldDials.TryGetValue(route, out var pending))
                    return pending.Completion;

                var claim = new ColdDialClaim(route);
                if (!_coldDials.TryAdd(route, claim))
                    continue;

                // Dispose may have completed the pending dials before this TryAdd: never leave a claim
                // that nothing completes.
                if (Volatile.Read(ref _disposed) != 0)
                {
                    CompleteColdDial(ref claim, ColdDialOutcome.Failed);
                    return null;
                }

                coldDial = claim;
                return null;
            }
        }

        /// <summary>
        /// Completes a cold-dial claim with the outcome of its dial and wakes the requests awaiting it
        /// (idempotent: <paramref name="coldDial"/> is cleared, and removal is instance-exact, so a later
        /// claim of the same key is never completed by mistake).
        /// </summary>
        public void CompleteColdDial(ref ColdDialClaim coldDial, ColdDialOutcome outcome)
        {
            var claim = coldDial;
            coldDial = null;
            if (claim == null)
                return;

            ((ICollection<KeyValuePair<RouteKey, ColdDialClaim>>)_coldDials).Remove(
                new KeyValuePair<RouteKey, ColdDialClaim>(claim.Key, claim));

            if (outcome == ColdDialOutcome.NotHttp2 && Volatile.Read(ref _disposed) == 0)
            {
                if (_nonHttp2Origins.Count >= MaxRememberedNonHttp2Origins)
                    _nonHttp2Origins.Clear();
                _nonHttp2Origins[claim.Key] = 0;
            }

            claim.Complete(outcome == ColdDialOutcome.Http2 || outcome == ColdDialOutcome.Abandoned);
        }

        /// <summary>
        /// Awaits a pending cold dial returned by
        /// <see cref="ClaimOrJoinColdDial(RouteKey, out ColdDialClaim)"/>; throws
        /// <see cref="OperationCanceledException"/> as soon as <paramref name="ct"/> fires (the request
        /// timeout is enforced by transport cancellation). The cancellation registration is released on
        /// every path; the pending dial itself never faults.
        /// </summary>
        internal static async Task<bool> WaitForColdDialAsync(Task<bool> pendingDial, CancellationToken ct)
        {
            if (!ct.CanBeCanceled || pendingDial.IsCompleted)
                return await pendingDial.ConfigureAwait(false);

            var cancelSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(static state => ((TaskCompletionSource<bool>)state).TrySetResult(true), cancelSignal))
            {
                var completed = await Task.WhenAny(pendingDial, cancelSignal.Task).ConfigureAwait(false);
                if (!ReferenceEquals(completed, pendingDial))
                    throw new OperationCanceledException(ct);
            }

            return await pendingDial.ConfigureAwait(false);
        }

        /// <summary>
        /// The connection a new request for <paramref name="key"/> should use, or null when none accepts
        /// new streams. With one connection allowed, the first that accepts streams. Otherwise the first
        /// with a free stream slot; when all are saturated, the least-queued one, with
        /// <paramref name="openAnother"/> set while fewer than the maximum are open. Connections that no
        /// longer accept streams are evicted on the way, so stale entries do not accumulate in long-idle
        /// sessions (a failed one is disposed, a GOAWAY'd one keeps draining its in-flight streams).
        /// </summary>
        private Http2Connection SelectConnection(RouteKey key, out bool openAnother)
        {
            openAnother = false;
            if (!_connections.TryGetValue(key, out var snapshot))
                return null;

            Http2Connection leastQueued = null;
            int leastQueuedCount = 0;
            int accepting = 0;
            for (int i = 0; i < snapshot.Length; i++)
            {
                var connection = snapshot[i];
                if (!connection.AcceptsNewStreams)
                {
                    RemoveExactAndRetire(key, connection);
                    continue;
                }

                if (_maxConnectionsPerOrigin == 1 || connection.HasFreeStreamSlot)
                    return connection;

                accepting++;
                int queued = connection.QueuedAdmissionCount;
                if (leastQueued == null || queued < leastQueuedCount)
                {
                    leastQueued = connection;
                    leastQueuedCount = queued;
                }
            }

            openAnother = leastQueued != null && accepting < _maxConnectionsPerOrigin;
            return leastQueued;
        }

        /// <summary>
        /// Get or create an h2 connection for this route, direct or through a CONNECT proxy tunnel.
        /// <paramref name="tlsStream"/> is already TLS-wrapped with h2 negotiated; this call owns it on every path.
        /// If one exists and is alive, return it (disposes the caller's tlsStream) once its peer acknowledged
        /// our SETTINGS. Otherwise, or when that connection fails first, create a new one using the provided
        /// tlsStream; that one is returned before its peer answered (#714).
        /// Prevents thundering herd via per-key locking.
        /// </summary>
        public ValueTask<Http2Connection> GetOrCreateAsync(RouteKey route, Stream tlsStream, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                tlsStream?.Dispose();
                return DisposedResult();
            }

            // Fast path: an existing connection that can take the request and has answered our preface
            var existing = SelectConnection(route, out bool openAnother);
            if (existing != null && !openAnother && existing.SettingsAcknowledged.IsCompleted)
            {
                tlsStream.Dispose();
                return new ValueTask<Http2Connection>(existing);
            }

            return new ValueTask<Http2Connection>(GetOrCreateSlowAsync(route, tlsStream, ct));
        }

        // A faulted ValueTask, never a synchronous throw, like every other failure of GetOrCreateAsync (#718).
        private static ValueTask<Http2Connection> DisposedResult() =>
            new ValueTask<Http2Connection>(Task.FromException<Http2Connection>(
                new ObjectDisposedException(nameof(Http2ConnectionManager))));

        // An init or init-lock wait that Dispose ended: a network failure of the request (CLAUDE.md
        // section 3), not an ObjectDisposedException leaking from the manager's internals (#718).
        private static UHttpException CreateDisposedDuringInitException(Exception inner) =>
            new UHttpException(new UHttpError(
                UHttpErrorType.NetworkError,
                "The HTTP/2 connection manager was disposed while the connection was being established.",
                inner));

        private async Task<Http2Connection> GetOrCreateSlowAsync(
            RouteKey key,
            Stream tlsStream,
            CancellationToken ct)
        {
            Http2Connection existing;
            Http2Connection newConnection = null;
            bool published = false;

            // The manager lifetime is linked in, so Dispose ends the lock wait and the init (#718).
            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
            var initToken = initCts.Token;

            try
            {
                // Slow path: create with per-key lock
                var initLock = _initLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
                await initLock.WaitAsync(initToken).ConfigureAwait(false);

                try
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        throw CreateDisposedDuringInitException(null);

                    // Double-check after acquiring lock (stale entries are evicted instance-exact; a
                    // draining one finishes its streams).
                    existing = SelectConnection(key, out bool openAnother);
                    while (existing != null && !openAnother)
                    {
                        if (await WaitUntilAcknowledgedAsync(existing, initToken).ConfigureAwait(false))
                        {
                            tlsStream.Dispose();
                            tlsStream = null;
                            return existing;
                        }

                        existing = SelectConnection(key, out openAnother);
                    }

                    // Create and initialize new connection (consumes tlsStream).
                    // It returns once the preface and SETTINGS are written; the server's SETTINGS and ACK
                    // are checked in the background (#714). If it fails (write error, cancellation),
                    // dispose the connection to clean up the stream + read loop.
                    // The lease was already transferred, so we own the stream.
                    newConnection = new Http2Connection(
                        tlsStream,
                        _options,
                        _streamingOptions,
                        ConnectionTuningForTest,
                        _connectionIdleTimeout);
                    tlsStream = null;
                    newConnection.IdleClosedCallback = EvictIfUnusable;
                    newConnection.Http11RequiredCallback = () => RememberHttp11Required(key);

                    await newConnection.InitializeAsync(initToken).ConfigureAwait(false);
                    newConnection.ManagerKey = key;
                    AfterInitializeForTest?.Invoke();

                    // The init lock is dropped from _initLocks after a publish, so a caller still queued
                    // on the old semaphore and one on a new semaphore can both get here: the cap is
                    // enforced by the publish itself, and the loser uses an existing connection.
                    while (!TryPublish(key, newConnection))
                    {
                        existing = SelectConnection(key, out _);
                        if (existing != null &&
                            await WaitUntilAcknowledgedAsync(existing, initToken).ConfigureAwait(false))
                        {
                            newConnection.Dispose();
                            newConnection = null;
                            return existing;
                        }
                    }

                    // Raced with Dispose (#718): it set _disposed before walking _connections, so either it
                    // saw this publish or this read sees _disposed (the CAS is a full fence on both sides).
                    if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                    {
                        TryRemoveExact(key, newConnection);
                        throw CreateDisposedDuringInitException(null);
                    }

                    published = true;
                    _nonHttp2Origins.TryRemove(key, out _);
                    return newConnection;
                }
                finally
                {
                    initLock.Release();
                    // Remove init lock after a successful publish: future callers hit the fast-path
                    // TryGetValue and never need the semaphore again. Removal prevents unbounded
                    // _initLocks growth for long-lived managers with many distinct tunnel destinations.
                    // On failure paths the semaphore is left so a retry can re-enter the slow path.
                    if (published)
                        _initLocks.TryRemove(key, out _);
                }
            }
            catch (Exception ex)
            {
                if (!published)
                {
                    newConnection?.Dispose();
                    tlsStream?.Dispose();
                }

                if (ex is OperationCanceledException &&
                    !ct.IsCancellationRequested &&
                    _lifetimeCts.IsCancellationRequested)
                {
                    throw CreateDisposedDuringInitException(ex);
                }

                throw;
            }
        }

        /// <summary>
        /// Before a caller of GetOrCreateAsync gives up its own new stream for <paramref name="existing"/>:
        /// waits until that peer acknowledged our SETTINGS. A connection is published before its peer
        /// answered (#714), so it may still turn out not to speak HTTP/2; false then, and the caller keeps
        /// its own stream. Bounded by the connection's ACK deadline.
        /// </summary>
        private Task<bool> WaitUntilAcknowledgedAsync(Http2Connection existing, CancellationToken ct)
        {
            var acknowledged = existing.SettingsAcknowledged;
            if (!acknowledged.IsCompleted)
                WaitingForAcknowledgementForTest?.Invoke();

            return WaitForColdDialAsync(acknowledged, ct);
        }

        /// <summary>
        /// Appends <paramref name="connection"/> to the entry for <paramref name="key"/> unless that would
        /// exceed <see cref="Http2Options.MaxConnectionsPerOrigin"/> connections accepting new streams.
        /// </summary>
        private bool TryPublish(RouteKey key, Http2Connection connection)
        {
            while (true)
            {
                if (!_connections.TryGetValue(key, out var current))
                {
                    if (_connections.TryAdd(key, new[] { connection }))
                        return true;

                    continue;
                }

                int accepting = 0;
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i].AcceptsNewStreams)
                        accepting++;
                }

                if (accepting >= _maxConnectionsPerOrigin)
                    return false;

                var next = new Http2Connection[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = connection;
                if (_connections.TryUpdate(key, next, current))
                    return true;
            }
        }

        /// <summary>
        /// Evicts <paramref name="connection"/>, after a failed dispatch or its idle close, when it no longer
        /// accepts new streams. Instance-exact: a newer connection published under the same key is never touched.
        /// A connection that still works (the failure was stream-scoped, RFC 9113 Section 5.4.2) stays.
        /// </summary>
        internal void EvictIfUnusable(Http2Connection connection)
        {
            if (connection == null || connection.AcceptsNewStreams)
                return;

            if (connection.ManagerKey is RouteKey key)
                RemoveExactAndRetire(key, connection);
            else if (!connection.IsAlive)
                connection.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            // First: the lock waits and inits in flight fail and dispose their own connection (#718).
            try
            {
                _lifetimeCts.Cancel();
            }
            catch { /* best effort: a linked callback threw */ }

            foreach (var kvp in _connections)
            {
                foreach (var connection in kvp.Value)
                    connection.Dispose();
            }
            _connections.Clear();

            foreach (var kvp in _draining)
            {
                kvp.Key.Dispose();
            }
            _draining.Clear();

            // Dropped, not disposed: a holder still releases its lock (#718).
            _initLocks.Clear();
            _extraDials.Clear();

            // Wake the requests awaiting a cold dial: they look again, find the manager disposed and fail
            // on their own dial. The claim owners still complete their (removed) claims, idempotently.
            foreach (var kvp in _coldDials)
                kvp.Value.Complete(true);
            _coldDials.Clear();
            _nonHttp2Origins.Clear();
        }

        /// <summary>
        /// Removes <paramref name="connection"/> only while it is still in the entry for
        /// <paramref name="key"/>, then disposes it, or, when it is draining after GOAWAY, leaves it to
        /// close itself once its in-flight streams are done.
        /// </summary>
        private void RemoveExactAndRetire(RouteKey key, Http2Connection connection)
        {
            if (!TryRemoveExact(key, connection))
                return;

            if (!connection.IsAlive || Volatile.Read(ref _disposed) != 0)
            {
                connection.Dispose();
                return;
            }

            // Prune drained or failed connections, so the set only holds connections still draining. A
            // pruned connection is disposed (idempotent): it may have failed without closing its
            // transport stream yet (#694).
            foreach (var kvp in _draining)
            {
                if (!kvp.Key.IsAlive && _draining.TryRemove(kvp.Key, out _))
                    kvp.Key.Dispose();
            }

            _draining[connection] = 0;

            // Raced with Dispose(): it may have cleared the set before the add above.
            if (Volatile.Read(ref _disposed) != 0 && _draining.TryRemove(connection, out _))
                connection.Dispose();
        }

        /// <summary>
        /// Removes exactly <paramref name="connection"/> from the entry for <paramref name="key"/>; false
        /// when another caller removed it first. Only one caller can win, so it is retired once.
        /// </summary>
        private bool TryRemoveExact(RouteKey key, Http2Connection connection)
        {
            while (true)
            {
                if (!_connections.TryGetValue(key, out var current))
                    return false;

                int index = -1;
                for (int i = 0; i < current.Length; i++)
                {
                    if (ReferenceEquals(current[i], connection))
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                    return false;

                if (current.Length == 1)
                {
                    var entry = new KeyValuePair<RouteKey, Http2Connection[]>(key, current);
                    if (((ICollection<KeyValuePair<RouteKey, Http2Connection[]>>)_connections).Remove(entry))
                        return true;

                    continue;
                }

                var next = new Http2Connection[current.Length - 1];
                Array.Copy(current, 0, next, 0, index);
                Array.Copy(current, index + 1, next, index, current.Length - index - 1);
                if (_connections.TryUpdate(key, next, current))
                    return true;
            }
        }

        /// <summary>
        /// The right to dial one extra connection for a saturated origin; see
        /// <see cref="GetIfExists(RouteKey, out ExtraDialClaim)"/>.
        /// </summary>
        internal sealed class ExtraDialClaim
        {
            internal ExtraDialClaim(RouteKey key)
            {
                Key = key;
            }

            internal RouteKey Key { get; }
        }

        /// <summary>How the dial of a <see cref="ColdDialClaim"/> ended.</summary>
        internal enum ColdDialOutcome
        {
            /// <summary>An HTTP/2 connection was published (or found): waiters look again.</summary>
            Http2,

            /// <summary>The dial negotiated another protocol (HTTP/1.1): waiters dial themselves.</summary>
            NotHttp2,

            /// <summary>The dial failed: waiters dial themselves (RFC 9113 Section 9.1 still applies).</summary>
            Failed,

            /// <summary>The owner was cancelled or timed out: waiters look again, one claims a new dial.</summary>
            Abandoned
        }

        /// <summary>
        /// The right to dial the first connection of a cold origin (or tunnel key); see
        /// <see cref="ClaimOrJoinColdDial(RouteKey, out ColdDialClaim)"/>.
        /// </summary>
        internal sealed class ColdDialClaim
        {
            private readonly TaskCompletionSource<bool> _completion =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal ColdDialClaim(RouteKey key)
            {
                Key = key;
            }

            internal RouteKey Key { get; }

            /// <summary>True: look for a connection again; false: dial yourself.</summary>
            internal Task<bool> Completion => _completion.Task;

            internal void Complete(bool lookAgain)
            {
                _completion.TrySetResult(lookAgain);
            }
        }
    }
}
