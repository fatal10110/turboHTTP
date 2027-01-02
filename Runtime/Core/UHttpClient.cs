using System;
using System.Collections.Generic;
using System.Threading;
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
    public sealed partial class UHttpClient : IDisposable, IAsyncDisposable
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

        // The proxy configuration, with HTTP_PROXY/HTTPS_PROXY/NO_PROXY read once, by the first request that
        // needs it (#551); every request carries this instance (#565). Published once with
        // Interlocked.CompareExchange (a racing loser's copy is dropped); read with Volatile.Read. Immutable
        // once published.
        private ClientProxyPolicy _proxyPolicy;

        // The policy metadata values, boxed once for all requests (#565). The redirect values are null when
        // the option was not assigned explicitly (#806).
        private readonly object _followRedirectsMetadata;
        private readonly object _maxRedirectsMetadata;
        private readonly object _allowCleartextMetadata;

        // The policy metadata a new request of this client starts with, shared by all of them (#120). Published
        // once with Interlocked.CompareExchange, by the first request, because it holds the proxy policy (#551);
        // read with Volatile.Read. Never written after that: a request copies it before its first change.
        private Dictionary<string, object> _defaultRequestMetadata;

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
                _followRedirectsMetadata = _options.ExplicitFollowRedirects;
                _maxRedirectsMetadata = _options.ExplicitMaxRedirects;
                _allowCleartextMetadata = _options.AllowCleartext;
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
            var request = new UHttpRequest(this, method, uri, _options.DefaultTimeout, GetDefaultRequestMetadata());
            try
            {
                request.ApplyDefaultHeaders(_options.DefaultHeaders);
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

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(UHttpClient));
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
