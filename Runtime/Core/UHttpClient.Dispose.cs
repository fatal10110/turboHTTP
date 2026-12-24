using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    // Client disposal: plugin shutdown, then the owned interceptors and transport.
    public sealed partial class UHttpClient
    {
        /// <summary>
        /// Disposes the client without blocking: marks it disposed, unregisters every plugin and
        /// <em>starts</em> their <see cref="IHttpPlugin.ShutdownAsync"/> (each bounded by
        /// <see cref="UHttpClientOptions.PluginShutdownTimeout"/>), then immediately disposes the
        /// configured interceptors (when <see cref="UHttpClientOptions.DisposeInterceptors"/> is set)
        /// and the transport (when the client owns it). It does not wait for plugin shutdown, so a
        /// plugin may still be shutting down after this returns, against already disposed
        /// components; shutdown failures and timeouts are logged, never thrown. Use
        /// <see cref="DisposeAsync"/> to wait for plugin shutdown first. Components are disposed
        /// synchronously through <see cref="IDisposable.Dispose"/>; one that implements only
        /// <see cref="IAsyncDisposable"/> is skipped (use <see cref="DisposeAsync"/>). Calling either
        /// method again (or the other one) after the first call is a no-op.
        /// </summary>
        public void Dispose()
        {
            PluginRegistration[] pluginsToShutdown = BeginDispose();
            if (pluginsToShutdown == null)
                return;

            for (int i = pluginsToShutdown.Length - 1; i >= 0; i--)
            {
                SchedulePluginShutdownOnDispose(pluginsToShutdown[i]);
            }

            DisposeOwnedComponents();
        }

        /// <summary>
        /// Disposes the client and waits for plugin shutdown: marks it disposed, unregisters every
        /// plugin and awaits each <see cref="IHttpPlugin.ShutdownAsync"/> in reverse registration
        /// order, each bounded by <see cref="UHttpClientOptions.PluginShutdownTimeout"/> (the
        /// plugin's token is cancelled at the timeout, and the client stops waiting for a plugin that
        /// ignores it). Only after every plugin completed or timed out does it dispose the
        /// configured interceptors (when <see cref="UHttpClientOptions.DisposeInterceptors"/> is set)
        /// and then the transport (when the client owns it). A component that implements
        /// <see cref="IAsyncDisposable"/> is disposed through its <see cref="IAsyncDisposable.DisposeAsync"/>,
        /// which is awaited before the next one is disposed (#1483); any other is disposed through
        /// <see cref="IDisposable.Dispose"/>. Component disposal is not bounded by a timeout. Shutdown and
        /// dispose failures and timeouts are logged, never thrown. Calling either dispose method again
        /// after the first call is a no-op that returns at once, even while the first disposal is still
        /// running.
        /// </summary>
        /// <returns>A task that completes when the client is fully disposed.</returns>
        public ValueTask DisposeAsync()
        {
            PluginRegistration[] pluginsToShutdown = BeginDispose();
            if (pluginsToShutdown == null)
                return default;

            return new ValueTask(DisposeAfterPluginShutdownAsync(pluginsToShutdown));
        }

        private async Task DisposeAfterPluginShutdownAsync(PluginRegistration[] pluginsToShutdown)
        {
            for (int i = pluginsToShutdown.Length - 1; i >= 0; i--)
            {
                await ShutdownPluginBoundedAsync(pluginsToShutdown[i]).ConfigureAwait(false);
            }

            await DisposeOwnedComponentsAsync().ConfigureAwait(false);
        }

        // Shared by Dispose and DisposeAsync: the single CompareExchange makes the first call of
        // either kind the only one that disposes. Returns null when the client was already disposed.
        // _disposed is set before the plugins are snapshotted and cleared under _pluginLock, so a
        // registration that re-checks _disposed under the lock cannot add a plugin afterwards (#178).
        private PluginRegistration[] BeginDispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return null;

            PluginRegistration[] pluginsToShutdown;
            lock (_pluginLock)
            {
                pluginsToShutdown = _plugins.ToArray();
                _plugins.Clear();
                _pipeline = null;
            }

            return pluginsToShutdown;
        }

        private void DisposeOwnedComponents()
        {
            if (_ownsInterceptors)
                DisposeConfiguredInterceptors();

            if (_ownsTransport)
                DisposeTransportQuietly();

            // _pluginLifecycleGate is deliberately not disposed (see its declaration, #178).
        }

        // DisposeAsync's counterpart of DisposeOwnedComponents (#1483): same order, but a component that
        // implements IAsyncDisposable is awaited through DisposeAsync instead of disposed synchronously.
        private async Task DisposeOwnedComponentsAsync()
        {
            if (_ownsInterceptors)
            {
                var interceptors = _options.Interceptors;
                if (interceptors != null)
                {
                    for (int i = interceptors.Count - 1; i >= 0; i--)
                    {
                        await DisposeComponentAsync(interceptors[i], "Interceptor").ConfigureAwait(false);
                    }
                }
            }

            if (_ownsTransport)
                await DisposeComponentAsync(_transport, "Transport").ConfigureAwait(false);

            // _pluginLifecycleGate is deliberately not disposed (see its declaration, #178).
        }

        private void DisposeTransportQuietly()
        {
            try
            {
                _transport.Dispose();
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log("[TurboHTTP] Transport dispose failed", ex);
            }
        }

        // Awaits one plugin's shutdown for at most PluginShutdownTimeout. The plugin's token is
        // cancelled at the same timeout; the extra bound only covers a plugin that ignores it, whose
        // shutdown task is then left to ShutdownPluginOnDisposeAsync, which catches and logs
        // everything, so nothing goes unobserved.
        private async Task ShutdownPluginBoundedAsync(PluginRegistration plugin)
        {
            if (plugin == null)
                return;

            plugin.State = PluginLifecycleState.ShuttingDown;
            Task shutdown = ShutdownPluginOnDisposeAsync(plugin);
            if (shutdown.IsCompleted)
            {
                await shutdown.ConfigureAwait(false);
                return;
            }

            using var boundCts = new CancellationTokenSource();
            Task bound = Task.Delay(_options.PluginShutdownTimeout, boundCts.Token);
            if (await Task.WhenAny(shutdown, bound).ConfigureAwait(false) == shutdown)
            {
                boundCts.Cancel();
                return;
            }

            TurboDiagnostics.Log(
                $"[TurboHTTP] Plugin dispose did not complete within {_options.PluginShutdownTimeout.TotalMilliseconds:F0}ms ({plugin.Name}); continuing client disposal");
        }

        private void SchedulePluginShutdownOnDispose(PluginRegistration plugin)
        {
            if (plugin == null)
                return;

            plugin.State = PluginLifecycleState.ShuttingDown;
            _ = ShutdownPluginOnDisposeAsync(plugin);
        }

        private async Task ShutdownPluginOnDisposeAsync(PluginRegistration plugin)
        {
            try
            {
                using var timeoutCts = new CancellationTokenSource(_options.PluginShutdownTimeout);
                await plugin.Plugin.ShutdownAsync(timeoutCts.Token).ConfigureAwait(false);
                plugin.State = PluginLifecycleState.Disposed;
            }
            catch (OperationCanceledException ex)
            {
                plugin.State = PluginLifecycleState.Faulted;
                TurboDiagnostics.Log(
                    $"[TurboHTTP] Plugin dispose timed out ({plugin.Name}) after {_options.PluginShutdownTimeout.TotalMilliseconds:F0}ms",
                    ex);
            }
            catch (Exception ex)
            {
                plugin.State = PluginLifecycleState.Faulted;
                TurboDiagnostics.Log($"[TurboHTTP] Plugin dispose failed ({plugin.Name})", ex);
            }
        }

        private void DisposeConfiguredInterceptors()
        {
            DisposeInterceptorsQuietly(_options.Interceptors);
        }

        // Last to first; a null or non-IDisposable entry is skipped, a failing Dispose is logged.
        private static void DisposeInterceptorsQuietly(IList<IHttpInterceptor> interceptors)
        {
            if (interceptors == null)
                return;

            for (int i = interceptors.Count - 1; i >= 0; i--)
            {
                DisposeComponent(interceptors[i], "Interceptor");
            }
        }

        // Awaits IAsyncDisposable.DisposeAsync, else falls back to DisposeComponent; a fault (thrown
        // synchronously or by the returned task) is logged and disposal continues, as in DisposeComponent.
        private static async Task DisposeComponentAsync(object component, string label)
        {
            if (!(component is IAsyncDisposable asyncDisposable))
            {
                DisposeComponent(component, label);
                return;
            }

            try
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log($"[TurboHTTP] {label} dispose failed", ex);
            }
        }

        private static void DisposeComponent(object component, string label)
        {
            if (!(component is IDisposable disposable))
                return;

            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log($"[TurboHTTP] {label} dispose failed", ex);
            }
        }
    }
}
