using System;
using System.Collections.Generic;
using System.Threading;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Capability-scoped context provided during plugin initialization.
    /// The context is sealed when <see cref="IHttpPlugin.InitializeAsync"/> completes, fails or is
    /// cancelled; <see cref="RegisterInterceptor(IHttpInterceptor, InterceptorPlacement)"/> then throws
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    /// <remarks>
    /// The capabilities are a guard against accidents, not a security boundary (see
    /// <see cref="PluginCapabilities"/>): a plugin is trusted code in the application's process. Register only
    /// plugins you would also trust without the guard.
    /// </remarks>
    public sealed class PluginContext
    {
        private readonly string _pluginName;
        private readonly PluginCapabilities _capabilities;
        private readonly Action<string> _diagnostics;
        // Guards _registeredInterceptors, _outermostInterceptors and every write of _sealed (#543): a plugin
        // may call RegisterInterceptor from any thread, racing Seal.
        private readonly object _sync = new object();
        // InterceptorPlacement.Innermost contributions, in registration order.
        private readonly List<IHttpInterceptor> _registeredInterceptors = new List<IHttpInterceptor>();
        // InterceptorPlacement.Outermost contributions, in registration order (#562).
        private readonly List<IHttpInterceptor> _outermostInterceptors = new List<IHttpInterceptor>();
        private readonly UHttpClientOptions _optionsSnapshot;
        // Written under _sync; read lock-free with Volatile for the fast rejection of a late call.
        private bool _sealed;

        internal PluginContext(
            UHttpClientOptions optionsSnapshot,
            string pluginName,
            PluginCapabilities capabilities,
            Action<string> diagnostics)
        {
            _optionsSnapshot = optionsSnapshot?.Clone() ?? throw new ArgumentNullException(nameof(optionsSnapshot));
            _pluginName = pluginName ?? string.Empty;
            _capabilities = capabilities;
            _diagnostics = diagnostics;
        }

        /// <summary>
        /// Mutable plugin-local snapshot captured during initialization.
        /// Mutating this instance does not affect the owning client.
        /// </summary>
        /// <remarks>
        /// Every plugin gets the full snapshot, whatever its <see cref="Capabilities"/>: it includes the default
        /// headers, the proxy credentials, the transport and the interceptor instances. Do not log it.
        /// </remarks>
        public UHttpClientOptions OptionsSnapshot => _optionsSnapshot;

        /// <summary>The capabilities this plugin was granted.</summary>
        public PluginCapabilities Capabilities => _capabilities;

        /// <summary>
        /// Seals the context (#543) and returns an immutable copy of the
        /// <see cref="InterceptorPlacement.Innermost"/> contributions, in registration order, with the
        /// <see cref="InterceptorPlacement.Outermost"/> ones in <paramref name="outermost"/>. Called once by
        /// the client when InitializeAsync completes, fails or is cancelled.
        /// </summary>
        internal IReadOnlyList<IHttpInterceptor> Seal(out IReadOnlyList<IHttpInterceptor> outermost)
        {
            lock (_sync)
            {
                Volatile.Write(ref _sealed, true);
                outermost = _outermostInterceptors.Count == 0
                    ? Array.Empty<IHttpInterceptor>()
                    : _outermostInterceptors.ToArray();
                return _registeredInterceptors.Count == 0
                    ? Array.Empty<IHttpInterceptor>()
                    : _registeredInterceptors.ToArray();
            }
        }

        /// <summary>Adds an interceptor to the client pipeline at <see cref="InterceptorPlacement.Innermost"/>, inside (after) the interceptors configured in <see cref="UHttpClientOptions.Interceptors"/>. When the plugin does not hold every mutation capability the interceptor is wrapped in a guard that reports accidental use of a missing one as a <see cref="PluginException"/>; the guard is not a security boundary (<see cref="PluginCapabilities"/>). Call during initialization only: the context is sealed once <see cref="IHttpPlugin.InitializeAsync"/> completes, fails or is cancelled.</summary>
        /// <param name="interceptor">The interceptor to add.</param>
        /// <exception cref="InvalidOperationException">The context is sealed: <see cref="IHttpPlugin.InitializeAsync"/> has already completed, failed or been cancelled. Checked first, so a late call fails this way whatever its argument.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="interceptor"/> is null.</exception>
        /// <exception cref="PluginException">The plugin holds no interceptor capability.</exception>
        public void RegisterInterceptor(IHttpInterceptor interceptor)
        {
            RegisterInterceptor(interceptor, InterceptorPlacement.Innermost);
        }

        /// <summary>Adds an interceptor to the client pipeline at the given <paramref name="placement"/> relative to the interceptors configured in <see cref="UHttpClientOptions.Interceptors"/> (#562). When the plugin does not hold every mutation capability the interceptor is wrapped in a guard that reports accidental use of a missing one as a <see cref="PluginException"/>; the guard is not a security boundary (<see cref="PluginCapabilities"/>). Call during initialization only: the context is sealed once <see cref="IHttpPlugin.InitializeAsync"/> completes, fails or is cancelled.</summary>
        /// <remarks><para>The guard calls <see cref="IHttpInterceptor.Wrap"/> when the pipeline is built and shares the result between requests. The interceptor must therefore pass at least one of the handler, the <see cref="RequestContext"/> or the request it received on to the next dispatch, so the guard can tell which request the call belongs to; a call that replaces all three fails with <see cref="PluginException"/>. Only when dispatches of the same context or request overlap does the guard call Wrap again, for the later one.</para>
        /// <para>The client validates the interceptor order (<see cref="InterceptorRole"/>) of the whole chain after placement, when the plugin's initialization completes; an unsafe order fails the registration with <see cref="PluginException"/> and shuts the plugin down. The ordering among several plugins and contributions is described on <see cref="InterceptorPlacement"/>.</para></remarks>
        /// <param name="interceptor">The interceptor to add.</param>
        /// <param name="placement">Where the interceptor sits: <see cref="InterceptorPlacement.Innermost"/> (what <see cref="RegisterInterceptor(IHttpInterceptor)"/> uses) or <see cref="InterceptorPlacement.Outermost"/>.</param>
        /// <exception cref="InvalidOperationException">The context is sealed: <see cref="IHttpPlugin.InitializeAsync"/> has already completed, failed or been cancelled. Checked first, so a late call fails this way whatever its arguments.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="interceptor"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="placement"/> is not a defined <see cref="InterceptorPlacement"/> value.</exception>
        /// <exception cref="PluginException">The plugin holds no interceptor capability.</exception>
        public void RegisterInterceptor(IHttpInterceptor interceptor, InterceptorPlacement placement)
        {
            if (Volatile.Read(ref _sealed))
                throw CreateSealedException();

            if (interceptor == null)
                throw new ArgumentNullException(nameof(interceptor));

            if (placement != InterceptorPlacement.Innermost && placement != InterceptorPlacement.Outermost)
                throw new ArgumentOutOfRangeException(nameof(placement), placement, "Unknown interceptor placement.");

            var canObserve = (_capabilities & PluginCapabilities.ObserveRequests) != 0
                || (_capabilities & PluginCapabilities.ReadOnlyMonitoring) != 0;
            var canMutateRequest = (_capabilities & PluginCapabilities.MutateRequests) != 0;
            var canMutateResponse = (_capabilities & PluginCapabilities.MutateResponses) != 0;
            var canHandleErrors = (_capabilities & PluginCapabilities.HandleErrors) != 0;
            var canRedispatch = (_capabilities & PluginCapabilities.AllowRedispatch) != 0;
            if (!canObserve && !canMutateRequest && !canMutateResponse && !canHandleErrors)
            {
                throw new PluginException(
                    _pluginName,
                    "initialize",
                    "Plugin does not have interceptor capabilities.");
            }

            var contribution = canMutateRequest && canMutateResponse && canHandleErrors && canRedispatch
                ? interceptor
                : new CapabilityEnforcedInterceptor(
                    _pluginName,
                    interceptor,
                    _capabilities,
                    canMutateRequest,
                    canMutateResponse,
                    canHandleErrors);

            lock (_sync)
            {
                // Re-checked under the lock Seal takes: a call racing Seal is either in the sealed copy or rejected.
                if (_sealed)
                    throw CreateSealedException();

                if (placement == InterceptorPlacement.Outermost)
                    _outermostInterceptors.Add(contribution);
                else
                    _registeredInterceptors.Add(contribution);
            }
        }

        private InvalidOperationException CreateSealedException()
        {
            return new InvalidOperationException(
                "Plugin '" + _pluginName + "' called RegisterInterceptor after InitializeAsync finished; " +
                "interceptors can only be registered during initialization.");
        }

        /// <summary>Writes a diagnostics message attributed to this plugin.</summary>
        /// <exception cref="PluginException">The plugin holds neither <see cref="PluginCapabilities.Diagnostics"/> nor <see cref="PluginCapabilities.ReadOnlyMonitoring"/>.</exception>
        public void LogDiagnostic(string message)
        {
            if ((_capabilities & PluginCapabilities.Diagnostics) == 0 &&
                (_capabilities & PluginCapabilities.ReadOnlyMonitoring) == 0)
            {
                throw new PluginException(
                    _pluginName,
                    "diagnostics",
                    "Plugin does not have diagnostics capability.");
            }

            _diagnostics?.Invoke(message ?? string.Empty);
        }
    }
}
