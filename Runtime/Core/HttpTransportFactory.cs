#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Thread-safe factory for HTTP transport instances.
    /// <see cref="Default"/> is read lock-free once the singleton exists; it is created under a lock,
    /// and a factory exception is not cached, so a later read retries the factory (#526).
    /// Register a factory via <c>Register</c>. The default raw-socket transport is
    /// registered by TurboHTTP's startup bootstrap (a RuntimeInitializeOnLoadMethod in the
    /// TurboHTTP.Complete assembly) through <c>RawSocketTransport.EnsureRegistered()</c>.
    /// </summary>
    /// <remarks>
    /// The registered factories and <see cref="SetForTesting"/> must produce TurboHTTP's own transports
    /// (<c>RawSocketTransport</c> or a TurboHTTP.Testing transport): third-party
    /// <see cref="IHttpTransport"/> implementations are not supported in 1.0 (see <see cref="IHttpTransport"/>).
    /// <para>
    /// The factory owns the default singleton its registered factory created: every <c>Register</c>
    /// overload, <see cref="SetForTesting"/> and <see cref="Reset"/> dispose that created default when
    /// they replace it (#528), so its pooled sockets and HTTP/2 read loops do not leak. Requests still in
    /// flight on it fail, so register before sending requests. A transport passed to
    /// <see cref="SetForTesting"/> stays owned by the caller and is never disposed by the factory.
    /// A <c>Register</c> factory that returns the instance the previous factory created gets a disposed
    /// transport (the new factory runs lazily, after the replaced default was disposed): return a new
    /// instance, or pin an existing one with <see cref="SetForTesting"/>.
    /// </para>
    /// </remarks>
    public static class HttpTransportFactory
    {
        private static volatile Func<IHttpTransport> _factory;
        private static volatile Func<TlsBackend, IHttpTransport> _backendFactory;
        private static volatile Func<TlsBackend, ConnectionPoolOptions, Http2Options, IHttpTransport> _advancedFactory;
        private static volatile Func<TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions, IHttpTransport> _advancedFactoryWithStreaming;
        // The current default slot; replaced (never mutated, except its Value) under _lock.
        private static volatile DefaultSlot _slot;
        private static volatile Func<TransportCapabilities> _capabilities;
        private static readonly object _lock = new object();

        /// <summary>
        /// One registration's default singleton. <see cref="Value"/> is written once, under
        /// <c>_lock</c>, and read lock-free by <see cref="Default"/>. A failed creation leaves it null
        /// (no exception caching, #526), so the next read runs the factory again.
        /// </summary>
        private sealed class DefaultSlot
        {
            internal readonly Func<IHttpTransport> Factory;
            // True when the value came from SetForTesting: the caller owns it, the factory never disposes it.
            internal readonly bool IsOverride;
            internal volatile IHttpTransport Value;
            // True while Factory runs. Guarded by _lock, so only the creating thread can see it set.
            internal bool Creating;

            internal DefaultSlot(Func<IHttpTransport> factory)
            {
                Factory = factory;
            }

            internal DefaultSlot(IHttpTransport transport)
            {
                Value = transport;
                IsOverride = true;
            }
        }

        /// <summary>
        /// Register transport factory functions. The default singleton is created by
        /// <paramref name="factory"/> on the first <see cref="Default"/> read. A default the previous
        /// registration's factory already created is disposed (see the class remarks).
        /// </summary>
        /// <param name="factory">Factory for the default (Auto) transport singleton.</param>
        /// <param name="backendFactory">Optional factory for creating transport instances with a specific TLS backend.</param>
        public static void Register(
            Func<IHttpTransport> factory,
            Func<TlsBackend, IHttpTransport> backendFactory = null)
        {
            Register(factory, backendFactory, (Func<TlsBackend, ConnectionPoolOptions, Http2Options, IHttpTransport>)null);
        }

        /// <summary>
        /// Register transport factory functions including advanced option support. A default the
        /// previous registration's factory already created is disposed (see the class remarks).
        /// </summary>
        /// <param name="factory">Factory for the default (Auto) transport singleton.</param>
        /// <param name="backendFactory">Optional factory for creating transport instances with a specific TLS backend.</param>
        /// <param name="advancedFactory">Optional factory for creating transport instances with advanced options.</param>
        public static void Register(
            Func<IHttpTransport> factory,
            Func<TlsBackend, IHttpTransport> backendFactory,
            Func<TlsBackend, ConnectionPoolOptions, Http2Options, IHttpTransport> advancedFactory)
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            IHttpTransport replaced;
            lock (_lock)
            {
                replaced = DetachFactoryCreatedLocked();
                _factory = factory;
                _backendFactory = backendFactory;
                _advancedFactory = advancedFactory;
                _advancedFactoryWithStreaming = null;
                _capabilities = null;
                _slot = new DefaultSlot(factory);
            }

            DisposeReplaced(replaced);
        }

        /// <summary>
        /// Register transport factory functions including streaming option support. A default the
        /// previous registration's factory already created is disposed (see the class remarks).
        /// </summary>
        public static void Register(
            Func<IHttpTransport> factory,
            Func<TlsBackend, IHttpTransport> backendFactory,
            Func<TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions, IHttpTransport> advancedFactory)
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            IHttpTransport replaced;
            lock (_lock)
            {
                replaced = DetachFactoryCreatedLocked();
                _factory = factory;
                _backendFactory = backendFactory;
                _advancedFactory = null;
                _advancedFactoryWithStreaming = advancedFactory;
                _capabilities = null;
                _slot = new DefaultSlot(factory);
            }

            DisposeReplaced(replaced);
        }

        /// <summary>
        /// Registers the given factories and capabilities probe unless exactly these factories are
        /// already the current registration with a live default, in which case only the probe is
        /// set and the default singleton (created or not) is kept. Returns true when it registered.
        /// <c>RawSocketTransport.EnsureRegistered()</c> uses this with cached delegates, so calling
        /// it again (startup code, the bootstrap after
        /// <see cref="DetachCreatedDefault"/>) never drops a default that clients already share
        /// (#275). Any other registration, <see cref="SetForTesting"/> or <see cref="Reset"/> in
        /// between makes the next call register again. When it registers, a default the previous
        /// registration's factory created is disposed.
        /// </summary>
        internal static bool RegisterUnlessCurrent(
            Func<IHttpTransport> factory,
            Func<TlsBackend, IHttpTransport> backendFactory,
            Func<TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions, IHttpTransport> advancedFactory,
            Func<TransportCapabilities> capabilities)
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            IHttpTransport replaced = null;
            bool current;
            lock (_lock)
            {
                var slot = _slot;
                current = slot != null &&
                          !slot.IsOverride &&
                          ReferenceEquals(_factory, factory) &&
                          ReferenceEquals(_backendFactory, backendFactory) &&
                          _advancedFactory == null &&
                          ReferenceEquals(_advancedFactoryWithStreaming, advancedFactory);
                if (!current)
                {
                    replaced = DetachFactoryCreatedLocked();
                    SetRegistrationLocked(factory, backendFactory, advancedFactory);
                }

                _capabilities = capabilities;
            }

            DisposeReplaced(replaced);
            return !current;
        }

        /// <summary>
        /// Registers the given factories and capabilities probe only when nothing is registered (no
        /// factory and no <see cref="SetForTesting"/> transport); otherwise changes nothing. Returns
        /// true when it registered. The Transport module initializer uses it, so an initializer that
        /// runs late (for example inside a custom factory, at the first touch of the Transport
        /// assembly) never replaces an application's registration (#859); the explicit
        /// <c>RawSocketTransport.EnsureRegistered()</c> keeps its replacing behaviour.
        /// </summary>
        internal static bool RegisterIfNone(
            Func<IHttpTransport> factory,
            Func<TlsBackend, IHttpTransport> backendFactory,
            Func<TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions, IHttpTransport> advancedFactory,
            Func<TransportCapabilities> capabilities)
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            lock (_lock)
            {
                if (_slot != null || _factory != null)
                    return false;

                SetRegistrationLocked(factory, backendFactory, advancedFactory);
                _capabilities = capabilities;
                return true;
            }
        }

        private static void SetRegistrationLocked(
            Func<IHttpTransport> factory,
            Func<TlsBackend, IHttpTransport> backendFactory,
            Func<TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions, IHttpTransport> advancedFactory)
        {
            _factory = factory;
            _backendFactory = backendFactory;
            _advancedFactory = null;
            _advancedFactoryWithStreaming = advancedFactory;
            _slot = new DefaultSlot(factory);
        }

        /// <summary>
        /// Registers how the current transport reports its <see cref="TransportCapabilities"/>.
        /// Call it after <see cref="Register(Func{IHttpTransport}, Func{TlsBackend, IHttpTransport})"/>:
        /// every <c>Register</c> overload and <see cref="Reset"/> clear it, because capabilities belong
        /// to the registered transport. The probe runs on each <see cref="Capabilities"/> read, so it
        /// must be cheap, thread-safe and must not throw; registering it does not run it.
        /// </summary>
        /// <param name="capabilities">Probe returning the transport's capabilities; null clears them.</param>
        public static void RegisterCapabilities(Func<TransportCapabilities> capabilities)
        {
            lock (_lock)
            {
                _capabilities = capabilities;
            }
        }

        /// <summary>
        /// Capabilities the registered transport reports (see <see cref="RegisterCapabilities"/>);
        /// <see cref="TransportCapabilities.None"/> when nothing is registered.
        /// </summary>
        public static TransportCapabilities Capabilities
        {
            get
            {
                var probe = _capabilities;
                return probe == null ? TransportCapabilities.None : probe();
            }
        }

        /// <summary>
        /// Get the default transport singleton. Lock-free once it exists; the first read creates it
        /// with the registered factory under a lock. An exception from the factory reaches this
        /// caller and is not cached: the next read runs the factory again.
        /// </summary>
        public static IHttpTransport Default
        {
            get
            {
                var slot = _slot;
                var value = slot?.Value;
                return value ?? CreateDefault();
            }
        }

        private static IHttpTransport CreateDefault()
        {
            // Creation runs under _lock (the issue's "null-checked field under the lock", #526): only one
            // thread creates, a failed creation leaves the slot empty, and the registration and detach
            // paths see a consistent slot. Monitor is re-entrant, so a factory that touches the Transport
            // assembly for the first time and runs its module initializer (RegisterIfNone) does not
            // deadlock; the initializer sees this registration and leaves it in place (#859).
            lock (_lock)
            {
                var slot = _slot;
                if (slot == null)
                    throw new InvalidOperationException(
                        "No default transport configured. " +
                        "Ensure TurboHTTP.Transport and TurboHTTP.Complete are included in the build " +
                        "(the platform must not be WebGL), or call " +
                        "RawSocketTransport.EnsureRegistered() at startup.");

                var existing = slot.Value;
                if (existing != null)
                    return existing;

                if (slot.Creating)
                    throw new InvalidOperationException(
                        "The default transport factory read HttpTransportFactory.Default while creating it.");

                IHttpTransport created;
                slot.Creating = true;
                try
                {
                    created = slot.Factory();
                }
                finally
                {
                    slot.Creating = false;
                }

                if (ReferenceEquals(_slot, slot))
                    slot.Value = created;
                // else: the factory itself replaced the registration (re-entrant Register on this thread);
                // the caller still gets the transport it asked for, as with the former Lazy, and the
                // replaced slot is no longer reachable by the next read.
                return created;
            }
        }

        /// <summary>
        /// Create a new transport instance with the specified TLS backend.
        /// Unlike <see cref="Default"/>, this creates a fresh (non-singleton) instance
        /// that the caller owns and must dispose.
        /// Falls back to the default factory if no backend-specific factory was registered.
        /// </summary>
        public static IHttpTransport CreateWithBackend(TlsBackend tlsBackend)
        {
            var backendFactory = _backendFactory;
            if (backendFactory != null)
                return backendFactory(tlsBackend);

            // Fallback: no backend-aware factory registered, use default
            var factory = _factory;
            if (factory == null)
                throw new InvalidOperationException(
                    "No transport factory configured. " +
                    "Ensure TurboHTTP.Transport is included in your project.");
            return factory();
        }

        /// <summary>
        /// Create a new transport instance with TLS backend plus advanced transport options.
        /// Unlike <see cref="Default"/>, this creates a fresh (non-singleton) instance
        /// that the caller owns and must dispose.
        /// Falls back to <see cref="CreateWithBackend"/> if no advanced factory was registered.
        /// </summary>
        public static IHttpTransport CreateWithOptions(
            TlsBackend tlsBackend,
            ConnectionPoolOptions poolOptions,
            Http2Options http2Options)
        {
            var advancedFactory = _advancedFactory;
            if (advancedFactory != null)
                return advancedFactory(tlsBackend, poolOptions, http2Options);

            return CreateWithBackend(tlsBackend);
        }

        /// <summary>
        /// Create a new transport instance with TLS backend, connection-pool options,
        /// HTTP/2 options, and streaming-path thresholds.
        /// </summary>
        public static IHttpTransport CreateWithOptions(
            TlsBackend tlsBackend,
            ConnectionPoolOptions poolOptions,
            Http2Options http2Options,
            StreamingOptions streamingOptions)
        {
            var advancedFactoryWithStreaming = _advancedFactoryWithStreaming;
            if (advancedFactoryWithStreaming != null)
                return advancedFactoryWithStreaming(tlsBackend, poolOptions, http2Options, streamingOptions);

            return CreateWithOptions(tlsBackend, poolOptions, http2Options);
        }

        /// <summary>
        /// Set a transport directly for testing (bypasses factory). The registered factories stay in
        /// place for <see cref="CreateWithBackend"/> and <see cref="CreateWithOptions(TlsBackend, ConnectionPoolOptions, Http2Options)"/>.
        /// A default the registered factory already created is disposed, unless it is
        /// <paramref name="transport"/> itself (<c>SetForTesting(HttpTransportFactory.Default)</c> pins
        /// the live default and hands it to the caller); <paramref name="transport"/> stays owned by the
        /// caller (the factory never disposes it).
        /// </summary>
        public static void SetForTesting(IHttpTransport transport)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            IHttpTransport replaced;
            lock (_lock)
            {
                replaced = DetachFactoryCreatedLocked();
                // Pinning the live default (SetForTesting(Default)) hands it to the caller: not disposed.
                if (ReferenceEquals(replaced, transport))
                    replaced = null;
                _slot = new DefaultSlot(transport);
            }

            DisposeReplaced(replaced);
        }

        /// <summary>
        /// Detaches the default transport singleton if <see cref="Default"/> has already created
        /// it and returns it so the caller can dispose it; returns null when nothing was created.
        /// The registered factories stay in place, so the next <see cref="Default"/> read creates
        /// a fresh singleton. The startup bootstrap uses this so that Enter Play Mode without a
        /// domain reload disposes the previous session's transport (sockets, HTTP/2 read loops)
        /// instead of leaking it when it registers the defaults again. A <see cref="SetForTesting"/>
        /// transport is never detached: its caller owns it.
        /// </summary>
        internal static IHttpTransport DetachCreatedDefault()
        {
            lock (_lock)
            {
                var created = DetachFactoryCreatedLocked();
                var factory = _factory;
                if (created != null && factory != null)
                    _slot = new DefaultSlot(factory);
                return created;
            }
        }

        // Detaches the default the registered factory created (never a SetForTesting transport, which
        // its caller owns) so the replacing call can dispose it after leaving the lock. Call under _lock.
        private static IHttpTransport DetachFactoryCreatedLocked()
        {
            var slot = _slot;
            if (slot == null || slot.IsOverride)
                return null;

            var created = slot.Value;
            if (created != null)
                _slot = null;
            return created;
        }

        // Disposes a detached default outside _lock (Dispose can block on connection teardown). The
        // registration already succeeded, so a failing Dispose is reported (type only) instead of thrown.
        private static void DisposeReplaced(IHttpTransport replaced)
        {
            if (replaced == null)
                return;

            try
            {
                replaced.Dispose();
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log("TurboHTTP: disposing the replaced default transport failed", ex);
            }
        }

        /// <summary>
        /// Reset to initial state. For testing only.
        /// Clears the factories, the registered capabilities and the default. A default the registered
        /// factory created is disposed; a transport passed to <see cref="SetForTesting"/> is only
        /// dropped, because its caller owns it.
        /// </summary>
        public static void Reset()
        {
            IHttpTransport replaced;
            lock (_lock)
            {
                replaced = DetachFactoryCreatedLocked();
                _factory = null;
                _backendFactory = null;
                _advancedFactory = null;
                _advancedFactoryWithStreaming = null;
                _capabilities = null;
                _slot = null;
            }

            DisposeReplaced(replaced);
        }
    }
}
