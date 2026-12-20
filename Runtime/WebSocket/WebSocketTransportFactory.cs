#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using TurboHTTP.Core;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Factory registration point for default WebSocket transports.
    /// </summary>
    /// <remarks>
    /// Two slots (#1159): the built-in default, which <c>RawSocketWebSocketTransport.EnsureRegistered</c> (and the
    /// TurboHTTP.Complete startup bootstrap through it) sets, and the application override, which
    /// <see cref="Register"/> sets. <see cref="Create"/> uses the override when one is registered, so a custom
    /// factory survives the bootstrap that runs again on every play-mode entry (Enter Play Mode without a domain
    /// reload).
    /// </remarks>
    public static class WebSocketTransportFactory
    {
        // Both slots are written under Gate and read lock-free in Create: volatile keeps the published delegate
        // visible on ARM64 and 32-bit IL2CPP.
        private static volatile Func<TlsBackend, IWebSocketTransport> _overrideFactory;
        private static volatile Func<TlsBackend, IWebSocketTransport> _defaultFactory;
        private static readonly object Gate = new object();

        /// <summary>
        /// Registers the application's factory, which <see cref="Create"/> uses ahead of the built-in default; the
        /// last registration wins. <c>RawSocketWebSocketTransport.EnsureRegistered</c> and the startup bootstrap
        /// set only the built-in default, so they never replace a factory registered here.
        /// </summary>
        /// <param name="backendFactory">Creates a transport for the requested TLS backend.</param>
        /// <exception cref="ArgumentNullException"><paramref name="backendFactory"/> is null.</exception>
        public static void Register(Func<TlsBackend, IWebSocketTransport> backendFactory)
        {
            if (backendFactory == null)
                throw new ArgumentNullException(nameof(backendFactory));

            lock (Gate)
            {
                _overrideFactory = backendFactory;
            }
        }

        /// <summary>
        /// Sets the built-in default factory (TurboHTTP.WebSocket.Transport's <c>EnsureRegistered</c>): used only
        /// while no application factory is registered through <see cref="Register"/>.
        /// </summary>
        internal static void RegisterDefault(Func<TlsBackend, IWebSocketTransport> backendFactory)
        {
            if (backendFactory == null)
                throw new ArgumentNullException(nameof(backendFactory));

            lock (Gate)
            {
                _defaultFactory = backendFactory;
            }
        }

        /// <summary>
        /// Creates a transport through the factory registered with <see cref="Register"/>, else the built-in
        /// default. Throws <see cref="InvalidOperationException"/> when neither is registered.
        /// </summary>
        public static IWebSocketTransport Create(TlsBackend tlsBackend = TlsBackend.Auto)
        {
            var factory = _overrideFactory ?? _defaultFactory;
            if (factory == null)
            {
                throw new InvalidOperationException(
                    "No WebSocket transport factory configured. " +
                    "Ensure TurboHTTP.WebSocket.Transport and TurboHTTP.Complete are included in the " +
                    "build (the platform must not be WebGL), or call " +
                    "RawSocketWebSocketTransport.EnsureRegistered() at startup.");
            }

            return factory(tlsBackend);
        }

        /// <summary>Clears both slots (tests).</summary>
        internal static void Reset()
        {
            lock (Gate)
            {
                _overrideFactory = null;
                _defaultFactory = null;
            }
        }
    }
}
