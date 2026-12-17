using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core
{
    /// <summary>
    /// The request-rewrite contract of interceptors that send a modified copy of the request
    /// (architecture.md, "Request mutation"; #758): the copy is on <see cref="RequestContext.Request"/>
    /// only while it is dispatched, the caller's request is put back once <c>next</c> has finished on
    /// every path (success, failure, cancellation), and the copy is disposed when <c>next</c> fails.
    /// Internal on purpose: the public form of this primitive is owner-tracked (#76).
    /// </summary>
    internal static class RequestRewriteDispatch
    {
        /// <summary>
        /// Dispatches <paramref name="rewritten"/> through <paramref name="next"/> in place of
        /// <paramref name="request"/>. When both are the same instance this is a plain
        /// <paramref name="next"/> call. Otherwise <paramref name="rewritten"/> (a copy made with
        /// <see cref="UHttpRequest.CopyWithSharedContent"/> or <see cref="UHttpRequest.Clone"/>) is
        /// owned by this call: it is set on <paramref name="context"/> before <paramref name="next"/>
        /// runs, <paramref name="request"/> is restored after it completes, and the copy is disposed
        /// when <paramref name="next"/> throws synchronously, faults or is canceled.
        /// </summary>
        internal static Task DispatchAsync(
            DispatchFunc next,
            UHttpRequest request,
            UHttpRequest rewritten,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            if (ReferenceEquals(rewritten, request))
                return next(request, handler, context, cancellationToken);

            return DispatchCopyAsync(next, request, rewritten, handler, context, cancellationToken);
        }

        private static async Task DispatchCopyAsync(
            DispatchFunc next,
            UHttpRequest request,
            UHttpRequest rewritten,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            // The await is inside the try: an asynchronous failure or cancellation of next() must
            // dispose the copy and restore the caller's request exactly like a synchronous throw.
            context.UpdateRequest(rewritten);
            try
            {
                await next(rewritten, handler, context, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                rewritten.Dispose();
                throw;
            }
            finally
            {
                context.UpdateRequest(request);
            }
        }
    }
}
