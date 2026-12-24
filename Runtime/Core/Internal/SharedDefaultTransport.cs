using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Pipeline terminal of a client on the shared default transport: it reads
    /// <see cref="HttpTransportFactory.Default"/> on every dispatch, so the client follows a default the
    /// startup bootstrap replaced (Enter Play Mode without a domain reload, #1328). It never disposes the
    /// shared default; the factory and the bootstrap own it.
    /// </summary>
    internal sealed class SharedDefaultTransport : IHttpTransport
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
}
