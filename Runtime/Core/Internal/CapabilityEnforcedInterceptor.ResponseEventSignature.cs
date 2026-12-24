using System;
using System.Runtime.CompilerServices;

namespace TurboHTTP.Core.Internal
{
    internal sealed partial class CapabilityEnforcedInterceptor
    {
        private sealed partial class InvocationGuard
        {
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
                        ComputeBodyIdentityHash(body),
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

                // A Core-trusted pass-through wrapper (the Observability handlers' ObservedResponseBodySource)
                // forwards its inner body unchanged, so the forwarded body is compared by what it wraps (#1235).
                // A replaced, read or otherwise changed inner body still differs from the recorded one. The
                // depth bound only guards a pathological chain; a body still wrapped past it is compared as
                // the wrapper, which is not the recorded instance and is rejected.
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

                // Every response gets its own ObservedBodySource, so the instance also tells apart the bodies
                // of two requests (#542).
                private static int ComputeBodyIdentityHash(IResponseBodySource body)
                {
                    return body != null ? RuntimeHelpers.GetHashCode(body) : 0;
                }

                private static int ComputeBodyStateHash(IResponseBodySource body)
                {
                    if (body is IObservedBodySignature observedBody)
                        return observedBody.ObservationStateHash;

                    return 0;
                }
            }
        }
    }
}
