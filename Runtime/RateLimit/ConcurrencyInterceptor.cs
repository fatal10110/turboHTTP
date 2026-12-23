using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.RateLimit
{
    /// <summary>
    /// Interceptor that enforces per-host and global concurrency limits on HTTP requests.
    /// <para><b>Permit lifetime:</b> a permit is held while the request is sent and until the
    /// response headers are delivered, i.e. for the downstream dispatch. A buffered response is
    /// read completely within that time; for <c>SendStreamingAsync</c> the permit is released when
    /// the headers arrive, so reading a streamed body is not counted against these limits. The
    /// connection pool (<c>ConnectionPoolOptions.MaxConnectionsPerHost</c>) still bounds the
    /// sockets a streamed body keeps busy.</para>
    /// <para><b>Permit wait:</b> the request <see cref="UHttpRequest.Timeout"/> starts in the transport,
    /// after the permit, so by default it does not cover the time a request waits for a permit, and that
    /// wait is unbounded. With a limiter built with a <see cref="ConcurrencyLimiter.MaxWait"/>, a request
    /// waits at most that long and at most its own <see cref="UHttpRequest.Timeout"/>, then fails with a
    /// <see cref="UHttpException"/> of type <see cref="UHttpErrorType.Timeout"/>; with a
    /// <see cref="ConcurrencyLimiter.MaxQueueLength"/>, a request that would wait while the queue is full
    /// fails at once with <see cref="UHttpErrorType.LimitExceeded"/> (#506).</para>
    /// </summary>
    public sealed class ConcurrencyInterceptor : IHttpInterceptor, IDisposable, IInterceptorRole
    {
        // Pipeline ordering role, checked by UHttpClient (#55).
        InterceptorRole IInterceptorRole.Role => InterceptorRole.Concurrency;

        private readonly ConcurrencyLimiter _limiter;
        private readonly bool _ownsLimiter;
        private int _disposed;

        /// <summary>
        /// Creates a new concurrency interceptor using the specified limiter.
        /// </summary>
        /// <param name="limiter">The concurrency limiter to enforce limits with.</param>
        /// <exception cref="ArgumentNullException"><paramref name="limiter"/> is null.</exception>
        public ConcurrencyInterceptor(ConcurrencyLimiter limiter)
        {
            _limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
            _ownsLimiter = false;
        }

        /// <summary>
        /// Creates a new concurrency interceptor with the specified limits.
        /// </summary>
        /// <param name="maxConnectionsPerHost">Maximum concurrent connections per host. Default 6.</param>
        /// <param name="maxTotalConnections">Maximum total concurrent connections. Default 64.</param>
        public ConcurrencyInterceptor(int maxConnectionsPerHost = 6, int maxTotalConnections = 64)
        {
            _limiter = new ConcurrencyLimiter(maxConnectionsPerHost, maxTotalConnections);
            _ownsLimiter = true;
        }

        /// <summary>
        /// Wraps <paramref name="next"/> so each request holds a per-host and a global slot until its response completes.
        /// </summary>
        /// <param name="next">The next pipeline stage.</param>
        /// <returns>The limiting dispatch delegate.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="next"/> is null.</exception>
        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return async (request, handler, context, cancellationToken) =>
            {
                ThrowIfDisposed();

                var host = ExtractHost(request.Uri);
                context.RecordEvent("ConcurrencyAcquire");

                // The lease returns exactly the permit this request took, once (#509).
                var timeout = context.GetEffectiveTimeout(request);
                var lease = await _limiter.AcquireLeaseAsync(host, timeout, cancellationToken).ConfigureAwait(false);
                try
                {
                    context.RecordEvent("ConcurrencyAcquired");
                    await next(request, handler, context, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    lease.Dispose();
                    context.RecordEvent("ConcurrencyReleased");
                }
            };
        }

        /// <summary>
        /// Disposes the limiter when this interceptor created it; a limiter passed to the constructor is owned by the caller.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            if (_ownsLimiter)
                _limiter.Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(ConcurrencyInterceptor));
        }

        private static string ExtractHost(Uri uri)
        {
            if (uri == null)
                throw new ArgumentNullException(nameof(uri));

            return uri.Authority;
        }
    }
}
