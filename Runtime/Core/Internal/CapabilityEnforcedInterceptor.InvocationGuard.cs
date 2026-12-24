using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    internal sealed partial class CapabilityEnforcedInterceptor
    {
        private sealed partial class InvocationGuard : IHttpHandler
        {
            private readonly CapabilityEnforcedInterceptor _owner;
            private readonly GuardedLink _link;
            private readonly DispatchFunc _next;
            private readonly UHttpRequest _request;
            private readonly RequestContext _context;
            private readonly IHttpHandler _innerHandler;
            // Captured only when the request guard is active (the plugin lacks MutateRequests).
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
                GuardedLink link,
                DispatchFunc next,
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context)
            {
                _owner = owner ?? throw new ArgumentNullException(nameof(owner));
                _link = link ?? throw new ArgumentNullException(nameof(link));
                _next = next ?? throw new ArgumentNullException(nameof(next));
                _request = request;
                _context = context;
                _innerHandler = handler ?? throw new ArgumentNullException(nameof(handler));
                if (!owner._canMutateRequest)
                    _requestMutationBaseline = RequestMutationSignature.Capture(request);
            }

            public GuardedLink Link => _link;
            public UHttpRequest Request => _request;
            public RequestContext Context => _context;

            // List state owned by GuardedLink, under its gate.
            public bool IsActive;
            public InvocationGuard ActivePrevious;
            public InvocationGuard ActiveNext;

            public async Task InvokeAsync(CancellationToken cancellationToken)
            {
                var wrapped = _link.Enter(this);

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
                    _link.Leave(this);
                    ReleaseObservedBuffer();
                }
            }

            public async Task GuardedNextAsync(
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
                    if (!_owner._canMutateRequest)
                    {
                        lock (_responseGate)
                        {
                            // Preserve downstream mutations as the new baseline so outer read-only plugins
                            // are not blamed for request changes performed by inner plugins.
                            _requestMutationBaseline = RequestMutationSignature.Capture(_request);
                        }
                    }

                    Interlocked.Decrement(ref _activeDispatchCount);
                }
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                ThrowIfUnauthorizedResponseInjection();
                if (!_owner._canMutateResponse)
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
                if (!_owner._canMutateResponse)
                    RecordForwarded(ResponseEventSignature.ForResponseStart(statusCode, headers, body));
                return _innerHandler.OnResponseStartAsync(statusCode, headers, body, context);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                ThrowIfUnauthorizedResponseInjection();
                if (!_owner._canMutateResponse)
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

            // Called by ObservedHandler, which exists only while the response guard is active.
            private void RecordObserved(ResponseEventSignature signature)
            {
                lock (_responseGate)
                {
                    ThrowIfObservedBufferReleased_NoLock();
                    EnsureObservedCapacity_NoLock();
                    var index = (_pendingHead + _pendingCount) % _pendingObserved.Length;
                    _pendingObserved[index] = signature;
                    _pendingCount++;
                }
            }

            // Callers check that the response guard is active before they build the signature (#546).
            private void RecordForwarded(ResponseEventSignature signature)
            {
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
        }
    }
}
