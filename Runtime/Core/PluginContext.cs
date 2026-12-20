using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Capability-scoped context provided during plugin initialization.
    /// The context is sealed when <see cref="IHttpPlugin.InitializeAsync"/> completes, fails or is
    /// cancelled; <see cref="RegisterInterceptor(IHttpInterceptor, InterceptorPlacement)"/> then throws
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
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

        /// <summary>Adds an interceptor to the client pipeline at <see cref="InterceptorPlacement.Innermost"/>, inside (after) the interceptors configured in <see cref="UHttpClientOptions.Interceptors"/>. When the plugin does not hold every mutation capability the interceptor is wrapped so it cannot change what it is not allowed to change. Call during initialization only: the context is sealed once <see cref="IHttpPlugin.InitializeAsync"/> completes, fails or is cancelled.</summary>
        /// <param name="interceptor">The interceptor to add.</param>
        /// <exception cref="InvalidOperationException">The context is sealed: <see cref="IHttpPlugin.InitializeAsync"/> has already completed, failed or been cancelled. Checked first, so a late call fails this way whatever its argument.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="interceptor"/> is null.</exception>
        /// <exception cref="PluginException">The plugin holds no interceptor capability.</exception>
        public void RegisterInterceptor(IHttpInterceptor interceptor)
        {
            RegisterInterceptor(interceptor, InterceptorPlacement.Innermost);
        }

        /// <summary>Adds an interceptor to the client pipeline at the given <paramref name="placement"/> relative to the interceptors configured in <see cref="UHttpClientOptions.Interceptors"/> (#562). When the plugin does not hold every mutation capability the interceptor is wrapped so it cannot change what it is not allowed to change. Call during initialization only: the context is sealed once <see cref="IHttpPlugin.InitializeAsync"/> completes, fails or is cancelled.</summary>
        /// <remarks>The client validates the interceptor order (<see cref="InterceptorRole"/>) of the whole chain after placement, when the plugin's initialization completes; an unsafe order fails the registration with <see cref="PluginException"/> and shuts the plugin down. The ordering among several plugins and contributions is described on <see cref="InterceptorPlacement"/>.</remarks>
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

        private sealed class CapabilityEnforcedInterceptor : IHttpInterceptor, IInterceptorRole
        {
            private readonly string _pluginName;
            private readonly IHttpInterceptor _inner;
            private readonly PluginCapabilities _capabilities;
            private readonly bool _canMutateRequest;
            private readonly bool _canMutateResponse;
            private readonly bool _canHandleErrors;

            public CapabilityEnforcedInterceptor(
                string pluginName,
                IHttpInterceptor inner,
                PluginCapabilities capabilities,
                bool canMutateRequest,
                bool canMutateResponse,
                bool canHandleErrors)
            {
                _pluginName = pluginName ?? string.Empty;
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _capabilities = capabilities;
                _canMutateRequest = canMutateRequest;
                _canMutateResponse = canMutateResponse;
                _canHandleErrors = canHandleErrors;
            }

            // The wrapper takes the wrapped interceptor's place, so it carries its ordering role (#55).
            InterceptorRole IInterceptorRole.Role => InterceptorOrdering.GetRole(_inner);

            public DispatchFunc Wrap(DispatchFunc next)
            {
                if (next == null)
                    throw new ArgumentNullException(nameof(next));

                return (request, handler, context, cancellationToken) =>
                    new InvocationGuard(this, next, request, handler, context).InvokeAsync(cancellationToken);
            }

            private readonly struct RequestMutationSignature
            {
                public readonly HttpMethod Method;
                public readonly Uri Uri;
                public readonly UHttpRequestBody Content;
                public readonly int ContentHash;
                public readonly TimeSpan Timeout;
                public readonly int HeaderCount;
                public readonly int HeaderHash;
                public readonly int MetadataCount;
                public readonly int MetadataHash;

                private RequestMutationSignature(UHttpRequest request)
                {
                    Method = request.Method;
                    Uri = request.Uri;
                    Content = request.Content;
                    ContentHash = request.Content?.GetHashCode() ?? 0;
                    Timeout = request.Timeout;
                    HeaderCount = request.Headers?.Count ?? 0;
                    HeaderHash = ComputeHeadersHash(request.Headers);
                    MetadataCount = request.Metadata?.Count ?? 0;
                    MetadataHash = ComputeMetadataHash(request.Metadata);
                }

                public static RequestMutationSignature Capture(UHttpRequest request)
                {
                    return request != null
                        ? new RequestMutationSignature(request)
                        : default;
                }

                public static int ComputeHash(UHttpRequest request)
                {
                    return Capture(request).ComputeHash();
                }

                public bool Equals(RequestMutationSignature other)
                {
                    return Method == other.Method &&
                           Equals(Uri, other.Uri) &&
                           ReferenceEquals(Content, other.Content) &&
                           ContentHash == other.ContentHash &&
                           Timeout == other.Timeout &&
                           HeaderCount == other.HeaderCount &&
                           HeaderHash == other.HeaderHash &&
                           MetadataCount == other.MetadataCount &&
                           MetadataHash == other.MetadataHash;
                }

                public int ComputeHash()
                {
                    unchecked
                    {
                        var hash = 17;
                        hash = (hash * 31) ^ (int)Method;
                        hash = (hash * 31) ^ (Uri?.GetHashCode() ?? 0);
                        hash = (hash * 31) ^ ContentHash;
                        hash = (hash * 31) ^ Timeout.GetHashCode();
                        hash = (hash * 31) ^ HeaderCount;
                        hash = (hash * 31) ^ HeaderHash;
                        hash = (hash * 31) ^ MetadataCount;
                        hash = (hash * 31) ^ MetadataHash;
                        return hash;
                    }
                }

                private static int ComputeHeadersHash(HttpHeaders headers)
                {
                    if (headers == null || headers.Count == 0)
                        return 0;

                    unchecked
                    {
                        var hash = 17;
                        foreach (var name in headers.Names)
                        {
                            hash = (hash * 31) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(name);
                            var values = headers.GetValues(name);
                            for (int i = 0; i < values.Count; i++)
                                hash = (hash * 31) ^ (values[i]?.GetHashCode() ?? 0);
                        }

                        return hash;
                    }
                }

                private static int ComputeMetadataHash(IReadOnlyDictionary<string, object> metadata)
                {
                    if (metadata == null || metadata.Count == 0)
                        return 0;

                    unchecked
                    {
                        var hash = 17;
                        foreach (var pair in metadata)
                        {
                            hash = (hash * 31) ^ (pair.Key?.GetHashCode() ?? 0);
                            hash = (hash * 31) ^ (pair.Value?.GetHashCode() ?? 0);
                        }

                        return hash;
                    }
                }
            }

            private sealed class InvocationGuard : IHttpHandler
            {
                private readonly CapabilityEnforcedInterceptor _owner;
                private readonly DispatchFunc _next;
                private readonly UHttpRequest _request;
                private readonly RequestContext _context;
                private readonly IHttpHandler _innerHandler;
                private RequestMutationSignature _requestMutationBaseline;
                private readonly object _responseGate = new object();
                private readonly object _faultGate = new object();

                private List<Exception> _downstreamFaults;
                private ResponseEventSignature[] _pendingObserved;
                private int _pendingHead;
                private int _pendingCount;
                private int _activeDispatchCount;
                private int _dispatchCount;
                private bool _observedBufferReleased;

                public InvocationGuard(
                    CapabilityEnforcedInterceptor owner,
                    DispatchFunc next,
                    UHttpRequest request,
                    IHttpHandler handler,
                    RequestContext context)
                {
                    _owner = owner ?? throw new ArgumentNullException(nameof(owner));
                    _next = next ?? throw new ArgumentNullException(nameof(next));
                    _request = request;
                    _context = context;
                    _innerHandler = handler ?? throw new ArgumentNullException(nameof(handler));
                    _requestMutationBaseline = RequestMutationSignature.Capture(request);
                }

                public async Task InvokeAsync(CancellationToken cancellationToken)
                {
                    var wrapped = _owner._inner.Wrap(GuardedNextAsync);

                    try
                    {
                        try
                        {
                            await wrapped(_request, this, _context, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (PluginException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            ThrowIfUnauthorizedRequestMutation();
                            ValidateObservedResponses();

                            if (!TryConsumePassThroughFault(ex))
                                ThrowIfUnauthorizedErrorHandling(ex);

                            throw;
                        }

                        ThrowIfUnauthorizedRequestMutation();
                        ThrowIfUnauthorizedResponseShortCircuit();
                        ThrowIfUnauthorizedErrorHandling();
                        ValidateObservedResponses();
                    }
                    finally
                    {
                        ReleaseObservedBuffer();
                    }
                }

                private async Task GuardedNextAsync(
                    UHttpRequest nextRequest,
                    IHttpHandler nextHandler,
                    RequestContext nextContext,
                    CancellationToken nextToken)
                {
                    if (nextHandler == null)
                        throw new ArgumentNullException(nameof(nextHandler));

                    ThrowIfUnauthorizedRequestReplacement(nextRequest);
                    ThrowIfUnauthorizedRequestMutation();

                    if (Interlocked.Increment(ref _dispatchCount) > 1 &&
                        (_owner._capabilities & PluginCapabilities.AllowRedispatch) == 0)
                    {
                        throw new PluginException(
                            _owner._pluginName,
                            "interceptor.request",
                            "Plugin interceptor attempted re-dispatch without AllowRedispatch capability.");
                    }

                    var observedHandler = WrapObservedHandler(nextHandler);
                    Interlocked.Increment(ref _activeDispatchCount);
                    try
                    {
                        await _next(nextRequest, observedHandler, nextContext, nextToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        RecordDownstreamFault(ex);
                        throw;
                    }
                    finally
                    {
                        lock (_responseGate)
                        {
                            // Preserve downstream mutations as the new baseline so outer read-only plugins
                            // are not blamed for request changes performed by inner plugins.
                            _requestMutationBaseline = RequestMutationSignature.Capture(_request);
                        }

                        Interlocked.Decrement(ref _activeDispatchCount);
                    }
                }

                public void OnRequestStart(UHttpRequest request, RequestContext context)
                {
                    ThrowIfUnauthorizedResponseInjection();
                    RecordForwarded(ResponseEventSignature.ForRequestStart(request));
                    _innerHandler.OnRequestStart(request, context);
                }

                public ValueTask OnResponseStartAsync(
                    int statusCode,
                    HttpHeaders headers,
                    IResponseBodySource body,
                    RequestContext context)
                {
                    ThrowIfUnauthorizedResponseInjection();
                    RecordForwarded(ResponseEventSignature.ForResponseStart(statusCode, headers, body));
                    return _innerHandler.OnResponseStartAsync(statusCode, headers, body, context);
                }

                public void OnResponseError(UHttpException error, RequestContext context)
                {
                    ThrowIfUnauthorizedResponseInjection();
                    RecordForwarded(ResponseEventSignature.ForResponseError(error));
                    _innerHandler.OnResponseError(error, context);
                }

                private void ThrowIfUnauthorizedRequestReplacement(UHttpRequest nextRequest)
                {
                    if (_owner._canMutateRequest || ReferenceEquals(nextRequest, _request))
                        return;

                    throw new PluginException(
                        _owner._pluginName,
                        "interceptor.request",
                        "Plugin interceptor attempted request replacement without MutateRequests capability.");
                }

                private void ThrowIfUnauthorizedRequestMutation()
                {
                    if (_owner._canMutateRequest || _request == null)
                        return;

                    if (RequestMutationSignature.Capture(_request).Equals(_requestMutationBaseline))
                        return;

                    throw new PluginException(
                        _owner._pluginName,
                        "interceptor.request",
                        "Plugin interceptor attempted in-place request mutation without MutateRequests capability.");
                }

                private void ThrowIfUnauthorizedResponseShortCircuit()
                {
                    if (_owner._canMutateResponse || Volatile.Read(ref _dispatchCount) != 0)
                        return;

                    throw new PluginException(
                        _owner._pluginName,
                        "interceptor.response",
                        "Plugin interceptor attempted response short-circuit without MutateResponses capability.");
                }

                private void ThrowIfUnauthorizedResponseInjection()
                {
                    if (_owner._canMutateResponse || Volatile.Read(ref _activeDispatchCount) > 0)
                        return;

                    throw new PluginException(
                        _owner._pluginName,
                        "interceptor.response",
                        "Plugin interceptor attempted response injection without MutateResponses capability.");
                }

                private void ThrowIfUnauthorizedErrorHandling(Exception innerException = null)
                {
                    if (_owner._canHandleErrors)
                        return;

                    var downstreamFault = GetPendingDownstreamFault();
                    if (downstreamFault == null)
                        return;

                    throw new PluginException(
                        _owner._pluginName,
                        "interceptor.error",
                        "Plugin interceptor attempted error handling without HandleErrors capability.",
                        innerException ?? downstreamFault);
                }

                private void RecordDownstreamFault(Exception ex)
                {
                    if (ex == null)
                        return;

                    lock (_faultGate)
                    {
                        if (_downstreamFaults == null)
                            _downstreamFaults = new List<Exception>(1);

                        _downstreamFaults.Add(ex);
                    }
                }

                private bool TryConsumePassThroughFault(Exception ex)
                {
                    if (ex == null)
                        return false;

                    lock (_faultGate)
                    {
                        if (_downstreamFaults == null)
                            return false;

                        for (int i = 0; i < _downstreamFaults.Count; i++)
                        {
                            if (!ReferenceEquals(_downstreamFaults[i], ex))
                                continue;

                            _downstreamFaults.RemoveAt(i);
                            return true;
                        }

                        return false;
                    }
                }

                private Exception GetPendingDownstreamFault()
                {
                    lock (_faultGate)
                    {
                        return _downstreamFaults != null && _downstreamFaults.Count > 0
                            ? _downstreamFaults[0]
                            : null;
                    }
                }
                private IHttpHandler WrapObservedHandler(IHttpHandler inner)
                {
                    if (inner == null)
                        throw new ArgumentNullException(nameof(inner));

                    return _owner._canMutateResponse
                        ? inner
                        : new ObservedHandler(this, inner);
                }

                private void ValidateObservedResponses()
                {
                    if (_owner._canMutateResponse)
                        return;

                    lock (_responseGate)
                    {
                        ThrowIfObservedBufferReleased_NoLock();
                        if (_pendingCount != 0)
                            throw CreateMutationException();
                    }
                }

                private void RecordObserved(ResponseEventSignature signature)
                {
                    if (_owner._canMutateResponse)
                        return;

                    lock (_responseGate)
                    {
                        ThrowIfObservedBufferReleased_NoLock();
                        EnsureObservedCapacity_NoLock();
                        var index = (_pendingHead + _pendingCount) % _pendingObserved.Length;
                        _pendingObserved[index] = signature;
                        _pendingCount++;
                    }
                }

                private void RecordForwarded(ResponseEventSignature signature)
                {
                    if (_owner._canMutateResponse)
                        return;

                    lock (_responseGate)
                    {
                        ThrowIfObservedBufferReleased_NoLock();
                        if (_pendingCount == 0)
                            throw CreateMutationException();

                        var expected = _pendingObserved[_pendingHead];
                        _pendingObserved[_pendingHead] = default;
                        _pendingHead = (_pendingHead + 1) % _pendingObserved.Length;
                        _pendingCount--;

                        if (!expected.Equals(signature))
                            throw CreateMutationException();
                    }
                }

                private void EnsureObservedCapacity_NoLock()
                {
                    ThrowIfObservedBufferReleased_NoLock();

                    if (_pendingObserved == null)
                    {
                        _pendingObserved = ArrayPool<ResponseEventSignature>.Shared.Rent(4);
                        _pendingHead = 0;
                        _pendingCount = 0;
                        return;
                    }

                    if (_pendingCount < _pendingObserved.Length)
                        return;

                    var expanded = ArrayPool<ResponseEventSignature>.Shared.Rent(_pendingObserved.Length * 2);
                    for (int i = 0; i < _pendingCount; i++)
                    {
                        expanded[i] = _pendingObserved[(_pendingHead + i) % _pendingObserved.Length];
                    }

                    // ResponseEventSignature currently contains only value-type fields, so
                    // returning without clearing is safe and avoids redundant zeroing.
                    ArrayPool<ResponseEventSignature>.Shared.Return(_pendingObserved, clearArray: false);
                    _pendingObserved = expanded;
                    _pendingHead = 0;
                }

                private void ReleaseObservedBuffer()
                {
                    lock (_responseGate)
                    {
                        if (_pendingObserved == null)
                        {
                            _observedBufferReleased = true;
                            return;
                        }

                        // ResponseEventSignature currently contains only value-type fields, so
                        // returning without clearing is safe and avoids redundant zeroing.
                        ArrayPool<ResponseEventSignature>.Shared.Return(_pendingObserved, clearArray: false);
                        _pendingObserved = null;
                        _pendingHead = 0;
                        _pendingCount = 0;
                        _observedBufferReleased = true;
                    }
                }

                private void ThrowIfObservedBufferReleased_NoLock()
                {
                    if (!_observedBufferReleased)
                        return;

                    throw new PluginException(
                        _owner._pluginName,
                        "interceptor.response",
                        "Plugin interceptor attempted response observation after the dispatch scope completed.");
                }

                private PluginException CreateMutationException()
                {
                    return new PluginException(
                        _owner._pluginName,
                        "interceptor.response",
                        "Plugin interceptor attempted response mutation without MutateResponses capability.");
                }

                private interface IObservedBodySignature
                {
                    int UnderlyingBodyTypeHash { get; }
                    int ObservationStateHash { get; }
                }

                private sealed class ObservedHandler : IHttpHandler
                {
                    private readonly InvocationGuard _owner;
                    private readonly IHttpHandler _inner;

                    public ObservedHandler(InvocationGuard owner, IHttpHandler inner)
                    {
                        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
                        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                    }

                    public void OnRequestStart(UHttpRequest request, RequestContext context)
                    {
                        _owner.RecordObserved(ResponseEventSignature.ForRequestStart(request));
                        _inner.OnRequestStart(request, context);
                    }

                    public ValueTask OnResponseStartAsync(
                        int statusCode,
                        HttpHeaders headers,
                        IResponseBodySource body,
                        RequestContext context)
                    {
                        var observedBody = new ObservedBodySource(body);
                        _owner.RecordObserved(ResponseEventSignature.ForResponseStart(statusCode, headers, observedBody));
                        return _inner.OnResponseStartAsync(statusCode, headers, observedBody, context);
                    }

                    public void OnResponseError(UHttpException error, RequestContext context)
                    {
                        _owner.RecordObserved(ResponseEventSignature.ForResponseError(error));
                        _inner.OnResponseError(error, context);
                    }

                    private sealed class ObservedBodySource : IResponseBodySource, IObservedBodySignature
                    {
                        private readonly IResponseBodySource _innerBody;
                        private readonly int _underlyingBodyTypeHash;
                        private long _bytesRead;
                        private int _completedNaturally;
                        private int _trailersFetched;
                        private int _aborted;
                        private int _disposed;
                        private int _detached;

                        public ObservedBodySource(IResponseBodySource innerBody)
                        {
                            _innerBody = innerBody ?? throw new ArgumentNullException(nameof(innerBody));
                            _underlyingBodyTypeHash = innerBody.GetType().GetHashCode();
                        }

                        public long? Length => _innerBody.Length;

                        public int UnderlyingBodyTypeHash => _underlyingBodyTypeHash;

                        public int ObservationStateHash
                        {
                            get
                            {
                                unchecked
                                {
                                    var hash = 17;
                                    hash = (hash * 31) ^ _underlyingBodyTypeHash;
                                    hash = (hash * 31) ^ Interlocked.Read(ref _bytesRead).GetHashCode();
                                    hash = (hash * 31) ^ Volatile.Read(ref _completedNaturally);
                                    hash = (hash * 31) ^ Volatile.Read(ref _trailersFetched);
                                    hash = (hash * 31) ^ Volatile.Read(ref _aborted);
                                    hash = (hash * 31) ^ Volatile.Read(ref _disposed);
                                    hash = (hash * 31) ^ Volatile.Read(ref _detached);
                                    return hash;
                                }
                            }
                        }

                        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
                        {
                            return _innerBody.TryGetBufferedData(out data);
                        }

                        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
                        {
                            var detached = _innerBody.TryDetachBufferedBody(out body);
                            if (detached)
                                Interlocked.Exchange(ref _detached, 1);

                            return detached;
                        }

                        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
                        {
                            var pending = _innerBody.ReadAsync(destination, ct);
                            if (pending.IsCompletedSuccessfully)
                            {
                                return new ValueTask<int>(ObserveReadResult(pending.Result));
                            }

                            return AwaitReadAsync(pending);
                        }

                        public ValueTask DrainAsync(CancellationToken ct)
                        {
                            return _innerBody.DrainAsync(ct);
                        }

                        public void Abort()
                        {
                            Interlocked.Exchange(ref _aborted, 1);
                            _innerBody.Abort();
                        }

                        public async ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
                        {
                            var trailers = await _innerBody.GetTrailersAsync(ct).ConfigureAwait(false);
                            Interlocked.Exchange(ref _trailersFetched, 1);
                            return trailers;
                        }

                        public async ValueTask DisposeAsync()
                        {
                            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                                return;

                            await _innerBody.DisposeAsync().ConfigureAwait(false);
                        }

                        private async ValueTask<int> AwaitReadAsync(ValueTask<int> pending)
                        {
                            return ObserveReadResult(await pending.ConfigureAwait(false));
                        }

                        private int ObserveReadResult(int read)
                        {
                            if (read > 0)
                            {
                                Interlocked.Add(ref _bytesRead, read);
                            }
                            else if (read == 0)
                            {
                                Interlocked.Exchange(ref _completedNaturally, 1);
                            }

                            return read;
                        }
                    }
                }

                private readonly struct ResponseEventSignature
                {
                    private const int MaxPassThroughDepth = 16;

                    private readonly int _kind;
                    private readonly int _arg0;
                    private readonly int _arg1;
                    private readonly int _arg2;
                    private readonly int _arg3;
                    private readonly int _arg4;

                    private ResponseEventSignature(
                        ResponseEventKind kind,
                        int arg0,
                        int arg1,
                        int arg2,
                        int arg3,
                        int arg4)
                    {
                        _kind = (int)kind;
                        _arg0 = arg0;
                        _arg1 = arg1;
                        _arg2 = arg2;
                        _arg3 = arg3;
                        _arg4 = arg4;
                    }

                    public static ResponseEventSignature ForRequestStart(UHttpRequest request)
                    {
                        return new ResponseEventSignature(
                            ResponseEventKind.RequestStart,
                            RequestMutationSignature.ComputeHash(request),
                            0,
                            0,
                            0,
                            0);
                    }

                    public static ResponseEventSignature ForResponseStart(
                        int statusCode,
                        HttpHeaders headers,
                        IResponseBodySource body)
                    {
                        body = UnwrapPassThrough(body);
                        return new ResponseEventSignature(
                            ResponseEventKind.ResponseStart,
                            statusCode,
                            headers?.Count ?? 0,
                            ComputeHeadersHash(headers),
                            ComputeBodyTypeHash(body),
                            ComputeBodyStateHash(body));
                    }

                    public static ResponseEventSignature ForResponseError(UHttpException error)
                    {
                        var httpError = error?.HttpError;
                        return new ResponseEventSignature(
                            ResponseEventKind.ResponseError,
                            (int)(httpError?.Type ?? UHttpErrorType.Unknown),
                            StringComparer.Ordinal.GetHashCode(httpError?.Message ?? string.Empty),
                            0,
                            0,
                            0);
                    }

                    public bool Equals(ResponseEventSignature other)
                    {
                        return _kind == other._kind &&
                               _arg0 == other._arg0 &&
                               _arg1 == other._arg1 &&
                               _arg2 == other._arg2 &&
                               _arg3 == other._arg3 &&
                               _arg4 == other._arg4;
                    }

                    private static int ComputeHeadersHash(HttpHeaders headers)
                    {
                        if (headers == null || headers.Count == 0)
                            return 0;

                        unchecked
                        {
                            var hash = 17;
                            foreach (var name in headers.Names)
                            {
                                hash = (hash * 31) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(name);
                                var values = headers.GetValues(name);
                                for (int i = 0; i < values.Count; i++)
                                    hash = (hash * 31) ^ StringComparer.Ordinal.GetHashCode(values[i] ?? string.Empty);
                            }

                            return hash;
                        }
                    }

                    // A Core-trusted pass-through wrapper (the Observability handlers' ObservedResponseBodySource)
                    // forwards its inner body unchanged, so the forwarded body is compared by what it wraps (#1235).
                    // A replaced, read or otherwise changed inner body still differs from the recorded one. The
                    // depth bound only guards a pathological chain; a body still wrapped past it keeps the
                    // wrapper's type, which does not match and is rejected.
                    private static IResponseBodySource UnwrapPassThrough(IResponseBodySource body)
                    {
                        for (int depth = 0; depth < MaxPassThroughDepth; depth++)
                        {
                            if (!(body is Internal.IPassThroughResponseBodySource passThrough))
                                return body;

                            body = passThrough.Inner;
                        }

                        return body;
                    }

                    private static int ComputeBodyTypeHash(IResponseBodySource body)
                    {
                        if (body is IObservedBodySignature observedBody)
                            return observedBody.UnderlyingBodyTypeHash;

                        return body?.GetType().GetHashCode() ?? 0;
                    }

                    private static int ComputeBodyStateHash(IResponseBodySource body)
                    {
                        if (body is IObservedBodySignature observedBody)
                            return observedBody.ObservationStateHash;

                        return 0;
                    }
                }

                private enum ResponseEventKind
                {
                    RequestStart,
                    ResponseStart,
                    ResponseError
                }
            }
        }
    }
}
