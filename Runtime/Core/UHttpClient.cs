using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Main HTTP client for TurboHTTP.
    /// Provides fluent verb helpers and client-bound request creation.
    /// Thread-safe for concurrent use.
    /// Dispose it with <see cref="DisposeAsync"/> to wait for plugin shutdown before owned
    /// interceptors and the owned transport are released; <see cref="Dispose"/> is the
    /// non-blocking path that does not wait for plugins.
    /// The class is sealed and has no finalizer: it holds no unmanaged resources itself.
    /// </summary>
    public sealed class UHttpClient : IDisposable, IAsyncDisposable
    {
        private readonly UHttpClientOptions _options;

        // BaseUrl, parsed and validated once by the constructor (#557, #563); null without a BaseUrl.
        private readonly Uri _baseUri;
        // The pipeline terminal. For a client on the shared default it is a SharedDefaultTransport that
        // resolves HttpTransportFactory.Default on every dispatch (#1328); otherwise the client's own transport.
        private readonly IHttpTransport _transport;
        private readonly bool _ownsTransport;
        private readonly bool _usesSharedDefault;
        // Snapshot of UHttpClientOptions.DisposeInterceptors (#63): configured interceptors are
        // disposed by the client only when the caller handed their ownership to it.
        private readonly bool _ownsInterceptors;
        private readonly IReadOnlyList<IHttpInterceptor> _baseInterceptors;

        // HTTP_PROXY/HTTPS_PROXY/NO_PROXY, read once, by the first request that needs it (#551). Published
        // once with Interlocked.CompareExchange (a racing loser's copy is dropped); read with Volatile.Read.
        // Immutable once published.
        private ProxyEnvironmentSnapshot _proxyEnvironment;

        // Written only under _pluginLock; read lock-free (volatile) by the send paths.
        private volatile DispatchFunc _pipeline;

        // Serializes the name lookups and reservations of RegisterPluginAsync and UnregisterPluginAsync; it is
        // held neither while a plugin initializes (#559) nor while it shuts down (#1507). Never disposed: it
        // has no wait handle (AvailableWaitHandle is not used), and disposing it under waiters made their
        // Release throw ObjectDisposedException over the real result (#178).
        private readonly SemaphoreSlim _pluginLifecycleGate = new SemaphoreSlim(1, 1);
        // Guards _plugins and every write of _pipeline. Dispose/DisposeAsync clear both under it after setting
        // _disposed, so a registration that re-checks _disposed under it cannot resurrect either.
        private readonly object _pluginLock = new object();
        private readonly List<PluginRegistration> _plugins = new List<PluginRegistration>();
        // Names reserved by registrations whose InitializeAsync runs outside the lifecycle gate (#559), so a
        // concurrent registration of the same name is rejected. Guarded by _pluginLock.
        private readonly List<string> _pendingPluginNames = new List<string>();
        // Names of plugins UnregisterPluginAsync removed and whose ShutdownAsync runs outside the lifecycle
        // gate (#1507), so the same name is neither registered nor unregistered again until it ends. Guarded
        // by _pluginLock.
        private readonly List<string> _shuttingDownPluginNames = new List<string>();

        // 0 = live, 1 = disposed. Set once by Interlocked.CompareExchange; read with Volatile.Read.
        private int _disposed;

        /// <summary>
        /// The snapshotted options for this client.
        /// </summary>
        internal UHttpClientOptions ClientOptions => _options;

        /// <summary>
        /// The transport instance used by this client.
        /// </summary>
        /// <remarks>
        /// A client that has neither <see cref="UHttpClientOptions.Transport"/> nor transport-shaping
        /// options uses the shared default: each request is sent through the current
        /// <see cref="HttpTransportFactory.Default"/>, and this property returns that current instance. So a
        /// client kept across Unity Play sessions with domain reload disabled follows the transport the new
        /// session registered instead of keeping the disposed one; like that property, it throws
        /// <see cref="InvalidOperationException"/> when no default transport is registered. Other clients
        /// return the transport they were created with.
        /// </remarks>
        public IHttpTransport Transport => _usesSharedDefault ? HttpTransportFactory.Default : _transport;

        /// <summary>
        /// Pipeline terminal of a client on the shared default transport: it reads
        /// <see cref="HttpTransportFactory.Default"/> on every dispatch, so the client follows a default the
        /// startup bootstrap replaced (Enter Play Mode without a domain reload, #1328). It never disposes the
        /// shared default; the factory and the bootstrap own it.
        /// </summary>
        private sealed class SharedDefaultTransport : IHttpTransport
        {
            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                return HttpTransportFactory.Default.DispatchAsync(request, handler, context, cancellationToken);
            }

            public void Dispose()
            {
            }
        }

        private sealed class PluginRegistration
        {
            public IHttpPlugin Plugin { get; }
            public string Name { get; }
            public string Version { get; }
            public PluginCapabilities Capabilities { get; }
            // InterceptorPlacement.Innermost contributions, placed after the configured interceptors.
            public IReadOnlyList<IHttpInterceptor> Interceptors { get; }
            // InterceptorPlacement.Outermost contributions, placed before the configured interceptors (#562).
            public IReadOnlyList<IHttpInterceptor> OutermostInterceptors { get; }
            public PluginLifecycleState State { get; set; }

            public PluginRegistration(
                IHttpPlugin plugin,
                IReadOnlyList<IHttpInterceptor> interceptors,
                IReadOnlyList<IHttpInterceptor> outermostInterceptors,
                PluginLifecycleState state)
            {
                Plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
                Name = string.IsNullOrWhiteSpace(plugin.Name) ? plugin.GetType().FullName : plugin.Name;
                Version = plugin.Version ?? string.Empty;
                Capabilities = plugin.Capabilities;
                Interceptors = interceptors ?? Array.Empty<IHttpInterceptor>();
                OutermostInterceptors = outermostInterceptors ?? Array.Empty<IHttpInterceptor>();
                State = state;
            }

            public PluginDescriptor ToDescriptor()
            {
                return new PluginDescriptor(Name, Version, Capabilities, State);
            }
        }

        /// <summary>
        /// Returns a cloned snapshot of the options used to construct this client.
        /// </summary>
        public UHttpClientOptions GetOptionsSnapshot()
        {
            ThrowIfDisposed();
            return _options.Clone();
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="UHttpClient"/> class with the specified options.
        /// </summary>
        /// <remarks>
        /// Ownership of a transport handed over with <see cref="UHttpClientOptions.DisposeTransport"/> and of
        /// interceptors handed over with <see cref="UHttpClientOptions.DisposeInterceptors"/> transfers when the
        /// constructor is entered: if it throws (a rejected configuration included), it disposes them before
        /// the exception propagates. Without those flags they stay with the caller, untouched.
        /// </remarks>
        public UHttpClient(UHttpClientOptions options = null)
        {
            try
            {
                _options = options?.Clone() ?? new UHttpClientOptions();

                if (_options.Http2 == null)
                    _options.Http2 = new Http2Options();

                if (_options.Streaming == null)
                    _options.Streaming = new StreamingOptions();

                // #557: the whole snapshot is validated once, before any transport is created. Values the
                // setters already guard (DefaultTimeout, Http2, ConnectionPool, Streaming) are not re-checked.
                if (!TryParseBaseUrl(_options.BaseUrl, out _baseUri))
                {
                    // The value is not echoed: a BaseUrl may carry user info or tokens.
                    throw new ArgumentException(
                        "UHttpClientOptions.BaseUrl must be an absolute URI with an http or https scheme and a host.",
                        nameof(options));
                }

                _options.Proxy?.Validate();
                if (!IsValidPluginShutdownTimeout(_options.PluginShutdownTimeout))
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(options),
                        "UHttpClientOptions.PluginShutdownTimeout must be positive and at most Int32.MaxValue " +
                        "milliseconds, or Timeout.InfiniteTimeSpan.");
                }

                // Validated before any transport is created, so a rejected configuration leaks nothing (#55).
                _baseInterceptors = BuildInterceptors(_options);
                var orderViolation = InterceptorOrdering.FindViolation(_baseInterceptors);
                if (orderViolation != null)
                    throw new ArgumentException(orderViolation, nameof(options));

                // #558: compose once against a probe so a null entry or a Wrap that throws or returns null
                // fails here, before a transport (and its idle scavenger) exists. Wrap is already called
                // again on every plugin change (RebuildPipelineSnapshot_NoLock), so a second call is allowed.
                _ = new InterceptorPipeline(_baseInterceptors, CompositionProbeTransport.Instance);

                WarnIfRedirectsAreNotFollowed(_options, _baseInterceptors);
                _ownsInterceptors = _options.DisposeInterceptors;

                if (_options.Transport != null)
                {
                    _transport = _options.Transport;
                    _ownsTransport = _options.DisposeTransport;
                }
                else if (_options.TlsBackend != TlsBackend.Auto ||
                         !_options.ConnectionPool.IsDefault() ||
                         !_options.Http2.IsDefault() ||
                         !_options.Streaming.IsDefault())
                {
                    _transport = HttpTransportFactory.CreateWithOptions(
                        _options.TlsBackend,
                        _options.ConnectionPool,
                        _options.Http2,
                        _options.Streaming);
                    _ownsTransport = true;
                }
                else
                {
                    // Read once so a build without a registered transport still fails here; requests then
                    // resolve the current default per dispatch (#1328).
                    _ = HttpTransportFactory.Default;
                    _transport = new SharedDefaultTransport();
                    _ownsTransport = false;
                    _usesSharedDefault = true;
                }

                _pipeline = new InterceptorPipeline(_baseInterceptors, _transport).Pipeline;
            }
            catch
            {
                // #1415, #558: no client exists to dispose what it was handed, so release it here (an owned
                // transport runs an idle scavenger).
                ReleaseHandedOverComponentsOnConstructorFailure(options);
                throw;
            }
        }

        // #1415: ownership of a transport given with DisposeTransport and of interceptors given with
        // DisposeInterceptors transfers on constructor entry, so every constructor exception disposes them.
        // Reads the snapshot when Clone succeeded, else the caller's options (Clone itself may have thrown).
        // A caller's transport without DisposeTransport and the shared default are never owned and stay untouched.
        private void ReleaseHandedOverComponentsOnConstructorFailure(UHttpClientOptions callerOptions)
        {
            var options = _options ?? callerOptions;
            if (options == null)
                return;

            if (options.DisposeInterceptors)
                DisposeInterceptorsQuietly(options.Interceptors);

            if (_transport != null)
            {
                // Adopted or factory-created: _ownsTransport already says whether the client owns it.
                if (_ownsTransport)
                    DisposeTransportQuietly();
            }
            else if (options.Transport != null && options.DisposeTransport)
            {
                DisposeComponent(options.Transport, "Transport");
            }
        }

        // Terminal of the constructor's composition probe (#558); never dispatched to.
        private sealed class CompositionProbeTransport : IHttpTransport
        {
            internal static readonly CompositionProbeTransport Instance = new CompositionProbeTransport();

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new InvalidOperationException("The interceptor composition probe is never dispatched.");
            }

            public void Dispose()
            {
            }
        }

        private static void WarnIfRedirectsAreNotFollowed(
            UHttpClientOptions options,
            IReadOnlyList<IHttpInterceptor> interceptors)
        {
            // FollowRedirects/MaxRedirects only reach the request metadata; the RedirectInterceptor
            // (Middleware module) acts on them. Without it a 3xx is returned as is (#64). Only an explicit
            // true asks for redirects: a default client (no Middleware, option left unset) logs nothing (#567).
            if (options.ExplicitFollowRedirects != true ||
                InterceptorOrdering.Contains(interceptors, InterceptorRole.Redirect))
                return;

            TurboDiagnostics.LogOnce(
                TurboDiagnostics.OnceFollowRedirectsWithoutInterceptor,
                "[TurboHTTP] UHttpClientOptions.FollowRedirects was set to true but no RedirectInterceptor is configured, " +
                "so redirects are returned to the caller instead of followed. Add " +
                "TurboHTTP.Middleware.RedirectInterceptor to UHttpClientOptions.Interceptors, or set " +
                "FollowRedirects = false. This warning is shown once.");
        }

        /// <summary>
        /// Creates a new mutable request bound to this client.
        /// The request is single-use: dispose it, or send it with <see cref="UHttpRequest.SendBufferedAsync"/> /
        /// <see cref="UHttpRequest.SendStreamingAsync"/> (which dispose it), to end its lease. A request is never
        /// reused after its lease ends, so a stale reference throws <see cref="ObjectDisposedException"/>.
        /// <para>
        /// A <paramref name="url"/> with a scheme is used as given and must be <c>http</c> or <c>https</c>.
        /// Any other string is a relative reference appended to <see cref="UHttpClientOptions.BaseUrl"/>,
        /// including its path: with <c>BaseUrl = "https://h/api"</c>, both <c>"users"</c> and <c>"/users"</c>
        /// resolve to <c>https://h/api/users</c>.
        /// </para>
        /// </summary>
        /// <exception cref="UHttpException">
        /// <see cref="UHttpErrorType.InvalidRequest"/>: the URL (or the BaseUrl it resolves against) has a
        /// scheme other than <c>http</c>/<c>https</c>, or is not a valid absolute URI.
        /// </exception>
        /// <exception cref="InvalidOperationException">A relative URL with no BaseUrl configured.</exception>
        /// <exception cref="ArgumentException">
        /// <see cref="UHttpClientOptions.DefaultHeaders"/> holds a field that may not be sent as a request
        /// header (a name that is not an RFC 9110 token, or an invalid field value).
        /// </exception>
        public UHttpRequest CreateRequest(HttpMethod method, string url)
        {
            if (url == null)
                throw new ArgumentNullException(nameof(url));

            ThrowIfDisposed();

            var uri = ResolveUri(url);
            // Not pooled: a recycled instance would let a stale reference mutate or send another caller's
            // request (#62). Each lease gets its own object, which is never handed out again.
            var request = new UHttpRequest(this, method, uri, _options.DefaultTimeout);
            try
            {
                request.ApplyDefaultHeaders(_options.DefaultHeaders);
                ApplyDefaultMetadata(request);
                return request;
            }
            catch
            {
                request.Dispose();
                throw;
            }
        }

        /// <summary> Creates a new GET request. </summary>
        public UHttpRequest Get(string url) => CreateRequest(HttpMethod.GET, url);
        /// <summary> Creates a new POST request. </summary>
        public UHttpRequest Post(string url) => CreateRequest(HttpMethod.POST, url);
        /// <summary> Creates a new PUT request. </summary>
        public UHttpRequest Put(string url) => CreateRequest(HttpMethod.PUT, url);
        /// <summary> Creates a new DELETE request. </summary>
        public UHttpRequest Delete(string url) => CreateRequest(HttpMethod.DELETE, url);
        /// <summary> Creates a new PATCH request. </summary>
        public UHttpRequest Patch(string url) => CreateRequest(HttpMethod.PATCH, url);
        /// <summary> Creates a new HEAD request. </summary>
        public UHttpRequest Head(string url) => CreateRequest(HttpMethod.HEAD, url);
        /// <summary> Creates a new OPTIONS request. </summary>
        public UHttpRequest Options(string url) => CreateRequest(HttpMethod.OPTIONS, url);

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

        /// <summary>
        /// Send an HTTP request and collect the full buffered response.
        /// A request this client did not create (built with the public <see cref="UHttpRequest"/>
        /// constructor) is sent as a copy carrying this client's policy for everything the request does
        /// not set itself: <see cref="UHttpClientOptions.DefaultHeaders"/> it lacks, the cleartext, proxy
        /// and redirect metadata, and <see cref="UHttpClientOptions.DefaultTimeout"/> unless the request was
        /// given a timeout. The passed request is not modified.
        /// </summary>
        public async Task<UHttpResponse> SendBufferedAsync(
            UHttpRequest request,
            CancellationToken cancellationToken = default)
        {
            var pipeline = StartSend(request, out var sendRequest, out var context);
            UHttpResponse response = null;

            try
            {
                response = await BufferedDispatchBridge
                    .CollectResponseAsync(
                        pipeline,
                        sendRequest,
                        context,
                        cancellationToken,
                        _options.MaxBufferedResponseBodySize)
                    .ConfigureAwait(false);

                context.RecordEvent("RequestComplete");
                context.Stop();
                return response;
            }
            catch (Exception ex)
            {
                var mapped = FailSend(ex, response, context);
                if (mapped == null)
                    throw;

                throw mapped;
            }
            finally
            {
                EndSend(request, context, contextHandedToResponse: false);
            }
        }

        /// <summary>
        /// Send an HTTP request and return a streaming response wrapper.
        /// A request this client did not create gets this client's policy the same way as in
        /// <see cref="SendBufferedAsync"/>; the passed request is not modified.
        /// </summary>
        public async Task<UHttpStreamingResponse> SendStreamingAsync(
            UHttpRequest request,
            CancellationToken cancellationToken = default)
        {
            var pipeline = StartSend(request, out var sendRequest, out var context);
            UHttpStreamingResponse response = null;
            var contextHandedToResponse = false;

            try
            {
                response = await StreamingDispatchBridge
                    .CollectResponseAsync(pipeline, sendRequest, context, cancellationToken)
                    .ConfigureAwait(false);

                context.RecordEvent("RequestComplete");

                // The body is still in flight: handlers complete when it is disposed and read the
                // context then (elapsed time, request state). The response stops and clears the
                // context after its body source has been disposed (#70).
                response.AttachRequestRelease(context.CompleteAfterResponse);
                contextHandedToResponse = true;
                return response;
            }
            catch (Exception ex)
            {
                var mapped = FailSend(ex, response, context);
                if (mapped == null)
                    throw;

                throw mapped;
            }
            finally
            {
                EndSend(request, context, contextHandedToResponse);
            }
        }

        /// <summary>
        /// The prologue of every send: checks the client and the request, takes the request's send lease and
        /// starts the context. Returns the pipeline to dispatch to; once it has returned, the caller must end
        /// the send with <see cref="EndSend"/>.
        /// </summary>
        private DispatchFunc StartSend(UHttpRequest request, out UHttpRequest sendRequest, out RequestContext context)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            ThrowIfDisposed();
            var pipeline = AcquirePipelineOrThrow();

            if (request.IsClientOwned && !request.IsOwnedBy(this))
            {
                throw new InvalidOperationException(
                    "Cannot send a client-created request through a different client than the one that created it. " +
                    "Use the client that created this request, or create a new request from this client.");
            }

            sendRequest = PrepareForSend(request);
            request.BeginSend();

            context = new RequestContext(sendRequest);
            context.RecordEvent("RequestStart");
            return pipeline;
        }

        /// <summary>
        /// The failure epilogue of every send: disposes a response that was already collected and closes the
        /// context's timeline. Returns null when <paramref name="ex"/> is already what the caller must see
        /// (rethrow it, which keeps its stack trace), otherwise the exception to throw instead.
        /// </summary>
        private static UHttpException FailSend(Exception ex, IDisposable response, RequestContext context)
        {
            response?.Dispose();
            var cancelled = ex is OperationCanceledException;
            context.RecordEvent(cancelled ? "RequestCancelled" : "RequestFailed");
            context.Stop();

            return cancelled || ex is UHttpException
                ? null
                : new UHttpException(new UHttpError(UHttpErrorType.Unknown, ex.Message, ex));
        }

        /// <summary>
        /// The end of every send: returns the request's send lease and clears the context, unless a streaming
        /// response now owns it (#70).
        /// </summary>
        private static void EndSend(UHttpRequest request, RequestContext context, bool contextHandedToResponse)
        {
            request.EndSend();
            if (!contextHandedToResponse)
                context.Clear();
        }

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

        private Task ShutdownUnregisteredPluginAsync(PluginRegistration plugin)
        {
            plugin.State = PluginLifecycleState.ShuttingDown;
            return ShutdownPluginOnDisposeAsync(plugin);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(UHttpClient));
        }

        // #561: the one read of _pipeline per send. Dispose nulls it after setting _disposed, so a send
        // that passed ThrowIfDisposed before Dispose landed fails here, before BeginSend and outside the
        // send's catch-all, with the same ObjectDisposedException, and never reaches the transport
        // without the interceptors. A non-null snapshot keeps the full chain for that send.
        private DispatchFunc AcquirePipelineOrThrow()
        {
            return _pipeline ?? throw new ObjectDisposedException(nameof(UHttpClient));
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

        /// <summary>
        /// #563: a string with an RFC 3986 scheme is an absolute URI and must be http/https. Anything
        /// else is a relative reference: it is parsed as <see cref="UriKind.Relative"/> (Mono and .NET
        /// on Unix otherwise read "/path" as the implicit file URI file:///path) and appended to the
        /// BaseUrl path (leading slashes stripped, so "/data" does not drop a BaseUrl path such as /api).
        /// </summary>
        private Uri ResolveUri(string url)
        {
            url = url.Trim();
            if (HasUriScheme(url))
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var absoluteUri))
                {
                    // The URL is not echoed: it can carry credentials or query secrets.
                    throw new UHttpException(new UHttpError(
                        UHttpErrorType.InvalidRequest,
                        "The request URL is not a valid absolute URI."));
                }

                return RequireHttpScheme(absoluteUri);
            }

            if (_baseUri == null)
            {
                // The URL is not echoed: it can carry credentials or query secrets (#571).
                throw new InvalidOperationException(
                    "Cannot resolve a relative URL without a BaseUrl configured in UHttpClientOptions.");
            }

            // Validated and parsed by the constructor (#557).
            var relative = new Uri(url.TrimStart('/'), UriKind.Relative);
            return RequireHttpScheme(new Uri(_baseUri, relative));
        }

        /// <summary>
        /// Parses <see cref="UHttpClientOptions.BaseUrl"/> once at construction (#557): null or empty means
        /// none (<paramref name="baseUri"/> null); otherwise it must be an absolute http or https URI
        /// with a host.
        /// </summary>
        private static bool TryParseBaseUrl(string baseUrl, out Uri baseUri)
        {
            baseUri = null;
            if (string.IsNullOrEmpty(baseUrl))
                return true;

            if (!Uri.TryCreate(
                    baseUrl.EndsWith("/", StringComparison.Ordinal) ? baseUrl : baseUrl + "/",
                    UriKind.Absolute,
                    out var parsed)
                || !HasUriScheme(baseUrl)
                || parsed.Host.Length == 0
                || !(string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            baseUri = parsed;
            return true;
        }

        /// <summary>
        /// #557: the request timeout range (positive up to <see cref="int.MaxValue"/> ms, or infinite), so
        /// the shutdown timers of unregister and dispose cannot throw later.
        /// </summary>
        private static bool IsValidPluginShutdownTimeout(TimeSpan timeout) =>
            timeout == Timeout.InfiniteTimeSpan ||
            (timeout > TimeSpan.Zero && timeout.TotalMilliseconds <= int.MaxValue);

        /// <summary>RFC 3986 section 3.1: scheme = ALPHA *( ALPHA / DIGIT / "+" / "-" / "." ) ":".</summary>
        private static bool HasUriScheme(string url)
        {
            if (url.Length == 0 || !IsAsciiLetter(url[0]))
                return false;

            for (int i = 1; i < url.Length; i++)
            {
                char c = url[i];
                if (c == ':')
                    return true;
                if (!IsAsciiLetter(c) && (c < '0' || c > '9') && c != '+' && c != '-' && c != '.')
                    return false;
            }

            return false;
        }

        private static bool IsAsciiLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        private static Uri RequireHttpScheme(Uri uri)
        {
            if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return uri;
            }

            throw new UHttpException(new UHttpError(
                UHttpErrorType.InvalidRequest,
                $"Unsupported URI scheme: {uri.Scheme}. Only http and https are supported."));
        }

        /// <summary>
        /// #564: the request the pipeline sees. A request this client created already carries the client
        /// policy (CreateRequest, and WithMetadata(dictionary) restores it). Any other request is sent as
        /// a copy with the policy merged in, so the caller's request is never mutated and stays free of a
        /// previous client's policy when sent through another client.
        /// </summary>
        private UHttpRequest PrepareForSend(UHttpRequest request)
        {
            if (request.IsClientOwned)
                return request;

            var copy = request.CreateClientPolicyCopy(_options.DefaultTimeout, _options.DefaultHeaders);
            ApplyDefaultMetadata(copy);
            return copy;
        }

        /// <summary>
        /// Adds the client's redirect, cleartext and proxy policy for every key the request does not set
        /// itself; values the request already carries are per-request overrides and win. The redirect keys
        /// are written only when the option was assigned explicitly, so an unset option leaves the
        /// redirect interceptor's constructor defaults in force (#806).
        /// </summary>
        internal void ApplyDefaultMetadata(UHttpRequest request)
        {
            var metadata = request.Metadata;
            var followRedirects = _options.ExplicitFollowRedirects;
            if (followRedirects.HasValue && !metadata.ContainsKey(RequestMetadataKeys.FollowRedirects))
                request.WithMetadata(RequestMetadataKeys.FollowRedirects, followRedirects.Value);
            var maxRedirects = _options.ExplicitMaxRedirects;
            if (maxRedirects.HasValue && !metadata.ContainsKey(RequestMetadataKeys.MaxRedirects))
                request.WithMetadata(RequestMetadataKeys.MaxRedirects, maxRedirects.Value);
            if (!metadata.ContainsKey(RequestMetadataKeys.AllowCleartext))
                request.WithMetadata(RequestMetadataKeys.AllowCleartext, _options.AllowCleartext);

            if (!metadata.ContainsKey(RequestMetadataKeys.ProxyDisabled) &&
                !metadata.ContainsKey(RequestMetadataKeys.ProxySettings))
            {
                // #551: the environment is read once per client, and an unusable environment proxy is
                // stored in the policy and reported by the send (RequestProxyResolver.ResolveForDispatch),
                // so the request builder (Get, CreateRequest) never throws for it.
                var proxyEnvironment = GetProxyEnvironment();
                var resolvedProxy = ProxyEnvironmentResolver.ResolveCore(
                    request.Uri, _options.Proxy, proxyEnvironment, out var proxyError);

                // #550: the resolved proxy lives only in this internal policy, never under the public
                // ProxySettings key, so interceptors can neither read its credentials nor mutate the
                // client's settings for later requests. #832: the transport re-resolves this policy when
                // it dispatches another URI (a redirect hop), so bypass and scheme rules apply to the
                // URI actually sent.
                request.WithMetadata(
                    RequestMetadataKeys.ClientProxyPolicy,
                    new ClientProxyPolicy(_options.Proxy, proxyEnvironment, request.Uri, resolvedProxy, proxyError));
            }
        }

        // Null when the client never consults the environment (an explicit Address, or
        // UseEnvironmentVariables = false), so such a client never reads it.
        private ProxyEnvironmentSnapshot GetProxyEnvironment()
        {
            var configured = _options.Proxy;
            if (configured != null && (configured.Address != null || !configured.UseEnvironmentVariables))
                return null;

            var environment = Volatile.Read(ref _proxyEnvironment);
            if (environment != null)
                return environment;

            Interlocked.CompareExchange(ref _proxyEnvironment, ProxyEnvironmentSnapshot.Capture(), null);
            return Volatile.Read(ref _proxyEnvironment);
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

        private static IReadOnlyList<IHttpInterceptor> BuildInterceptors(UHttpClientOptions options)
        {
            var interceptors = options?.Interceptors != null
                ? new List<IHttpInterceptor>(options.Interceptors)
                : new List<IHttpInterceptor>();

#if UNITY_EDITOR
            TryAppendEditorMonitorInterceptor(interceptors);
#endif

            return interceptors;
        }

#if UNITY_EDITOR
        private static void TryAppendEditorMonitorInterceptor(List<IHttpInterceptor> interceptors)
        {
            if (interceptors == null)
                return;

            // A plain volatile read, valid on any thread (#566): a client built in Task.Run or after
            // ConfigureAwait(false) is monitored like one built on the main thread.
            if (!EditorPlayModeActive)
                return;

            // Observability registers the monitor through EditorMonitorHook (no reflection, #186);
            // without that module this is a no-op.
            EditorMonitorHook.TryAppend(interceptors);
        }

        // Editor Play Mode state for the monitor auto-wiring (#566). Application.isPlaying is a main-thread
        // engine API and a client may be built on any thread, so the state is captured on the main thread:
        // set when Play Mode is entered (SubsystemRegistration runs on the main thread, only on entering Play
        // Mode), cleared when it is exited (Application.quitting; a domain reload also resets it).
        private static int _editorPlayMode;

        /// <summary>
        /// Whether the Editor is in Play Mode, as captured on the main thread. Read from any thread; set by
        /// the Play Mode hooks below (and by tests).
        /// </summary>
        internal static bool EditorPlayModeActive
        {
            get => Volatile.Read(ref _editorPlayMode) != 0;
            set => Volatile.Write(ref _editorPlayMode, value ? 1 : 0);
        }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void OnEditorPlayModeEntered()
        {
            EditorPlayModeActive = true;
            UnityEngine.Application.quitting -= OnEditorPlayModeExited;
            UnityEngine.Application.quitting += OnEditorPlayModeExited;
        }

        private static void OnEditorPlayModeExited()
        {
            UnityEngine.Application.quitting -= OnEditorPlayModeExited;
            EditorPlayModeActive = false;
        }
#endif
    }
}
