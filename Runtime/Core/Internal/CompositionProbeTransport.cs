using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    // Terminal of the constructor's composition probe (#558); never dispatched to.
    internal sealed class CompositionProbeTransport : IHttpTransport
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
}
