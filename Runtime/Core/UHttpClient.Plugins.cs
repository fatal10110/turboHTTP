using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    // Plugin registration, unregistration and shutdown, and the pipeline rebuild they cause. The fields and their locks
    // are declared in UHttpClient.cs.
    public sealed partial class UHttpClient
    {
        /// <summary>
        /// Registers a plugin and initializes it asynchronously.
        /// </summary>
        /// <remarks>
        /// Registration reserves the plugin name under the plugin lifecycle gate, then releases the gate
        /// before <see cref="IHttpPlugin.InitializeAsync"/> runs (#559). It never waits for another plugin's
        /// initialization or shutdown (#1507), so a plugin may register (or unregister) other plugins from
        /// its own <see cref="IHttpPlugin.InitializeAsync"/> or <see cref="IHttpPlugin.ShutdownAsync"/>
        /// without deadlocking, and registrations of different plugins initialize concurrently. Each
        /// plugin's interceptors are added to the pipeline when its initialization completes, in
        /// completion order (see <see cref="InterceptorPlacement"/> for where they sit). A plugin whose
        /// initialization is in progress is not yet registered: <see cref="GetRegisteredPlugins"/> omits
        /// it, <see cref="UnregisterPluginAsync"/> of its name throws <see cref="PluginException"/>, and
        /// registering a second plugin with the same name fails. Registering a name whose
        /// <see cref="UnregisterPluginAsync"/> shutdown is still in progress also fails, so the same
        /// instance is never initialized while it shuts down. The <see cref="PluginContext"/> is sealed
        /// when initialization completes, fails or is cancelled (#543).
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="plugin"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">The client is disposed, or was disposed before the
        /// initialized plugin could be added (the plugin is then shut down).</exception>
        /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled before or during
        /// initialization; the plugin is not registered.</exception>
        /// <exception cref="PluginException">A plugin with the same name is registered, being registered or
        /// still shutting down after <see cref="UnregisterPluginAsync"/>; initialization failed for a reason
        /// other than the cancellation of <paramref name="ct"/>; or the contributed interceptors violate the
        /// interceptor order or cannot be composed (the plugin is then shut down).</exception>
        public async Task RegisterPluginAsync(IHttpPlugin plugin, CancellationToken ct = default)
        {
            if (plugin == null)
                throw new ArgumentNullException(nameof(plugin));

            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            var pluginName = string.IsNullOrWhiteSpace(plugin.Name) ? plugin.GetType().FullName : plugin.Name;

            // The gate is held only to reserve the name, never across another plugin's InitializeAsync (#559)
            // or ShutdownAsync (#1507).
            await _pluginLifecycleGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_pluginLock)
                {
                    ThrowIfDisposed();
                    if (FindPluginByName_NoLock(pluginName) != null || IsPendingPluginName_NoLock(pluginName))
                    {
                        throw new PluginException(
                            pluginName,
                            "register",
                            $"Plugin '{pluginName}' is already registered.");
                    }

                    // Failing fast instead of waiting: the shutdown may be the caller's own (a plugin
                    // re-registering itself from its ShutdownAsync), which a wait would deadlock (#1507).
                    if (IsShuttingDownPluginName_NoLock(pluginName))
                    {
                        throw new PluginException(
                            pluginName,
                            "register",
                            $"Plugin '{pluginName}' is still shutting down; await its unregistration before registering it again.");
                    }

                    _pendingPluginNames.Add(pluginName);
                }
            }
            finally
            {
                _pluginLifecycleGate.Release();
            }

            try
            {
                await InitializeAndAddPluginAsync(plugin, pluginName, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_pluginLock)
                {
                    _pendingPluginNames.Remove(pluginName);
                }
            }
        }

        private async Task InitializeAndAddPluginAsync(IHttpPlugin plugin, string pluginName, CancellationToken ct)
        {
            var context = new PluginContext(
                _options.Clone(),
                pluginName,
                plugin.Capabilities,
                message => TurboDiagnostics.Log("[TurboHTTP][Plugin:" + pluginName + "] " + message));

            IReadOnlyList<IHttpInterceptor> contributions;
            IReadOnlyList<IHttpInterceptor> outermostContributions;
            try
            {
                await plugin.InitializeAsync(context, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The caller's own cancellation keeps the library's cancellation contract (#559). One catch
                // clause, not a `when` filter: IL2CPP lets a later clause catch a filtered rethrow (#320).
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                    throw;

                throw new PluginException(
                    pluginName,
                    "initialize",
                    $"Plugin '{pluginName}' failed during initialization.",
                    ex);
            }
            finally
            {
                // Sealed on every path, so a plugin that kept the context cannot add an interceptor the
                // registration never sees (#543). The registration holds this immutable copy.
                contributions = context.Seal(out outermostContributions);
            }

            var registration = new PluginRegistration(
                plugin,
                contributions,
                outermostContributions,
                PluginLifecycleState.Initialized);

            string orderViolation = null;
            Exception compositionError = null;
            lock (_pluginLock)
            {
                // Re-checked under the lock Dispose clears _plugins under: a plugin added here is
                // either seen (and shut down) by Dispose, or not added at all (#178).
                if (Volatile.Read(ref _disposed) == 0)
                {
                    var combined = BuildCombinedInterceptors_NoLock(registration);
                    orderViolation = InterceptorOrdering.FindViolation(combined);
                    if (orderViolation == null)
                    {
                        // Composed before the plugin is added, so a contributed interceptor whose
                        // Wrap throws or returns null leaves the registered set and _pipeline as they
                        // were; a null _pipeline only ever means disposed (#561, #558).
                        DispatchFunc pipeline = null;
                        try
                        {
                            pipeline = new InterceptorPipeline(combined, _transport).Pipeline;
                        }
                        catch (Exception ex)
                        {
                            compositionError = ex;
                        }

                        if (compositionError == null)
                        {
                            _plugins.Add(registration);
                            _pipeline = pipeline;
                            return;
                        }
                    }
                }
            }

            // Initialized but not registered: shut it down here, nobody else owns it.
            await ShutdownUnregisteredPluginAsync(registration).ConfigureAwait(false);

            if (orderViolation != null)
            {
                // #562: say where the contributions were placed, so the plugin author can move them.
                throw new PluginException(
                    pluginName,
                    "register",
                    orderViolation + " Plugin interceptors are placed inside (after) the configured interceptors " +
                    "unless registered with InterceptorPlacement.Outermost, which places them outside (before) them.");
            }

            if (compositionError != null)
            {
                throw new PluginException(
                    pluginName,
                    "register",
                    $"Plugin '{pluginName}' contributed an interceptor that could not be composed.",
                    compositionError);
            }

            throw new ObjectDisposedException(nameof(UHttpClient));
        }

        private bool IsPendingPluginName_NoLock(string pluginName)
        {
            for (int i = 0; i < _pendingPluginNames.Count; i++)
            {
                if (string.Equals(_pendingPluginNames[i], pluginName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Unregisters a plugin by name and shuts it down asynchronously.
        /// </summary>
        /// <remarks>
        /// Removes the plugin and its interceptors from the pipeline under the plugin lifecycle gate, then
        /// releases the gate before the plugin's <see cref="IHttpPlugin.ShutdownAsync"/> runs (#1507). The
        /// name stays reserved until that shutdown ends: <see cref="RegisterPluginAsync"/> or
        /// <see cref="UnregisterPluginAsync"/> of the same name meanwhile throws <see cref="PluginException"/>
        /// at once instead of waiting, while other plugins register and unregister normally. So a plugin may
        /// register or unregister other plugins from its own <see cref="IHttpPlugin.ShutdownAsync"/>, and
        /// one that re-registers or unregisters itself there fails fast; neither deadlocks. A name that is
        /// not registered is ignored. A plugin whose <see cref="RegisterPluginAsync"/> is still initializing
        /// it is not registered yet and cannot be unregistered: the call throws instead of reporting success
        /// for a plugin that is added when its initialization completes; await the registration first.
        /// The shutdown is given a token cancelled by <paramref name="ct"/> and at
        /// <see cref="UHttpClientOptions.PluginShutdownTimeout"/>.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="pluginName"/> is null or whitespace.</exception>
        /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled while waiting for
        /// the plugin lifecycle gate, or during the plugin's shutdown (the plugin is removed from the pipeline
        /// either way).</exception>
        /// <exception cref="PluginException">A registration of <paramref name="pluginName"/> is still
        /// initializing the plugin; the plugin is still shutting down after an earlier unregistration; or the
        /// plugin's shutdown failed or timed out after <see cref="UHttpClientOptions.PluginShutdownTimeout"/>
        /// (the plugin is removed from the pipeline either way).</exception>
        public async Task UnregisterPluginAsync(string pluginName, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(pluginName))
                throw new ArgumentException("Plugin name is required.", nameof(pluginName));

            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            PluginRegistration registration;
            await _pluginLifecycleGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();

                lock (_pluginLock)
                {
                    registration = FindPluginByName_NoLock(pluginName);
                    if (registration == null)
                    {
                        // Initializing, not registered: a silent return would let the registration commit the
                        // plugin after this call reported success.
                        if (IsPendingPluginName_NoLock(pluginName))
                        {
                            throw new PluginException(
                                pluginName,
                                "unregister",
                                $"Plugin '{pluginName}' is still initializing; await its registration before unregistering it.");
                        }

                        // Shutting down: a silent return would report a shutdown that has not ended; a wait
                        // would deadlock a plugin unregistering itself from its own ShutdownAsync (#1507).
                        if (IsShuttingDownPluginName_NoLock(pluginName))
                        {
                            throw new PluginException(
                                pluginName,
                                "unregister",
                                $"Plugin '{pluginName}' is still shutting down from an earlier unregistration.");
                        }

                        return;
                    }

                    registration.State = PluginLifecycleState.ShuttingDown;
                    _plugins.Remove(registration);
                    RebuildPipelineSnapshot_NoLock();
                    _shuttingDownPluginNames.Add(registration.Name);
                }
            }
            finally
            {
                _pluginLifecycleGate.Release();
            }

            try
            {
                await ShutdownRemovedPluginAsync(registration, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_pluginLock)
                {
                    _shuttingDownPluginNames.Remove(registration.Name);
                }
            }
        }

        // Runs outside the lifecycle gate (#1507). Caller cancellation surfaces as OperationCanceledException;
        // only the PluginShutdownTimeout is reported as a shutdown timeout.
        private async Task ShutdownRemovedPluginAsync(PluginRegistration registration, CancellationToken ct)
        {
            using var timeoutCts = new CancellationTokenSource(_options.PluginShutdownTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            try
            {
                await registration.Plugin.ShutdownAsync(linked.Token).ConfigureAwait(false);
                registration.State = PluginLifecycleState.Disposed;
            }
            catch (Exception ex)
            {
                registration.State = PluginLifecycleState.Faulted;

                // One catch clause, not `when` filters: IL2CPP lets a later clause catch a filtered
                // rethrow (#320). The caller's own cancellation wins over a timeout that fired with it.
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                    throw;

                if (ex is OperationCanceledException && timeoutCts.IsCancellationRequested)
                {
                    throw new PluginException(
                        registration.Name,
                        "shutdown",
                        $"Plugin shutdown timed out after {_options.PluginShutdownTimeout.TotalMilliseconds:F0}ms.",
                        ex);
                }

                throw new PluginException(
                    registration.Name,
                    "shutdown",
                    $"Plugin '{registration.Name}' failed during shutdown.",
                    ex);
            }
        }

        private bool IsShuttingDownPluginName_NoLock(string pluginName)
        {
            for (int i = 0; i < _shuttingDownPluginNames.Count; i++)
            {
                if (string.Equals(_shuttingDownPluginNames[i], pluginName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Gets a list of currently registered plugins.
        /// </summary>
        public IReadOnlyList<PluginDescriptor> GetRegisteredPlugins()
        {
            lock (_pluginLock)
            {
                if (_plugins.Count == 0)
                    return Array.Empty<PluginDescriptor>();

                var descriptors = new PluginDescriptor[_plugins.Count];
                for (int i = 0; i < _plugins.Count; i++)
                    descriptors[i] = _plugins[i].ToDescriptor();
                return descriptors;
            }
        }

        private Task ShutdownUnregisteredPluginAsync(PluginRegistration plugin)
        {
            plugin.State = PluginLifecycleState.ShuttingDown;
            return ShutdownPluginOnDisposeAsync(plugin);
        }

        private PluginRegistration FindPluginByName_NoLock(string pluginName)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                if (string.Equals(_plugins[i].Name, pluginName, StringComparison.OrdinalIgnoreCase))
                    return _plugins[i];
            }

            return null;
        }

        private void RebuildPipelineSnapshot_NoLock()
        {
            // Never resurrect a pipeline Dispose has cleared.
            if (Volatile.Read(ref _disposed) != 0)
            {
                _pipeline = null;
                return;
            }

            _pipeline = new InterceptorPipeline(BuildCombinedInterceptors_NoLock(null), _transport).Pipeline;
        }

        private List<IHttpInterceptor> BuildCombinedInterceptors_NoLock(PluginRegistration candidate)
        {
            // Index 0 is outermost (#562): every plugin's Outermost contributions, then the configured
            // interceptors, then every plugin's Innermost contributions; each band in registration order
            // (the candidate last), so the plugin registered first sits outside the later ones in both.
            var combined = new List<IHttpInterceptor>(_baseInterceptors.Count + 8);

            for (int i = 0; i < _plugins.Count; i++)
                AddContributions(combined, _plugins[i].OutermostInterceptors);

            if (candidate != null)
                AddContributions(combined, candidate.OutermostInterceptors);

            combined.AddRange(_baseInterceptors);

            for (int i = 0; i < _plugins.Count; i++)
                AddContributions(combined, _plugins[i].Interceptors);

            if (candidate != null)
                AddContributions(combined, candidate.Interceptors);

            return combined;
        }

        private static void AddContributions(List<IHttpInterceptor> combined, IReadOnlyList<IHttpInterceptor> contributions)
        {
            if (contributions == null)
                return;

            for (int j = 0; j < contributions.Count; j++)
            {
                if (contributions[j] != null)
                    combined.Add(contributions[j]);
            }
        }
    }
}
