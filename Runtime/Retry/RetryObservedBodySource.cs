using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Retry
{
    /// <summary>
    /// Forwards the body of a retried attempt's response unchanged and notes whether it failed while the
    /// response-start callback ran. A buffered body is read inside that callback, and its failure goes straight
    /// to the caller: neither the callback nor the dispatch reports it to the retry handlers (#1921).
    /// </summary>
    internal sealed class RetryObservedBodySource : IResponseBodySource
    {
        private readonly IResponseBodySource _inner;

        // Reads are sequential, but Abort may come from another thread, and a streamed body is already the
        // caller's while the callback returns.
        private volatile bool _failed;
        private volatile bool _partlyRead;
        private volatile bool _observationEnded;

        private RetryObservedBodySource(IResponseBodySource inner)
        {
            _inner = inner;
        }

        /// <summary>
        /// Delivers the response start to <paramref name="handler"/>. Returns true when the body failed, was
        /// aborted or was dropped partway before the callback completed.
        /// </summary>
        internal static async ValueTask<bool> DeliverAsync(
            IHttpHandler handler,
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            if (body == null)
            {
                await handler.OnResponseStartAsync(statusCode, headers, null, context).ConfigureAwait(false);
                return false;
            }

            var observed = new RetryObservedBodySource(body);
            await handler.OnResponseStartAsync(statusCode, headers, observed, context).ConfigureAwait(false);

            // A streamed body lives on; its later reads go straight to the inner body.
            observed._observationEnded = true;
            return observed._failed;
        }

        public long? Length => _inner.Length;

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            try
            {
                return _inner.TryGetBufferedData(out data);
            }
            catch
            {
                _failed = true;
                throw;
            }
        }

        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            try
            {
                return _inner.TryDetachBufferedBody(out body);
            }
            catch
            {
                _failed = true;
                throw;
            }
        }

        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            return _observationEnded ? _inner.ReadAsync(destination, ct) : ObserveReadAsync(destination, ct);
        }

        public ValueTask DrainAsync(CancellationToken ct)
        {
            _partlyRead = false;
            return _inner.DrainAsync(ct);
        }

        public void Abort()
        {
            // Also how the buffered collector rejects a body that was handed over whole but is over the size
            // limit (#1946), so this can follow a successful detach.
            _failed = true;
            _inner.Abort();
        }

        public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
        {
            return _observationEnded ? _inner.GetTrailersAsync(ct) : ObserveTrailersAsync(ct);
        }

        public ValueTask DisposeAsync()
        {
            // Read in part, then dropped without its end: a buffered body over the size limit ends this way.
            if (_partlyRead)
                _failed = true;

            return _observationEnded ? _inner.DisposeAsync() : ObserveDisposeAsync();
        }

        private async ValueTask<int> ObserveReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            try
            {
                var read = await _inner.ReadAsync(destination, ct).ConfigureAwait(false);
                _partlyRead = read > 0;
                return read;
            }
            catch
            {
                _failed = true;
                throw;
            }
        }

        private async ValueTask<HttpHeaders> ObserveTrailersAsync(CancellationToken ct)
        {
            try
            {
                return await _inner.GetTrailersAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                _failed = true;
                throw;
            }
        }

        private async ValueTask ObserveDisposeAsync()
        {
            try
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                _failed = true;
                throw;
            }
        }
    }
}
