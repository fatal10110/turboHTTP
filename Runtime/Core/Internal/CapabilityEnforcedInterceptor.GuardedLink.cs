using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    internal sealed partial class CapabilityEnforcedInterceptor
    {
        /// <summary>
        /// One guarded interceptor in one built pipeline: wraps the plugin's interceptor once (#546) and routes
        /// each call of the shared <c>next</c> to the guard of the request it belongs to.
        /// </summary>
        private sealed class GuardedLink
        {
            private readonly CapabilityEnforcedInterceptor _owner;
            private readonly DispatchFunc _next;
            private readonly DispatchFunc _wrapped;
            // Guards _firstActive and the ActivePrevious/ActiveNext links of the guards in the list.
            private readonly object _gate = new object();
            // The running dispatches that use _wrapped. No two of them share a context or a request.
            private InvocationGuard _firstActive;

            public GuardedLink(CapabilityEnforcedInterceptor owner, DispatchFunc next)
            {
                _owner = owner;
                _next = next;
                _wrapped = owner._inner.Wrap(NextAsync);
                if (_wrapped == null)
                {
                    // The pipeline's own null check would name this wrapper, not the plugin's interceptor.
                    throw new ArgumentException(
                        "Interceptor '" + owner._inner.GetType().FullName + "' returned a null dispatch function from Wrap.");
                }
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken)
            {
                return new InvocationGuard(_owner, this, _next, request, handler, context)
                    .InvokeAsync(cancellationToken);
            }

            /// <summary>
            /// Returns the dispatch function for <paramref name="guard"/>: the shared one, or one bound to the
            /// guard when a running dispatch has the same context or request (an outer interceptor hedges, or
            /// redispatches from a handler callback), because <see cref="NextAsync"/> could not tell them apart.
            /// Pair with <see cref="Leave"/>.
            /// </summary>
            public DispatchFunc Enter(InvocationGuard guard)
            {
                lock (_gate)
                {
                    if (FindByContext_NoLock(guard.Context) == null && FindByRequest_NoLock(guard.Request) == null)
                    {
                        guard.IsActive = true;
                        guard.ActiveNext = _firstActive;
                        if (_firstActive != null)
                            _firstActive.ActivePrevious = guard;
                        _firstActive = guard;
                        return _wrapped;
                    }
                }

                return _owner._inner.Wrap(guard.GuardedNextAsync);
            }

            public void Leave(InvocationGuard guard)
            {
                lock (_gate)
                {
                    if (!guard.IsActive)
                        return;

                    guard.IsActive = false;
                    if (guard.ActivePrevious != null)
                        guard.ActivePrevious.ActiveNext = guard.ActiveNext;
                    else
                        _firstActive = guard.ActiveNext;
                    if (guard.ActiveNext != null)
                        guard.ActiveNext.ActivePrevious = guard.ActivePrevious;
                    guard.ActivePrevious = null;
                    guard.ActiveNext = null;
                }
            }

            // The handler the plugin received is the guard itself. A plugin that wraps the handler is matched by
            // the context, or by the request when it also replaced the context. An AsyncLocal would not do: a
            // handler callback may run on a connection's read loop, in the execution context of another request.
            private Task NextAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken)
            {
                var guard = handler as InvocationGuard;
                if (guard == null || !ReferenceEquals(guard.Link, this))
                {
                    lock (_gate)
                    {
                        guard = FindByContext_NoLock(context) ?? FindByRequest_NoLock(request);
                    }
                }

                if (guard == null)
                {
                    return Task.FromException(new PluginException(
                        _owner._pluginName,
                        "interceptor.request",
                        "Plugin interceptor called next with a handler, context and request that belong to no running " +
                        "dispatch: pass on at least one of those it received, before its dispatch completes."));
                }

                return guard.GuardedNextAsync(request, handler, context, cancellationToken);
            }

            private InvocationGuard FindByContext_NoLock(RequestContext context)
            {
                if (context == null)
                    return null;

                var guard = _firstActive;
                while (guard != null && !ReferenceEquals(guard.Context, context))
                    guard = guard.ActiveNext;
                return guard;
            }

            private InvocationGuard FindByRequest_NoLock(UHttpRequest request)
            {
                if (request == null)
                    return null;

                var guard = _firstActive;
                while (guard != null && !ReferenceEquals(guard.Request, request))
                    guard = guard.ActiveNext;
                return guard;
            }
        }
    }
}
