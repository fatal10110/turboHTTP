using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Connection;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// Represents a single pooled TCP connection with optional TLS.
    /// </summary>
    public sealed class PooledConnection : IDisposable
    {
        private long _lastUsedTicks;
        private int _disposeFlag;

        /// <summary> Gets the raw TCP socket. </summary>
        public Socket Socket { get; }

        /// <summary> Gets the active network or TLS stream. </summary>
        /// <remarks>
        /// Use the asynchronous overloads. With <see cref="SocketIoMode.Saea"/> and
        /// <see cref="SocketIoMode.PollSelect"/> the synchronous <c>Read</c> and <c>Write</c> throw
        /// <see cref="NotSupportedException"/>.
        /// </remarks>
        public Stream Stream { get; internal set; }

        /// <summary> Gets the target hostname. </summary>
        public string Host { get; internal set; }

        /// <summary> Gets the target port. </summary>
        public int Port { get; internal set; }

        /// <summary> Gets whether this connection uses TLS. </summary>
        public bool IsSecure { get; internal set; }

        internal string PoolKey { get; private set; }

        /// <summary>
        /// Set to true when a connection is dequeued from the idle pool (previously used and returned).
        /// Used by RawSocketTransport retry-on-stale logic to distinguish fresh connections from pooled reused ones.
        /// </summary>
        public bool IsReused { get; internal set; }

        /// <summary>
        /// TLS version negotiated (e.g., "1.2", "1.3"). Null for non-TLS connections.
        /// Set after TLS handshake completes via ITlsProvider.
        /// </summary>
        public string TlsVersion { get; internal set; }

        /// <summary>
        /// Name of the TLS provider that performed the handshake (e.g., "SslStream", "BouncyCastle").
        /// Null for non-TLS connections. Useful for diagnostics.
        /// </summary>
        public string TlsProviderName { get; internal set; }

        /// <summary>
        /// The ALPN-negotiated protocol ("h2", "http/1.1", or null if no ALPN).
        /// Set after TLS handshake completes.
        /// </summary>
        public string NegotiatedAlpnProtocol { get; internal set; }

        /// <summary>
        /// Last time this connection was used. Stored as ticks for atomic access via Interlocked.
        /// </summary>
        public DateTime LastUsed
        {
            get => new DateTime(Interlocked.Read(ref _lastUsedTicks), DateTimeKind.Utc);
            internal set => Interlocked.Exchange(ref _lastUsedTicks, value.Ticks);
        }

        /// <summary>
        /// Best-effort detection of server-closed connections.
        /// MUST NOT be relied upon for correctness — the retry-on-stale mechanism
        /// in RawSocketTransport (Phase 3.4) is the true safety net.
        /// </summary>
        public bool IsAlive
        {
            get
            {
                if (Volatile.Read(ref _disposeFlag) != 0) return false;
                try
                {
                    if (Socket == null || !Socket.Connected) return false;
                    if (Stream != null && !Stream.CanRead) return false;
                    return !(Socket.Poll(0, SelectMode.SelectRead) && Socket.Available == 0);
                }
                catch (ObjectDisposedException) { return false; }
                catch (SocketException) { return false; }
            }
        }

        /// <summary>Wraps a connected socket and its (possibly TLS) stream; the connection owns both.</summary>
        /// <param name="socket">The connected socket.</param>
        /// <param name="stream">The stream over <paramref name="socket"/>; disposing it closes the socket.</param>
        /// <param name="host">Target host name.</param>
        /// <param name="port">Target port.</param>
        /// <param name="isSecure">Whether <paramref name="stream"/> is a TLS stream.</param>
        public PooledConnection(Socket socket, Stream stream, string host, int port, bool isSecure)
        {
            Socket = socket ?? throw new ArgumentNullException(nameof(socket));
            Stream = stream ?? throw new ArgumentNullException(nameof(stream));
            Host = host ?? throw new ArgumentNullException(nameof(host));
            Port = port;
            IsSecure = isSecure;
            PoolKey = TcpConnectionPool.BuildConnectionKey(host, port, isSecure);
            LastUsed = DateTime.UtcNow;
        }

        internal void UpdateTransportBinding(
            Stream stream,
            string host,
            int port,
            bool isSecure,
            string poolKey,
            string tlsVersion,
            string tlsProviderName,
            string negotiatedAlpnProtocol)
        {
            // Called only while a ConnectionLease has exclusive ownership of the connection,
            // before the lease is handed back to another consumer or returned to the pool.
            // The await boundary that publishes the lease provides the acquire/release ordering
            // for these plain field writes on supported runtimes, including IL2CPP ARM64.
            Stream = stream ?? throw new ArgumentNullException(nameof(stream));
            Host = host ?? throw new ArgumentNullException(nameof(host));
            Port = port;
            IsSecure = isSecure;
            PoolKey = string.IsNullOrEmpty(poolKey)
                ? TcpConnectionPool.BuildConnectionKey(host, port, isSecure)
                : poolKey;
            TlsVersion = tlsVersion;
            TlsProviderName = tlsProviderName;
            NegotiatedAlpnProtocol = negotiatedAlpnProtocol;
            LastUsed = DateTime.UtcNow;
        }

        /// <summary>
        /// Dispose Stream only. The base stream owns the socket (HoldingNetworkStream or
        /// SocketChannelStream) and SslStream/BouncyCastle do not leave the inner stream open, so the
        /// disposal chain handles everything: TLS stream -> base stream -> Socket. Nothing else
        /// disposes <see cref="Socket"/>: HoldingNetworkStream keeps the handle until a read pending at
        /// disposal ended (#384).
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposeFlag, 1, 0) != 0) return;
            try { Stream?.Dispose(); }
            catch { /* Best effort cleanup */ }
        }
    }

    /// <summary>
    /// Wraps a PooledConnection + semaphore reference to guarantee the per-host semaphore
    /// permit is always released, regardless of success, failure, or keep-alive status.
    /// A lease taken under a pool key override (a proxy leg) also holds a permit of the proxy
    /// endpoint's cap, given back with the per-key permit (#851).
    /// A class (not struct) to avoid copy semantics issues with mutable IDisposable.
    /// </summary>
    public sealed class ConnectionLease : IDisposable
    {
        private readonly TcpConnectionPool _pool;
        private readonly SemaphoreSlim _semaphore;
        // The proxy endpoint permit of a proxy leg (#851); null for a direct connection.
        private readonly HostPermitSemaphore _endpointPermit;
        private readonly object _lock = new object();
        private bool _released;
        private bool _disposed;
        private bool _semaphoreReleased;
        // Set by CloseWhenCancelled and taken by the call that settles the lease, both under _lock.
        // Disposed outside it: that waits for a running callback, which takes the lock itself.
        private CancellationTokenRegistration _closeRegistration;

        /// <summary> Gets the active pooled connection owned by this lease. </summary>
        public PooledConnection Connection { get; }

        internal ConnectionLease(TcpConnectionPool pool, SemaphoreSlim semaphore, PooledConnection connection)
            : this(pool, semaphore, endpointPermit: null, connection)
        {
        }

        internal ConnectionLease(
            TcpConnectionPool pool,
            SemaphoreSlim semaphore,
            HostPermitSemaphore endpointPermit,
            PooledConnection connection)
        {
            _pool = pool;
            _semaphore = semaphore;
            _endpointPermit = endpointPermit;
            Connection = connection;
        }

        /// <summary>
        /// Closes the connection and gives its permits back when <paramref name="ct"/> fires while this
        /// lease still holds the connection (at once when it already fired). The transport passes its
        /// lifetime for a response body on a pool it does not own: such a pool outlives the transport and
        /// closes nothing for it (#663). Called at most once, by the lease's current owner; the
        /// registration ends when the lease is settled, so a pooled connection is never closed by it.
        /// </summary>
        internal void CloseWhenCancelled(CancellationToken ct)
        {
            if (!ct.CanBeCanceled)
                return;

            var registration = ct.Register(static state =>
            {
                try { ((ConnectionLease)state).Dispose(); } catch { /* best effort */ }
            }, this);

            lock (_lock)
            {
                if (!_released && !_disposed)
                {
                    _closeRegistration = registration;
                    return;
                }
            }

            registration.Dispose();
        }

        // Call under _lock; the caller disposes the result outside it.
        private CancellationTokenRegistration TakeCloseRegistration()
        {
            var registration = _closeRegistration;
            _closeRegistration = default;
            return registration;
        }

        /// <summary>
        /// Transfer ownership of the underlying connection to another owner (e.g., Http2ConnectionManager).
        /// The connection will NOT be disposed or returned to the idle pool when this lease is disposed.
        /// The semaphore permit IS still released.
        /// </summary>
        public void TransferOwnership()
        {
            CancellationTokenRegistration closeRegistration;
            lock (_lock)
            {
                if (_released)
                    return;
                _released = true;
                closeRegistration = TakeCloseRegistration();
            }
            closeRegistration.Dispose();
            _pool?.UntrackLease(this);
            ReleaseSemaphoreOnce();
        }

        /// <summary>
        /// Moves the connection to another owner like <see cref="TransferOwnership"/>, but keeps the
        /// per-host permit until <see cref="Dispose"/>. An HTTP/2 dialer holds the permit until its
        /// connection is published or its preface failed, so a request waiting for that permit sees the
        /// published connection instead of dialing a redundant one (#736).
        /// </summary>
        internal void DetachConnection()
        {
            lock (_lock)
            {
                _released = true;
            }
        }

        /// <summary>
        /// Return the connection to the pool for keep-alive reuse.
        /// Calling this method both enqueues the connection for reuse and releases the semaphore permit.
        /// If not called, Dispose() will destroy the connection (and release the semaphore instead).
        /// Thread-safe: synchronized with Dispose() to prevent races on async continuations.
        /// IsAlive check is performed OUTSIDE the lock to avoid holding the lock during Socket.Poll() syscall.
        /// </summary>
        public void ReturnToPool()
        {
            PooledConnection connectionToReturn = null;
            bool shouldReturn = false;
            CancellationTokenRegistration closeRegistration = default;
            lock (_lock)
            {
                if (!_released && !_disposed)
                {
                    shouldReturn = true;
                    _released = true;
                    closeRegistration = TakeCloseRegistration();
                    connectionToReturn = Connection;
                }
            }

            if (shouldReturn)
            {
                closeRegistration.Dispose();
                _pool?.UntrackLease(this);
                try
                {
                    _pool.EnqueueConnection(connectionToReturn);
                }
                catch (ObjectDisposedException)
                {
                    // Pool/connection was disposed by a racing shutdown path.
                }

                ReleaseSemaphoreOnce();
            }
        }

        /// <summary>
        /// Releases the lease: unless ownership moved (<c>TransferOwnership</c>) or the connection was
        /// returned to the pool, the connection is closed, and the per-host permit is given back
        /// exactly once. Idempotent and thread-safe.
        /// </summary>
        public void Dispose()
        {
            CancellationTokenRegistration closeRegistration;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                closeRegistration = TakeCloseRegistration();

                if (!_released)
                {
                    Connection?.Dispose();
                }
            }
            closeRegistration.Dispose();
            _pool?.UntrackLease(this);
            // Release semaphore OUTSIDE the lock to avoid holding lock during Release().
            // Only release if not already released by TransferOwnership or ReturnToPool.
            ReleaseSemaphoreOnce();
        }

        /// <summary>
        /// Releases the semaphore permit (and the proxy endpoint permit, if any) exactly once, regardless
        /// of how many times called.
        /// </summary>
        private void ReleaseSemaphoreOnce()
        {
            lock (_lock)
            {
                if (_semaphoreReleased) return;
                _semaphoreReleased = true;
            }
            try
            {
                if (_semaphore is HostPermitSemaphore permit)
                    permit.ReleasePermit();
                else
                    _semaphore.Release();
            }
            catch (ObjectDisposedException)
            {
                // The pool never disposes its semaphores (#858); kept for a caller-supplied semaphore.
            }
            finally
            {
                _endpointPermit?.ReleasePermit();
            }
        }
    }

    /// <summary>
    /// The per-host permit semaphore of <see cref="TcpConnectionPool"/>, with a count of the requests that
    /// hold or wait for one of its permits (#856). A request takes a reference before it waits and gives it
    /// back after the permit (or its failed wait); eviction retires only an entry with no reference, and a
    /// retired entry never takes one again. So no permit of an evicted semaphore is ever held or handed out,
    /// and a key never has more than the per-host limit of holders across an old and a new semaphore.
    /// </summary>
    internal sealed class HostPermitSemaphore : SemaphoreSlim
    {
        private const int Retired = -1;

        // References (holders and waiters), or Retired. Interlocked only.
        private int _references;

        internal HostPermitSemaphore(int maxCount)
            : base(maxCount, maxCount)
        {
        }

        /// <summary>Requests holding or waiting for a permit; -1 once retired.</summary>
        internal int References => Volatile.Read(ref _references);

        /// <summary>Takes a reference unless the entry was retired by an eviction.</summary>
        internal bool TryAddReference()
        {
            while (true)
            {
                int current = Volatile.Read(ref _references);
                if (current == Retired)
                    return false;
                if (Interlocked.CompareExchange(ref _references, current + 1, current) == current)
                    return true;
            }
        }

        /// <summary>Gives back a reference taken by <see cref="TryAddReference"/> whose wait got no permit.</summary>
        internal void RemoveReference()
        {
            Interlocked.Decrement(ref _references);
        }

        /// <summary>Marks an unreferenced entry retired; false while any request holds or waits for a permit.</summary>
        internal bool TryRetire()
        {
            return Interlocked.CompareExchange(ref _references, Retired, 0) == 0;
        }

        /// <summary>
        /// Returns a held permit, then its reference: the entry stays unevictable until the permit is back.
        /// </summary>
        internal void ReleasePermit()
        {
            try
            {
                Release();
            }
            finally
            {
                RemoveReference();
            }
        }
    }

    /// <summary>
    /// Thread-safe TCP connection pool keyed by host:port:secure.
    /// Manages idle connection reuse, per-host concurrency limits, TLS handshake delegation,
    /// and DNS resolution with timeout.
    /// Uses Happy Eyeballs dual-stack connection racing (RFC 8305) with IPv6 preference
    /// and staggered fallback to IPv4 for broken dual-stack networks.
    /// The per-host limit holds under eviction: only a per-host semaphore no request holds or waits on is
    /// evicted (<see cref="HostPermitSemaphore"/>, #856). The idle scavenger references the pool weakly and
    /// runs only while idle connections exist, so an undisposed, unreferenced pool is collectable (#849).
    /// A connection acquired under a pool key override (a proxy connection or CONNECT tunnel) counts its
    /// per-host permit under that key, so each origin behind a proxy has its own
    /// <c>maxConnectionsPerHost</c>, and also takes a permit of the proxy endpoint's separate cap:
    /// 32 connections per proxy endpoint (the browser convention), or <c>maxConnectionsPerHost</c> when
    /// that is larger (#851).
    /// </summary>
    public sealed class TcpConnectionPool : IDisposable
    {
        private const int MaxSemaphoreEntries = 1000;

        /// <summary>
        /// Connections one proxy endpoint carries across all pool key overrides (tunnels to every origin),
        /// unless <c>maxConnectionsPerHost</c> is larger (#851). Browsers cap a proxy at 32 sockets.
        /// </summary>
        internal const int DefaultMaxConnectionsPerProxy = 32;

        internal static string BuildConnectionKey(string host, int port, bool secure)
        {
            return $"{host}:{port}:{(secure ? "s" : string.Empty)}";
        }

        /// <summary>
        /// The permit key of a proxy endpoint's cap (#851): distinct from every per-host key, so a direct
        /// connection to the proxy host never counts against it.
        /// </summary>
        internal static string BuildProxyEndpointPermitKey(string host, int port, bool secure)
        {
            return "proxy|" + BuildConnectionKey(host, port, secure);
        }

        // The key strings of (host, port, secure), each built once instead of per acquire (#823). The second pair
        // element carries only the secure flag, as its port.
        private readonly EndpointPairKeyCache _connectionKeys = new EndpointPairKeyCache(
            static (host, port, _, secure) => BuildConnectionKey(host, port, secure != 0));
        private readonly EndpointPairKeyCache _proxyEndpointPermitKeys = new EndpointPairKeyCache(
            static (host, port, _, secure) => BuildProxyEndpointPermitKey(host, port, secure != 0));

        private readonly int _maxConnectionsPerHost;
        private readonly int _maxConnectionsPerProxy;
        private readonly TimeSpan _connectionIdleTimeout;

        /// <summary>
        /// <see cref="ConnectionPoolOptions.ConnectionIdleTimeout"/> of this pool; the transport's HTTP/2
        /// connections, which leave the pool when they are created, use it too (#717).
        /// </summary>
        internal TimeSpan ConnectionIdleTimeout => _connectionIdleTimeout;
        private readonly TlsBackend _tlsBackend;
        // Test seam: replaces TlsProviderSelector.ResolveProvider when set (internal ctor only); also
        // reached by CONNECT tunnel handshakes through ResolveTlsProvider (#918).
        private readonly Func<TlsBackend, ITlsProvider> _tlsProviderResolver;
        // Test seam: replaces Dns.GetHostAddressesAsync when set (internal ctor only, #378).
        private readonly Func<string, Task<IPAddress[]>> _dnsResolver;
        private readonly int _dnsTimeoutMs;
        private readonly TimeSpan _connectTimeout;

        /// <summary>
        /// Silence allowed on a reused HTTP/1.1 connection after an idempotent request before the
        /// transport retries it on a fresh connection (#47). <see cref="Timeout.InfiniteTimeSpan"/> = off.
        /// </summary>
        internal TimeSpan ReusedConnectionFirstByteTimeout { get; }
        private readonly HappyEyeballsOptions _happyEyeballsOptions;
        private readonly SocketIoMode _socketIoMode;
        private readonly TimeSpan _scavengeInterval;
        private int _disposed;

        // Cancelled first by Dispose: wakes the requests waiting for a per-host permit (#858) and stops the
        // idle scavenger. Never disposed itself, so an acquire or a scavenger start racing Dispose can still
        // read its token.
        private readonly CancellationTokenSource _lifetimeCts = new CancellationTokenSource();

        // The idle scavenger holds only this weak reference, so an undisposed pool nobody references is
        // collectable and its scavenger stops at its next tick (#849).
        private readonly WeakReference<TcpConnectionPool> _weakSelf;

        // 1 while a scavenger loop runs (Interlocked): set by the enqueue that finds it 0, cleared by the
        // scavenger when a pass leaves no idle connection (#849).
        private int _scavengerArmed;

        // The running (or last) scavenger loop, for tests; written by the enqueue that armed it.
        private Task _scavengeTask;

        private static readonly Func<TimeSpan, CancellationToken, Task> DefaultScavengeDelay = Task.Delay;

        /// <summary>
        /// Test seam (#849): replaces the scavenger's <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
        /// Set before the first connection is pooled; it must not capture the pool.
        /// </summary>
        internal Func<TimeSpan, CancellationToken, Task> ScavengeDelayHook { get; set; }

        /// <summary>Test seam (#849): the running (or last) idle-scavenger loop; null until a connection is pooled.</summary>
        internal Task ScavengerTask => Volatile.Read(ref _scavengeTask);

        /// <summary>
        /// Test seam (#856): runs on the acquire path after the request took its per-host permit reference
        /// and before it tries the permit. Set before the first acquire.
        /// </summary>
        internal Action<string> PermitReferenceHook { get; set; }

        /// <summary>
        /// Test seam (#857): runs in the idle enqueue after the key's idle stack was looked up and before the
        /// connection is added. Set before the first connection is pooled.
        /// </summary>
        internal Action<string> IdleEnqueueHook { get; set; }

        // Leases handed out and not yet disposed, returned or transferred: Dispose closes their
        // connections (#858). Guarded by _leaseLock; Dispose snapshots it after setting _disposed.
        private readonly object _leaseLock = new object();
        private readonly HashSet<ConnectionLease> _activeLeases = new HashSet<ConnectionLease>();

        private readonly ConcurrentDictionary<string, IdleConnectionStack> _idleConnections
            = new ConcurrentDictionary<string, IdleConnectionStack>(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, HostPermitSemaphore> _semaphores
            = new ConcurrentDictionary<string, HostPermitSemaphore>(StringComparer.OrdinalIgnoreCase);

        // In-flight DNS lookups by host (#855): concurrent dials to one host share one lookup. An entry stays
        // until the resolver itself completes, also after every dial waiting on it timed out, so a resolver
        // that hangs holds at most one abandoned lookup per host. Removed by the lookup's completion only.
        private readonly ConcurrentDictionary<string, Task<IPAddress[]>> _dnsLookups
            = new ConcurrentDictionary<string, Task<IPAddress[]>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Test seam (#855): replaces the DNS timeout's <see cref="Task.Delay(int, CancellationToken)"/>. The
        /// token is the dial's linked timeout source, cancelled once the lookup completes first.
        /// </summary>
        internal Func<int, CancellationToken, Task> DnsTimeoutDelayHook { get; set; }

        /// <summary>
        /// What this pool's dials learned about the NAT64 of the current network (#818). The setter is a test
        /// seam for its clock; set it before the first dial.
        /// </summary>
        internal Nat64PrefixCache Nat64Cache { get; set; } = new Nat64PrefixCache();

        /// <summary>
        /// Test seam (#818): replaces the TCP connect to one address inside the Happy Eyeballs race. Set before
        /// the first dial.
        /// </summary>
        internal Func<IPAddress, int, CancellationToken, Task<Socket>> SocketConnectHook { get; set; }

        // Requests waiting for a per-host permit (Interlocked). Only the contended path touches it.
        private int _permitWaiterCount;

        /// <summary>
        /// Requests currently waiting for a per-host or proxy endpoint permit. Test seam (#1333): a request that
        /// found no free permit is counted before its acquire call returns, so a test asserts the wait without
        /// a sleep.
        /// </summary>
        internal int PermitWaiterCount => Volatile.Read(ref _permitWaiterCount);

        /// <summary>The cap of one proxy endpoint across all pool key overrides (#851).</summary>
        internal int MaxConnectionsPerProxy => _maxConnectionsPerProxy;

        /// <summary>
        /// Creates a pool from <paramref name="options"/>, the options and platform defaults a
        /// <see cref="UHttpClient"/> uses (<c>UHttpClientOptions.ConnectionPool</c>). The values are copied:
        /// a later change to <paramref name="options"/> does not reach the pool.
        /// </summary>
        /// <param name="options">Pool options; must not be null. <c>new ConnectionPoolOptions()</c> gives the
        /// defaults, with <see cref="ConnectionPoolOptions.MaxConnectionsPerHost"/> 16 in the Editor and on
        /// desktop, 8 on iOS/Android players.</param>
        /// <param name="tlsBackend">TLS backend selection strategy (default Auto), for direct and CONNECT
        /// tunnel handshakes alike.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        public TcpConnectionPool(ConnectionPoolOptions options, TlsBackend tlsBackend = TlsBackend.Auto)
            : this(
                maxConnectionsPerHost: (options ?? throw new ArgumentNullException(nameof(options))).MaxConnectionsPerHost,
                connectionIdleTimeout: options.ConnectionIdleTimeout,
                tlsBackend: tlsBackend,
                dnsTimeout: TimeSpan.FromMilliseconds(options.DnsTimeoutMs),
                happyEyeballsOptions: options.HappyEyeballs,
                socketIoMode: options.SocketIoMode,
                connectTimeout: options.ConnectTimeout,
                reusedConnectionFirstByteTimeout: options.ReusedConnectionFirstByteTimeout)
        {
        }

        /// <summary>
        /// Creates a pool from single values. Prefer
        /// <see cref="TcpConnectionPool(ConnectionPoolOptions, TlsBackend)"/>, which uses the client's defaults:
        /// here <paramref name="maxConnectionsPerHost"/> defaults to 6.
        /// </summary>
        /// <param name="maxConnectionsPerHost">
        /// Maximum concurrent connections per host. The default of 6 (the browser convention) applies only when
        /// this constructor is called directly; <see cref="ConnectionPoolOptions.MaxConnectionsPerHost"/>, which
        /// the transport's own pool uses, defaults to 16 in the Editor and on desktop, 8 on iOS/Android
        /// players. Through a proxy
        /// it applies per pool key (per origin for CONNECT tunnels), and the proxy endpoint has a separate
        /// cap of 32 connections, or this value when it is larger (#851).
        /// </param>
        /// <param name="connectionIdleTimeout">How long idle connections remain pooled (default 45 s on iOS/Android players, 2 minutes elsewhere).</param>
        /// <param name="tlsBackend">TLS backend selection strategy (default Auto).</param>
        /// <param name="dnsTimeout">Timeout for DNS lookups. Default 10 seconds.</param>
        /// <param name="happyEyeballsOptions">Address-racing options (RFC 8305); null uses the defaults.</param>
        /// <param name="socketIoMode">Socket I/O implementation (default NetworkStream).</param>
        /// <param name="connectTimeout">
        /// Wall-clock deadline for the TCP connect to one host (all address attempts). Default 10 seconds;
        /// <see cref="Timeout.InfiniteTimeSpan"/> disables it. Expiry fails with <see cref="UHttpErrorType.Timeout"/>.
        /// </param>
        /// <param name="reusedConnectionFirstByteTimeout">
        /// Silence allowed on a reused HTTP/1.1 connection after an idempotent request before it is
        /// retried once on a fresh connection. Default 10 seconds; <see cref="Timeout.InfiniteTimeSpan"/> disables it.
        /// </param>
        public TcpConnectionPool(
            int maxConnectionsPerHost = 6,
            TimeSpan? connectionIdleTimeout = null,
            TlsBackend tlsBackend = TlsBackend.Auto,
            TimeSpan? dnsTimeout = null,
            HappyEyeballsOptions happyEyeballsOptions = null,
            SocketIoMode socketIoMode = SocketIoMode.NetworkStream,
            TimeSpan? connectTimeout = null,
            TimeSpan? reusedConnectionFirstByteTimeout = null)
        {
            if (maxConnectionsPerHost <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxConnectionsPerHost), "Must be greater than 0");
            if (connectionIdleTimeout.HasValue && connectionIdleTimeout.Value <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(connectionIdleTimeout), "Must be positive");
            if (dnsTimeout.HasValue && dnsTimeout.Value <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(dnsTimeout), "Must be positive");
            if (dnsTimeout.HasValue && dnsTimeout.Value.TotalMilliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(dnsTimeout),
                    "Must be less than or equal to Int32.MaxValue milliseconds.");
            if (connectTimeout.HasValue && connectTimeout.Value != Timeout.InfiniteTimeSpan)
            {
                if (connectTimeout.Value <= TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(nameof(connectTimeout), "Must be positive or Timeout.InfiniteTimeSpan");
                if (connectTimeout.Value.TotalMilliseconds > int.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(connectTimeout),
                        "Must be less than or equal to Int32.MaxValue milliseconds.");
            }

            if (reusedConnectionFirstByteTimeout.HasValue && reusedConnectionFirstByteTimeout.Value != Timeout.InfiniteTimeSpan)
            {
                if (reusedConnectionFirstByteTimeout.Value <= TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(nameof(reusedConnectionFirstByteTimeout), "Must be positive or Timeout.InfiniteTimeSpan");
                if (reusedConnectionFirstByteTimeout.Value.TotalMilliseconds > int.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(reusedConnectionFirstByteTimeout),
                        "Must be less than or equal to Int32.MaxValue milliseconds.");
            }

            _maxConnectionsPerHost = maxConnectionsPerHost;
            _maxConnectionsPerProxy = Math.Max(DefaultMaxConnectionsPerProxy, maxConnectionsPerHost);
            _connectionIdleTimeout = connectionIdleTimeout ?? PlatformConfig.RecommendedConnectionIdleTimeout;
            ReusedConnectionFirstByteTimeout = reusedConnectionFirstByteTimeout ?? PlatformConfig.DefaultReusedConnectionFirstByteTimeout;
            _tlsBackend = tlsBackend;
            _dnsTimeoutMs = dnsTimeout.HasValue ? (int)dnsTimeout.Value.TotalMilliseconds : ConnectionPoolOptions.DefaultDnsTimeoutMs;
            _connectTimeout = connectTimeout ?? ConnectionPoolOptions.DefaultConnectTimeout;
            _happyEyeballsOptions = (happyEyeballsOptions ?? new HappyEyeballsOptions()).Clone();
            _happyEyeballsOptions.Validate();
            _socketIoMode = socketIoMode;

            var halfIdle = TimeSpan.FromTicks(_connectionIdleTimeout.Ticks / 2);
            var minInterval = TimeSpan.FromSeconds(5);
            var maxInterval = TimeSpan.FromSeconds(60);
            _scavengeInterval = halfIdle < minInterval
                ? minInterval
                : (halfIdle > maxInterval ? maxInterval : halfIdle);

            // No scavenger yet: the first pooled connection arms it (#849).
            _weakSelf = new WeakReference<TcpConnectionPool>(this);

            SaeaPlatformDetection.LogSelectedMode(_socketIoMode);
        }

        /// <summary>
        /// Test-only constructor (#851): sets the proxy endpoint cap, which the public constructor derives
        /// from <see cref="DefaultMaxConnectionsPerProxy"/>.
        /// </summary>
        internal TcpConnectionPool(
            int maxConnectionsPerHost,
            int maxConnectionsPerProxy,
            TlsBackend tlsBackend = TlsBackend.Auto)
            : this(maxConnectionsPerHost: maxConnectionsPerHost, tlsBackend: tlsBackend)
        {
            if (maxConnectionsPerProxy <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxConnectionsPerProxy), "Must be greater than 0");
            _maxConnectionsPerProxy = maxConnectionsPerProxy;
        }

        /// <summary>
        /// Test-only constructor: resolves the TLS provider through
        /// <paramref name="tlsProviderResolver"/> instead of <see cref="TlsProviderSelector"/>.
        /// </summary>
        internal TcpConnectionPool(
            Func<TlsBackend, ITlsProvider> tlsProviderResolver,
            TlsBackend tlsBackend = TlsBackend.Auto,
            int maxConnectionsPerHost = 6)
            : this(maxConnectionsPerHost: maxConnectionsPerHost, tlsBackend: tlsBackend)
        {
            _tlsProviderResolver = tlsProviderResolver
                ?? throw new ArgumentNullException(nameof(tlsProviderResolver));
        }

        /// <summary>
        /// Test-only constructor: <paramref name="dnsResolver"/> replaces
        /// <see cref="Dns.GetHostAddressesAsync(string)"/> (the DNS timeout still applies). Localhost
        /// names never reach it (RFC 6761 Section 6.3). A non-null <paramref name="tlsProviderResolver"/>
        /// replaces <see cref="TlsProviderSelector"/> as in the TLS test-only constructor.
        /// </summary>
        internal TcpConnectionPool(
            TlsBackend tlsBackend,
            TimeSpan? dnsTimeout,
            Func<string, Task<IPAddress[]>> dnsResolver,
            Func<TlsBackend, ITlsProvider> tlsProviderResolver = null)
            : this(tlsBackend: tlsBackend, dnsTimeout: dnsTimeout)
        {
            _dnsResolver = dnsResolver ?? throw new ArgumentNullException(nameof(dnsResolver));
            _tlsProviderResolver = tlsProviderResolver;
        }

        /// <summary>
        /// Acquire a connection (pooled or new) to the specified host.
        /// Returns a ConnectionLease that guarantees semaphore release on disposal.
        /// </summary>
        public ValueTask<ConnectionLease> GetConnectionAsync(
            string host, int port, bool secure, CancellationToken ct)
        {
            return GetConnectionAsync(host, port, secure, poolKeyOverride: null, ct);
        }

        /// <summary>
        /// As <see cref="GetConnectionAsync(string, int, bool, CancellationToken)"/>, with an explicit pool
        /// key: connections are pooled, and the per-host permit is counted, under
        /// <paramref name="poolKeyOverride"/> instead of the host and port. Used for proxy connections and CONNECT tunnels, which must not share idle connections with
        /// direct connections to the same host. A lease taken with an override also holds a permit of the
        /// endpoint's proxy cap (32, or <c>maxConnectionsPerHost</c> when larger), shared by every override
        /// to the same <paramref name="host"/> and <paramref name="port"/> (#851). Dispose the lease to give
        /// the permits back.
        /// </summary>
        /// <param name="host">Host to connect to (the proxy host for a proxy leg).</param>
        /// <param name="port">TCP port.</param>
        /// <param name="secure">Whether to negotiate TLS after connecting.</param>
        /// <param name="poolKeyOverride">Pool key replacing the default one; null uses the default.</param>
        /// <param name="ct">Cancels the wait for a permit and the connect.</param>
        /// <returns>A lease the caller owns and must dispose exactly once.</returns>
        public ValueTask<ConnectionLease> GetConnectionAsync(
            string host,
            int port,
            bool secure,
            string poolKeyOverride,
            CancellationToken ct)
        {
            return GetConnectionCoreAsync(host, port, secure, poolKeyOverride, permitKeyOverride: null, skipIdle: false, skipAfterPermitWait: null, offerHttp2: true, ct);
        }

        /// <summary>
        /// As <see cref="GetConnectionAsync(string, int, bool, CancellationToken)"/>, except that a caller
        /// who had to wait for the per-host permit asks <paramref name="skipAfterPermitWait"/> (with host
        /// and port) once the permit is granted: when it returns true the permit is released at once and
        /// the result is null, because the connection is no longer needed (an HTTP/2 connection to the
        /// origin was published while the caller waited, #736). With <paramref name="offerHttp2"/> false a
        /// new TLS connection offers only <c>http/1.1</c> (#707).
        /// </summary>
        internal ValueTask<ConnectionLease> GetConnectionOrSkipAsync(
            string host,
            int port,
            bool secure,
            Func<string, int, bool> skipAfterPermitWait,
            CancellationToken ct,
            bool offerHttp2 = true)
        {
            return GetConnectionCoreAsync(host, port, secure, poolKeyOverride: null, permitKeyOverride: null, skipIdle: false, skipAfterPermitWait, offerHttp2, ct);
        }

        /// <summary>
        /// Acquire a newly connected socket, bypassing the idle connections. Used for the one retry after
        /// a reused connection failed or stayed silent (RFC 9112 section 9.3.1: "open a new
        /// connection"): when NAT dropped every idle connection at once, the next idle one is just
        /// as dead and <see cref="PooledConnection.IsAlive"/> cannot tell. The per-host permit is
        /// taken as usual. With <paramref name="offerHttp2"/> false the TLS handshake offers only
        /// <c>http/1.1</c> (#707).
        /// </summary>
        internal ValueTask<ConnectionLease> GetNewConnectionAsync(
            string host, int port, bool secure, CancellationToken ct, bool offerHttp2 = true)
        {
            return GetConnectionCoreAsync(host, port, secure, poolKeyOverride: null, permitKeyOverride: null, skipIdle: true, skipAfterPermitWait: null, offerHttp2, ct);
        }

        /// <summary>
        /// As <see cref="GetNewConnectionAsync(string, int, bool, CancellationToken, bool)"/>, under
        /// <paramref name="poolKeyOverride"/> (a proxy connection or CONNECT tunnel key): the stale
        /// retry through a proxy opens a new proxy connection instead of taking the next idle one (#831).
        /// </summary>
        internal ValueTask<ConnectionLease> GetNewConnectionAsync(
            string host, int port, bool secure, string poolKeyOverride, CancellationToken ct)
        {
            return GetConnectionCoreAsync(host, port, secure, poolKeyOverride, permitKeyOverride: null, skipIdle: true, skipAfterPermitWait: null, offerHttp2: true, ct);
        }

        /// <summary>
        /// A proxy leg whose per-host permit is counted under <paramref name="permitKey"/> instead of its pool
        /// key (#1504): a forwarded <c>http://</c> request pools its connection under the forward-proxy key,
        /// shared by every origin behind the proxy, and counts it against a per (proxy x origin) permit of
        /// <c>maxConnectionsPerHost</c>. The proxy endpoint permit is taken as for every pool key override.
        /// <paramref name="skipIdle"/> opens a new connection (the stale retry, #831).
        /// </summary>
        internal ValueTask<ConnectionLease> GetProxyConnectionAsync(
            string host,
            int port,
            bool secure,
            string poolKey,
            string permitKey,
            bool skipIdle,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(poolKey))
                throw new ArgumentException("A proxy leg needs a pool key.", nameof(poolKey));

            return GetConnectionCoreAsync(host, port, secure, poolKey, permitKey, skipIdle, skipAfterPermitWait: null, offerHttp2: true, ct);
        }

        private ValueTask<ConnectionLease> GetConnectionCoreAsync(
            string host,
            int port,
            bool secure,
            string poolKeyOverride,
            string permitKeyOverride,
            bool skipIdle,
            Func<string, int, bool> skipAfterPermitWait,
            bool offerHttp2,
            CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(TcpConnectionPool));

            // Permit model of a proxy leg (pool key override, #851, #1504, #1512): its per-host permit
            // (maxConnectionsPerHost) is counted per origin behind the proxy, under its pool key (a CONNECT
            // tunnel key is origin x proxy) or under permitKeyOverride (a forwarded request: the pool key is
            // shared by all origins, the permit key is origin x proxy). What every leg to one physical proxy
            // endpoint shares is the endpoint's separate, larger cap, taken as a second permit. Direct
            // connections to the proxy host never count against either.
            var hasOverride = !string.IsNullOrEmpty(poolKeyOverride);
            var poolKey = hasOverride
                ? poolKeyOverride
                : _connectionKeys.Get(host, port, null, secure ? 1 : 0);
            var semaphoreKey = hasOverride && !string.IsNullOrEmpty(permitKeyOverride)
                ? permitKeyOverride
                : poolKey;
            var endpointPermitKey = hasOverride
                ? _proxyEndpointPermitKeys.Get(host, port, null, secure ? 1 : 0)
                : null;

            EvictSemaphoresIfNeeded(semaphoreKey);

            // From here this request references the entry until it gives the permit back (lease) or its
            // wait fails: eviction cannot retire it meanwhile (#856).
            var semaphore = AcquirePermitReference(semaphoreKey, _maxConnectionsPerHost);
            PermitReferenceHook?.Invoke(semaphoreKey);

            if (ct.IsCancellationRequested)
            {
                semaphore.RemoveReference();
                return new ValueTask<ConnectionLease>(Task.FromCanceled<ConnectionLease>(ct));
            }

            // A free permit is taken without blocking or allocating; ct was checked just above.
            if (semaphore.Wait(0, CancellationToken.None))
            {
                return AcquireEndpointPermitThenConnection(
                    poolKey, endpointPermitKey, host, port, secure, semaphore, skipIdle, offerHttp2, ct);
            }

            return new ValueTask<ConnectionLease>(AcquireConnectionAfterWaitAsync(
                poolKey,
                endpointPermitKey,
                host,
                port,
                secure,
                semaphore,
                skipIdle,
                skipAfterPermitWait,
                offerHttp2,
                ct));
        }

        private async Task<ConnectionLease> AcquireConnectionAfterWaitAsync(
            string poolKey,
            string endpointPermitKey,
            string host,
            int port,
            bool secure,
            HostPermitSemaphore semaphore,
            bool skipIdle,
            Func<string, int, bool> skipAfterPermitWait,
            bool offerHttp2,
            CancellationToken ct)
        {
            await WaitForPermitAsync(semaphore, ct).ConfigureAwait(false);

            // The permit is owned from here: a skip returns it at once.
            if (skipAfterPermitWait != null)
            {
                bool skip;
                try
                {
                    skip = skipAfterPermitWait(host, port);
                }
                catch
                {
                    semaphore.ReleasePermit();
                    throw;
                }

                if (skip)
                {
                    semaphore.ReleasePermit();
                    return null;
                }
            }

            return await AcquireEndpointPermitThenConnection(
                    poolKey, endpointPermitKey, host, port, secure, semaphore, skipIdle, offerHttp2, ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Waits for a permit of <paramref name="semaphore"/>, whose reference the caller took. The waiter is
        /// counted (<see cref="PermitWaiterCount"/>) before the first await. When the wait fails only the
        /// reference goes back (#856); Dispose ends it with <see cref="ObjectDisposedException"/> (#858).
        /// </summary>
        private async Task WaitForPermitAsync(HostPermitSemaphore semaphore, CancellationToken ct)
        {
            // The pool lifetime is linked in: Dispose completes this wait with ObjectDisposedException
            // instead of leaving it on a semaphore nobody releases again (#858).
            try
            {
                using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token))
                {
                    Interlocked.Increment(ref _permitWaiterCount);
                    try
                    {
                        await semaphore.WaitAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
                            throw new ObjectDisposedException(nameof(TcpConnectionPool));
                        throw;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _permitWaiterCount);
                    }
                }
            }
            catch
            {
                // No permit was taken: only the reference goes back (#856).
                semaphore.RemoveReference();
                throw;
            }
        }

        /// <summary>
        /// Owns the per-key permit of <paramref name="semaphore"/>. A proxy leg
        /// (<paramref name="endpointPermitKey"/> set) then takes the proxy endpoint permit (#851); always in
        /// this order, so a holder of an endpoint permit never waits for another permit, and no wait cycle forms.
        /// </summary>
        private ValueTask<ConnectionLease> AcquireEndpointPermitThenConnection(
            string poolKey,
            string endpointPermitKey,
            string host,
            int port,
            bool secure,
            HostPermitSemaphore semaphore,
            bool skipIdle,
            bool offerHttp2,
            CancellationToken ct)
        {
            if (endpointPermitKey == null)
                return AcquireConnectionWithOwnedPermit(poolKey, host, port, secure, semaphore, null, skipIdle, offerHttp2, ct);

            HostPermitSemaphore endpointPermit;
            try
            {
                endpointPermit = AcquirePermitReference(endpointPermitKey, _maxConnectionsPerProxy);
            }
            catch
            {
                semaphore.ReleasePermit();
                throw;
            }

            if (endpointPermit.Wait(0, CancellationToken.None))
                return AcquireConnectionWithOwnedPermit(poolKey, host, port, secure, semaphore, endpointPermit, skipIdle, offerHttp2, ct);

            return new ValueTask<ConnectionLease>(AcquireConnectionAfterEndpointWaitAsync(
                poolKey,
                host,
                port,
                secure,
                semaphore,
                endpointPermit,
                skipIdle,
                offerHttp2,
                ct));
        }

        private async Task<ConnectionLease> AcquireConnectionAfterEndpointWaitAsync(
            string poolKey,
            string host,
            int port,
            bool secure,
            HostPermitSemaphore semaphore,
            HostPermitSemaphore endpointPermit,
            bool skipIdle,
            bool offerHttp2,
            CancellationToken ct)
        {
            try
            {
                await WaitForPermitAsync(endpointPermit, ct).ConfigureAwait(false);
            }
            catch
            {
                // The endpoint wait gave its reference back; the per-key permit is still owned.
                semaphore.ReleasePermit();
                throw;
            }

            return await AcquireConnectionWithOwnedPermit(
                    poolKey, host, port, secure, semaphore, endpointPermit, skipIdle, offerHttp2, ct)
                .ConfigureAwait(false);
        }

        /// <summary>Returns the per-key permit and, for a proxy leg, the endpoint permit (#851).</summary>
        private static void ReleasePermits(HostPermitSemaphore semaphore, HostPermitSemaphore endpointPermit)
        {
            try
            {
                semaphore.ReleasePermit();
            }
            finally
            {
                endpointPermit?.ReleasePermit();
            }
        }

        private ValueTask<ConnectionLease> AcquireConnectionWithOwnedPermit(
            string poolKey,
            string host,
            int port,
            bool secure,
            HostPermitSemaphore semaphore,
            HostPermitSemaphore endpointPermit,
            bool skipIdle,
            bool offerHttp2,
            CancellationToken ct)
        {
            // From this point, the semaphore permit (and the endpoint permit, if any) is owned. ALL paths
            // must release it.
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(TcpConnectionPool));

                // Try an idle connection, the most recently returned first (#852): it is the least likely to
                // be dead, and the ones below it age out under steady load instead of being refreshed in turn.
                if (!skipIdle && _idleConnections.TryGetValue(poolKey, out var idle))
                {
                    while (idle.TryPop(out var candidate))
                    {
                        if (candidate.IsAlive && (DateTime.UtcNow - candidate.LastUsed) < _connectionIdleTimeout)
                        {
                            // Drain any unexpected bytes from a previous response.
                            // If the server sent extra data after the last response body,
                            // reading it here prevents data leakage between requests.
                            if (HasUnexpectedData(candidate))
                            {
                                candidate.Dispose();
                                continue;
                            }

                            candidate.IsReused = true;
                            candidate.LastUsed = DateTime.UtcNow;
                            return new ValueTask<ConnectionLease>(TrackLease(semaphore, endpointPermit, candidate));
                        }
                        candidate.Dispose();
                    }
                }

                // No reusable connection — create new
                return new ValueTask<ConnectionLease>(CreateConnectionLeaseAsync(
                    host,
                    port,
                    secure,
                    poolKey,
                    semaphore,
                    endpointPermit,
                    offerHttp2,
                    ct));
            }
            catch
            {
                ReleasePermits(semaphore, endpointPermit);
                throw;
            }
        }

        private async Task<ConnectionLease> CreateConnectionLeaseAsync(
            string host,
            int port,
            bool secure,
            string poolKey,
            HostPermitSemaphore semaphore,
            HostPermitSemaphore endpointPermit,
            bool offerHttp2,
            CancellationToken ct)
        {
            try
            {
                var connection = await CreateConnectionAsync(host, port, secure, offerHttp2, ct).ConfigureAwait(false);
                if (!string.Equals(connection.PoolKey, poolKey, StringComparison.OrdinalIgnoreCase))
                {
                    connection.UpdateTransportBinding(
                        connection.Stream,
                        connection.Host,
                        connection.Port,
                        connection.IsSecure,
                        poolKey,
                        connection.TlsVersion,
                        connection.TlsProviderName,
                        connection.NegotiatedAlpnProtocol);
                }

                return TrackLease(semaphore, endpointPermit, connection);
            }
            catch
            {
                ReleasePermits(semaphore, endpointPermit);
                throw;
            }
        }

        /// <summary>
        /// Wraps <paramref name="connection"/> in a lease Dispose can find. After Dispose the connection is
        /// closed and <see cref="ObjectDisposedException"/> thrown; the caller still owns the permit.
        /// </summary>
        private ConnectionLease TrackLease(
            HostPermitSemaphore semaphore,
            HostPermitSemaphore endpointPermit,
            PooledConnection connection)
        {
            var lease = new ConnectionLease(this, semaphore, endpointPermit, connection);
            lock (_leaseLock)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    _activeLeases.Add(lease);
                    return lease;
                }
            }

            connection.Dispose();
            throw new ObjectDisposedException(nameof(TcpConnectionPool));
        }

        /// <summary>Forgets <paramref name="lease"/> once it no longer owns a connection of this pool.</summary>
        internal void UntrackLease(ConnectionLease lease)
        {
            lock (_leaseLock)
            {
                _activeLeases.Remove(lease);
            }
        }

        internal int ActiveLeaseCountForTest
        {
            get
            {
                lock (_leaseLock)
                {
                    return _activeLeases.Count;
                }
            }
        }

        /// <summary>
        /// Enqueue a live connection for reuse. Called by ConnectionLease.ReturnToPool().
        /// Does NOT release the semaphore — that is handled by ConnectionLease.Dispose().
        /// A connection whose TLS stream still holds peer bytes past the completed response is
        /// closed instead (#1173, RFC 9112 Section 9.3): the next request would parse them.
        /// </summary>
        internal void EnqueueConnection(PooledConnection connection)
        {
            if (Volatile.Read(ref _disposed) != 0 || connection == null || !connection.IsAlive
                || HasBufferedTlsInput(connection))
            {
                connection?.Dispose();
                return;
            }

            connection.LastUsed = DateTime.UtcNow;
            var key = string.IsNullOrEmpty(connection.PoolKey)
                ? BuildConnectionKey(connection.Host, connection.Port, connection.IsSecure)
                : connection.PoolKey;
            EnqueueIdle(key, connection);
        }

        /// <summary>
        /// Puts an idle connection in the stack mapped to <paramref name="key"/> so that it is never orphaned
        /// (#857): a stack is unmapped (scavenger, eviction, Dispose) only by a remover that drains it after
        /// the removal, and an enqueue that finds its stack unmapped afterwards drains it too and re-homes
        /// what it takes out. Whichever side takes a connection out owns it. Arms the scavenger (#849).
        /// </summary>
        /// <param name="key">The pool key.</param>
        /// <param name="connection">The connection; owned by the pool from here on.</param>
        /// <param name="index">Position from the longest-idle end for a scavenger survivor, which keeps its
        /// place (#852); negative adds the connection as the most recently returned one.</param>
        private void EnqueueIdle(string key, PooledConnection connection, int index = -1)
        {
            var idle = _idleConnections.GetOrAdd(key, _ => new IdleConnectionStack());
            IdleEnqueueHook?.Invoke(key);
            if (index < 0)
                idle.Push(connection);
            else
                idle.InsertAt(index, connection);

            // Raced with Dispose (#858): it set _disposed before draining, so either its drain saw this
            // connection or this read sees _disposed (the CAS is a full fence on both sides).
            if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
            {
                DrainAndDispose(idle);
                return;
            }

            // Raced with a remover that unmapped the stack after the lookup above: its drain may have run
            // before the enqueue, so this side drains the orphaned stack and re-homes every connection.
            if (!_idleConnections.TryGetValue(key, out var mapped) || !ReferenceEquals(mapped, idle))
            {
                ReHome(key, idle);
                return;
            }

            // Arm the scavenger on the first idle connection; the full fence orders this read after the
            // enqueue, against the scavenger's disarm-then-recheck (#849).
            if (Interlocked.CompareExchange(ref _scavengerArmed, 1, 0) == 0)
                StartScavenger();
        }

        // Moves the connections of an unmapped stack to the mapped one, oldest first to keep their order.
        private void ReHome(string key, IdleConnectionStack unmapped)
        {
            while (unmapped.TryTakeAt(0, out var orphan))
                EnqueueIdle(key, orphan);
        }

        private static void DrainAndDispose(IdleConnectionStack idle)
        {
            while (idle.TryPop(out var connection))
                connection.Dispose();
        }

        // Removes the entry only while it still maps key to value (ConcurrentDictionary's ICollection.Remove
        // compares both); .NET Standard 2.1 has no TryRemove(KeyValuePair).
        private static bool TryRemoveExact<TValue>(ConcurrentDictionary<string, TValue> map, string key, TValue value)
            where TValue : class
        {
            return ((ICollection<KeyValuePair<string, TValue>>)map).Remove(new KeyValuePair<string, TValue>(key, value));
        }

        /// <summary>
        /// Returns the key's permit semaphore with a reference taken on it (#856). An entry a racing eviction
        /// retired but did not yet unmap is unmapped here and a fresh one added.
        /// </summary>
        private HostPermitSemaphore AcquirePermitReference(string key, int maxCount)
        {
            while (true)
            {
                var semaphore = _semaphores.GetOrAdd(key, (_, max) => new HostPermitSemaphore(max), maxCount);
                if (semaphore.TryAddReference())
                    return semaphore;

                TryRemoveExact(_semaphores, key, semaphore);
            }
        }

        internal bool TryGetTlsProviderName(string hostFragment, out string providerName)
        {
            if (hostFragment == null)
                throw new ArgumentNullException(nameof(hostFragment));

            foreach (var kv in _idleConnections)
            {
                if (kv.Key.IndexOf(hostFragment, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (kv.Value.TryPeek(out var conn))
                {
                    providerName = conn.TlsProviderName;
                    return true;
                }
            }

            providerName = null;
            return false;
        }

        internal bool TryGetNegotiatedAlpnProtocol(string hostFragment, out string negotiatedAlpnProtocol)
        {
            if (hostFragment == null)
                throw new ArgumentNullException(nameof(hostFragment));

            foreach (var kv in _idleConnections)
            {
                if (kv.Key.IndexOf(hostFragment, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (kv.Value.TryPeek(out var conn))
                {
                    negotiatedAlpnProtocol = conn.NegotiatedAlpnProtocol;
                    return true;
                }
            }

            negotiatedAlpnProtocol = null;
            return false;
        }

        private async Task<PooledConnection> CreateConnectionAsync(
            string host, int port, bool secure, bool offerHttp2, CancellationToken ct)
        {
            // The TLS provider first (#827, #934): a backend the build lacks or this platform cannot
            // use fails as a TlsHandshakeException before any DNS lookup or socket.
            var tlsProvider = secure ? ResolveTlsProvider() : null;

            // DNS resolution with timeout
            var addresses = await ResolveDnsAsync(host, ct).ConfigureAwait(false);

            // Socket connection with address racing (IPv6-safe) under the connect deadline.
            // An IPv4 literal that has no IPv4 route retries through NAT64-synthesized
            // addresses (RFC 8305 section 7.1, #167); the pool remembers them for a short time (#818).
            var socket = await Nat64AddressSynthesizer.ConnectWithLiteralFallbackAsync(
                host,
                addresses,
                candidates => ConnectSocketAsync(candidates, port, ct),
                name => ResolveDnsAsync(name, ct),
                ct,
                Nat64Cache).ConfigureAwait(false);

            // Build the base stream based on the configured socket I/O mode.
            // Both stream types own and close the socket when disposed (the hold of
            // HoldingNetworkStream, or channel ownership). HoldingNetworkStream releases the handle
            // only once a read pending at disposal ended (#384).
            Stream stream;
            switch (_socketIoMode)
            {
                case SocketIoMode.Saea:
                    stream = new SocketChannelStream(new SaeaSocketChannel(socket));
                    break;
                case SocketIoMode.PollSelect:
                    stream = new SocketChannelStream(new PollSelectSocketChannel(socket));
                    break;
                default: // NetworkStream
                    stream = new HoldingNetworkStream(socket);
                    break;
            }
            string negotiatedAlpn = null;
            string tlsVersion = null;
            string tlsProviderName = null;

            if (secure)
            {
                try
                {
                    // The SslStream provider records its own viability diagnostics (#935).
                    // The zone id of a scoped IPv6 literal (#825) is local to this host: never a
                    // server name or certificate reference identity (RFC 6874 Section 2).
                    var tlsResult = await tlsProvider.WrapAsync(
                            stream,
                            WireHost.WithoutZone(host),
                            offerHttp2 ? AlpnProtocols.H2AndHttp11 : AlpnProtocols.Http11Only,
                            ct)
                        .ConfigureAwait(false);

                    stream = tlsResult.SecureStream;
                    negotiatedAlpn = tlsResult.NegotiatedAlpn;
                    tlsVersion = tlsResult.TlsVersion;
                    tlsProviderName = tlsResult.ProviderName;
                }
                catch
                {
                    // Fail closed: Auto never retries on another provider (no runtime
                    // catch-and-retry). ITlsProvider ownership rule (#933): the provider already
                    // disposed the stream on failure; this covers a provider that predates the rule.
                    // Idempotent. Cascades to NetworkStream -> Socket.
                    stream.Dispose();
                    throw;
                }
            }

            var connection = new PooledConnection(socket, stream, host, port, secure);
            connection.NegotiatedAlpnProtocol = negotiatedAlpn;
            connection.TlsVersion = tlsVersion;
            connection.TlsProviderName = tlsProviderName;

            return connection;
        }

        /// <summary>
        /// The TLS provider for this pool's backend, through the test seam when set: the single owner
        /// of the TLS backend for every handshake on this pool's connections, direct ones and those
        /// inside CONNECT tunnels (<see cref="Proxy.ProxyConnector"/>, #918). A failure is a
        /// <see cref="TlsHandshakeException"/> (<see cref="TlsProviderSelector.ResolveProvider(TlsBackend)"/>).
        /// </summary>
        internal ITlsProvider ResolveTlsProvider() =>
            _tlsProviderResolver != null
                ? _tlsProviderResolver(_tlsBackend)
                : TlsProviderSelector.ResolveProvider(_tlsBackend);

        /// <summary>
        /// Resolves <paramref name="host"/> under the DNS timeout. Concurrent dials to one host share one
        /// in-flight lookup (#855); <paramref name="ct"/> and the timeout end only this dial's wait, never the
        /// shared lookup, and the timeout's delay is cancelled when the lookup completes first.
        /// </summary>
        internal async Task<IPAddress[]> ResolveDnsAsync(string host, CancellationToken ct)
        {
            // Localhost names are loopback without asking the resolver (RFC 6761 section 6.3, #322).
            if (LocalhostNames.IsLocalhostName(host))
                return LocalhostNames.GetLoopbackAddresses();

            // Dns.GetHostAddressesAsync has no CancellationToken in .NET Standard 2.1.
            // Wrap with a timeout to prevent 30+ second hangs on mobile networks.
            var dnsTask = GetOrStartDnsLookup(host);
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var delayHook = DnsTimeoutDelayHook;
                var timeoutTask = delayHook != null
                    ? delayHook(_dnsTimeoutMs, timeoutCts.Token)
                    : Task.Delay(_dnsTimeoutMs, timeoutCts.Token);
                var completed = await Task.WhenAny(dnsTask, timeoutTask).ConfigureAwait(false);

                if (completed != timeoutTask)
                {
                    // The lookup won: stop the timer now instead of leaving it to fire (#855).
                    timeoutCts.Cancel();
                    return await dnsTask.ConfigureAwait(false);
                }

                // Check cancellation FIRST: user cancellation is not a DNS timeout, and it leaves the
                // shared lookup mapped for the other dials.
                ct.ThrowIfCancellationRequested();

                // A timed-out lookup is unmapped so the next dial starts a fresh one, which can succeed once
                // the network recovers. Dials already waiting on it keep their own timeouts, and it is still
                // observed by its own completion. Abandoned lookups stay bounded at one per host per
                // DnsTimeoutMs window, whatever the dial count (#855).
                TryRemoveExact(_dnsLookups, host, dnsTask);
                throw new UHttpException(new UHttpError(UHttpErrorType.Timeout,
                    $"DNS resolution timed out after {_dnsTimeoutMs}ms"));
            }
        }

        /// <summary>
        /// The in-flight lookup of <paramref name="host"/>, started when there is none (#855). The entry is
        /// published before the resolver runs, so a resolver completing synchronously still removes it.
        /// </summary>
        private Task<IPAddress[]> GetOrStartDnsLookup(string host)
        {
            while (true)
            {
                if (_dnsLookups.TryGetValue(host, out var inFlight))
                    return inFlight;

                // Waiters resume off the resolver's completing thread.
                var completion = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_dnsLookups.TryAdd(host, completion.Task))
                    continue;

                // Owned by the _dnsLookups entry: it completes the entry's task and unmaps it, and never faults.
                _ = RunDnsLookupAsync(host, completion);
                return completion.Task;
            }
        }

        private async Task RunDnsLookupAsync(string host, TaskCompletionSource<IPAddress[]> completion)
        {
            IPAddress[] addresses = null;
            Exception error = null;
            var cancelled = false;
            try
            {
                addresses = await (_dnsResolver != null ? _dnsResolver(host) : Dns.GetHostAddressesAsync(host))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            // Unmapped first: a dial after this starts a fresh lookup instead of reading a cached answer.
            TryRemoveExact(_dnsLookups, host, completion.Task);

            if (cancelled)
            {
                completion.TrySetCanceled();
            }
            else if (error != null)
            {
                completion.TrySetException(error);
                // Observed here: every dial may have timed out and left it (UnobservedTaskException).
                _ = completion.Task.Exception;
            }
            else
            {
                completion.TrySetResult(addresses);
            }
        }

        private Task<Socket> ConnectSocketAsync(
            IPAddress[] addresses, int port, CancellationToken ct)
        {
            return ConnectWithDeadlineAsync(addresses, port, _connectTimeout, _happyEyeballsOptions, ct, SocketConnectHook);
        }

        /// <summary>
        /// Races <paramref name="addresses"/> under <paramref name="connectTimeout"/>. Deadline expiry
        /// becomes <c>UHttpException(Timeout)</c> (caller cancellation stays an
        /// <see cref="OperationCanceledException"/>); an all-failed race rethrows the first failure.
        /// </summary>
        internal static async Task<Socket> ConnectWithDeadlineAsync(
            IPAddress[] addresses,
            int port,
            TimeSpan connectTimeout,
            HappyEyeballsOptions happyEyeballsOptions,
            CancellationToken ct,
            Func<IPAddress, int, CancellationToken, Task<Socket>> connector = null)
        {
            try
            {
                return await HappyEyeballsConnector.ConnectAsync(
                    addresses,
                    port,
                    connectTimeout,
                    happyEyeballsOptions,
                    ct,
                    connector).ConfigureAwait(false);
            }
            catch (Exception ex) when (
                (ex is TimeoutException && !ct.IsCancellationRequested) ||
                (ex is AggregateException wrapped && wrapped.InnerExceptions.Count > 0))
            {
                // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                // caught by a later one (#320).
                if (ex is AggregateException aggregate)
                {
                    ExceptionDispatchInfo.Capture(aggregate.InnerExceptions[0]).Throw();
                    throw;
                }

                throw new UHttpException(new UHttpError(UHttpErrorType.Timeout,
                    $"TCP connect timed out after {(long)connectTimeout.TotalMilliseconds}ms", ex));
            }
        }

        /// <summary>
        /// Check if a pooled connection has unexpected data waiting to be read.
        /// If data is available on an idle connection, it means either:
        /// 1. The previous response was not fully consumed
        /// 2. The server sent unexpected data
        /// In either case, the connection is not safe to reuse — close it.
        /// TLS: Socket.Available only reports kernel-buffered (cipher)text. Input the TLS stream
        /// already took off the socket is checked through <see cref="ITlsBufferedInput"/> (BouncyCastle,
        /// #1173). SslStream exposes no such count, so for SslStream connections plaintext it
        /// buffered internally stays invisible: that part of the check is best effort only.
        /// </summary>
        private static bool HasUnexpectedData(PooledConnection connection)
        {
            if (HasBufferedTlsInput(connection))
                return true;

            try
            {
                if (connection.Socket == null || !connection.Socket.Connected)
                    return false;
                return connection.Socket.Available > 0;
            }
            catch (ObjectDisposedException) { return true; }
            catch (SocketException) { return true; }
        }

        /// <summary>
        /// True when the connection's TLS stream holds peer input nobody read (#1173). Only
        /// streams implementing <see cref="ITlsBufferedInput"/> (BouncyCastle) can answer;
        /// SslStream and plain streams report false (best effort, see <see cref="HasUnexpectedData"/>).
        /// Called only while no read owns the stream: a returned or idle connection.
        /// </summary>
        private static bool HasBufferedTlsInput(PooledConnection connection)
        {
            return connection.Stream is ITlsBufferedInput tls && tls.HasBufferedInput;
        }

        /// <summary>
        /// Keeps the per-host semaphore map at <see cref="MaxSemaphoreEntries"/> by evicting entries other
        /// than <paramref name="currentKey"/>, with their idle connections. Only an entry no request holds or
        /// waits on is evicted, and it is retired first so that it never hands out a permit again (#856).
        /// Internal for tests.
        /// </summary>
        internal void EvictSemaphoresIfNeeded(string currentKey)
        {
            if (_semaphores.Count <= MaxSemaphoreEntries)
                return;

            foreach (var kvp in _semaphores)
            {
                if (string.Equals(kvp.Key, currentKey, StringComparison.OrdinalIgnoreCase))
                    continue;

                // A held or awaited permit keeps a reference, so the retire fails while any exists. Once
                // retired, a request that still finds the entry unmaps it and adds a fresh one; the retired
                // semaphore has no holder, so the key never exceeds its limit across the two. It is never
                // disposed (#858).
                if (!kvp.Value.TryRetire())
                    continue;

                TryRemoveExact(_semaphores, kvp.Key, kvp.Value);

                // The idle connections go with it. A connection enqueued into this stack after the drain
                // finds the stack unmapped and re-homes itself (EnqueueIdle, #857).
                if (_idleConnections.TryRemove(kvp.Key, out var removed))
                    DrainAndDispose(removed);

                if (_semaphores.Count <= MaxSemaphoreEntries)
                    break;
            }
        }

        private void StartScavenger()
        {
            // The loop gets the weak reference and plain values only: no closure over the pool (#849).
            var weakPool = _weakSelf;
            var interval = _scavengeInterval;
            var delay = ScavengeDelayHook ?? DefaultScavengeDelay;
            var ct = _lifetimeCts.Token;
            Volatile.Write(ref _scavengeTask, Task.Run(() => RunIdleScavengerAsync(weakPool, interval, delay, ct)));
        }

        private static async Task RunIdleScavengerAsync(
            WeakReference<TcpConnectionPool> weakPool,
            TimeSpan interval,
            Func<TimeSpan, CancellationToken, Task> delay,
            CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await delay(interval, ct).ConfigureAwait(false);
                    if (!ScavengeTick(weakPool, DateTime.UtcNow))
                        return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected during disposal.
            }
            catch
            {
                // Background scavenger must never crash the process.
            }
        }

        // The strong reference lives only in this frame, never in the loop's state machine (#849).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ScavengeTick(WeakReference<TcpConnectionPool> weakPool, DateTime nowUtc)
        {
            return weakPool.TryGetTarget(out var pool) && pool.ScavengeAndRearm(nowUtc);
        }

        /// <summary>
        /// One scavenger pass. Returns false (the loop exits, disarmed) once no idle connection is left or
        /// the pool is disposed; an enqueue after that arms a new loop (#849).
        /// </summary>
        private bool ScavengeAndRearm(DateTime nowUtc)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            try
            {
                ScavengeIdleConnections(nowUtc);
            }
            catch
            {
                // A failed pass keeps the loop armed; the next tick retries.
                return true;
            }

            if (HasIdleConnections())
                return true;

            // Disarm, then look again: an enqueue whose arm attempt still saw 1 published its connection
            // before this exchange (both sides are full fences), so the re-check sees it and this loop
            // re-arms; a later enqueue sees 0 and starts a new loop instead.
            Interlocked.Exchange(ref _scavengerArmed, 0);
            return HasIdleConnections() && Interlocked.CompareExchange(ref _scavengerArmed, 1, 0) == 0;
        }

        private bool HasIdleConnections()
        {
            foreach (var kvp in _idleConnections)
            {
                if (!kvp.Value.IsEmpty)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Closes the idle connections that expired, died or hold unexpected bytes, the longest idle first,
        /// and unmaps the stacks it emptied. Internal for tests (#857).
        /// </summary>
        internal void ScavengeIdleConnections(DateTime nowUtc)
        {
            foreach (var kvp in _idleConnections)
            {
                var key = kvp.Key;
                var idle = kvp.Value;
                int toScan = idle.Count;

                // From the cold end: requests take and return connections at the other end, so the positions
                // below them stay put while the pass runs. One connection is out at a time, so its socket
                // is checked outside the stack's lock and a racing acquire still finds the others.
                int index = 0;
                for (int i = 0; i < toScan; i++)
                {
                    if (!idle.TryTakeAt(index, out var connection))
                        break;

                    if (IsConnectionReusable(connection, nowUtc))
                    {
                        // Through EnqueueIdle: a Dispose that drained while this connection was out of the
                        // stack, or a remover that unmapped the stack, cannot orphan it (#857). It keeps its
                        // place: an idle connection does not get hotter by being checked (#852).
                        EnqueueIdle(key, connection, index);
                        index++;
                    }
                    else
                    {
                        connection.Dispose();
                    }
                }

                // Unmap only this stack, and only while it is still the mapped one; an enqueue that raced
                // the removal is re-homed by the drain here or by the enqueuer's own re-check (#857).
                if (idle.IsEmpty && TryRemoveExact(_idleConnections, key, idle))
                    ReHome(key, idle);
            }
        }

        private bool IsConnectionReusable(PooledConnection connection, DateTime nowUtc)
        {
            if (connection == null || !connection.IsAlive)
                return false;

            if ((nowUtc - connection.LastUsed) >= _connectionIdleTimeout)
                return false;

            if (HasUnexpectedData(connection))
                return false;

            return true;
        }

        /// <summary>
        /// Stops the idle-connection scavenger, fails every request waiting for a per-host permit with
        /// <see cref="ObjectDisposedException"/>, and closes every idle pooled connection and the connection
        /// of every outstanding lease (a lease whose connection moved to another owner keeps it).
        /// Idempotent.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            // First: permit waiters complete instead of waiting on semaphores nobody releases (#858), and
            // the idle scavenger stops (its delay is on the same token, #849).
            try
            {
                _lifetimeCts.Cancel();
            }
            catch { /* best effort: a linked callback threw */ }

            // No wait for the scavenger: a pass still running re-enqueues through EnqueueIdle, which sees
            // _disposed after its enqueue and closes the connection, so the drain below orphans nothing (#857).

            // Drain all idle stacks, dispose each connection
            foreach (var kvp in _idleConnections)
                DrainAndDispose(kvp.Value);
            _idleConnections.Clear();

            // Outstanding leases: close their connections; a read or write in flight fails (#858).
            ConnectionLease[] outstanding;
            lock (_leaseLock)
            {
                outstanding = new ConnectionLease[_activeLeases.Count];
                _activeLeases.CopyTo(outstanding);
                _activeLeases.Clear();
            }

            foreach (var lease in outstanding)
            {
                try { lease.Dispose(); }
                catch { /* best effort */ }
            }

            // The semaphores are dropped, never disposed: a lease still holding a permit releases it
            // later, and SemaphoreSlim.Dispose neither completes async waiters nor tolerates a later
            // Release (#858).
            _semaphores.Clear();
        }
    }
}
