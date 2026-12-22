using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core
{
    internal static class BufferedDispatchBridge
    {
        internal static Task<UHttpResponse> CollectResponseAsync(
            DispatchFunc dispatch,
            UHttpRequest request,
            RequestContext context,
            CancellationToken cancellationToken,
            long maxBodyBytes = UHttpClientOptions.DefaultMaxBufferedResponseBodySize)
        {
            DispatchCompletion.Prepare(dispatch, request, context, streaming: false);

            var collector = new BufferedResponseCollectorHandler(request, context, cancellationToken, maxBodyBytes);
            DispatchCompletion.Run(dispatch, request, collector, context, cancellationToken);
            return collector.ResponseTask;
        }

        internal static Task<UHttpResponse> CollectResponseAsync(
            IHttpTransport transport,
            UHttpRequest request,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            if (transport == null)
                throw new ArgumentNullException(nameof(transport));

            return CollectResponseAsync(transport.DispatchAsync, request, context, cancellationToken);
        }
    }
}
