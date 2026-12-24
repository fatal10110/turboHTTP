using System;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    internal sealed partial class CapabilityEnforcedInterceptor
    {
        private sealed partial class InvocationGuard
        {
            private sealed partial class ObservedHandler : IHttpHandler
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
            }
        }
    }
}
