using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    internal static class ResponseBodyDiscardHelper
    {
        /// <summary>
        /// Bytes of an intermediate body (a suppressed retryable response, a followed redirect, a
        /// rejected 401) read to keep the connection reusable when the transport does not drain
        /// bodies itself (#514, #1494). A longer body, or one declaring a longer
        /// <see cref="IResponseBodySource.Length"/>, is aborted instead, which closes the connection:
        /// a peer must not make an intermediate hop download an unbounded body. Matches the
        /// HTTP/1.1 transport's keep-alive drain budget.
        /// </summary>
        internal const int IntermediateBodyDiscardBudgetBytes = 64 * 1024;

        private const int DiscardReadBufferBytes = 8 * 1024;

        /// <summary>
        /// Discards an intermediate response body bounded in bytes as well as time. When the
        /// transport marks <paramref name="context"/> with
        /// <see cref="TransportBehaviorFlags.SelfDrainsResponseBody"/>, the body is disposed without
        /// being read: the transport bounds that drain itself (HTTP/1.1 drains at most 64 KiB within
        /// 2 s for keep-alive, else closes the connection; HTTP/2 resets the stream). Otherwise at
        /// most <see cref="IntermediateBodyDiscardBudgetBytes"/> are read within
        /// <paramref name="responseDiscardTimeout"/>, and the body is aborted past either bound.
        /// The body is disposed (or aborted) exactly once on every path.
        /// </summary>
        internal static ValueTask DiscardBoundedAsync(
            IResponseBodySource body,
            RequestContext context,
            CancellationToken dispatchCancellationToken,
            TimeSpan responseDiscardTimeout)
        {
            if (body == null)
                return default;
            if (responseDiscardTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(responseDiscardTimeout));

            if (context != null && context.GetState(TransportBehaviorFlags.SelfDrainsResponseBody, false))
                return DisposeSelfDrainingBodyAsync(body);

            return DiscardAsync(
                new BudgetedDiscardBody(body, IntermediateBodyDiscardBudgetBytes),
                dispatchCancellationToken,
                responseDiscardTimeout);
        }

        internal static async ValueTask DiscardAsync(
            IResponseBodySource body,
            CancellationToken dispatchCancellationToken,
            TimeSpan responseDiscardTimeout)
        {
            if (body == null)
                return;
            if (responseDiscardTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(responseDiscardTimeout));

            var drained = false;
            var aborted = false;
            CancellationTokenSource discardTimeoutCts = null;
            try
            {
                discardTimeoutCts = dispatchCancellationToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(dispatchCancellationToken)
                    : new CancellationTokenSource();
                discardTimeoutCts.CancelAfter(responseDiscardTimeout);

                try
                {
                    await body.DrainAsync(discardTimeoutCts.Token).ConfigureAwait(false);
                    drained = true;
                }
                catch (Exception ex)
                {
                    // One clause: under IL2CPP a rethrow from an earlier clause of a filtered try is
                    // caught by a later one, which here swallowed the caller's cancellation (#320).
                    AbortQuietly(body);
                    aborted = true;
                    if (ex is OperationCanceledException && dispatchCancellationToken.IsCancellationRequested)
                        throw;
                }
            }
            finally
            {
                discardTimeoutCts?.Dispose();

                try
                {
                    if (!drained && !aborted)
                    {
                        AbortQuietly(body);
                        aborted = true;
                    }

                    await body.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    if (!aborted)
                        AbortQuietly(body);
                }
            }
        }

        // An abort that throws is the body's own failure: it must not reach the caller, replace the caller's
        // cancellation or skip the dispose that follows.
        internal static void AbortQuietly(IResponseBodySource body)
        {
            try
            {
                body.Abort();
            }
            catch
            {
            }
        }

        private static async ValueTask DisposeSelfDrainingBodyAsync(IResponseBodySource body)
        {
            try
            {
                await body.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // A dispose that cannot complete releases the transport resources instead; an
                // intermediate body's failure is not the caller's.
                AbortQuietly(body);
            }
        }

        /// <summary>
        /// Wraps an intermediate body so <see cref="DiscardAsync"/>'s drain reads at most
        /// <c>budgetBytes</c> (plus one byte that tells a body ending at the budget from a longer one)
        /// and aborts the rest (#514, #1494). Every other member forwards to the wrapped body, which
        /// <see cref="DiscardAsync"/> still disposes or aborts exactly once.
        /// </summary>
        private sealed class BudgetedDiscardBody : IResponseBodySource
        {
            private readonly IResponseBodySource _inner;
            private readonly long _budgetBytes;

            internal BudgetedDiscardBody(IResponseBodySource inner, long budgetBytes)
            {
                _inner = inner;
                _budgetBytes = budgetBytes;
            }

            public long? Length => _inner.Length;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data) => _inner.TryGetBufferedData(out data);

            public bool TryDetachBufferedBody(out DetachedBufferedBody body) => _inner.TryDetachBufferedBody(out body);

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) => _inner.ReadAsync(destination, ct);

            public async ValueTask DrainAsync(CancellationToken ct)
            {
                var length = _inner.Length;
                if (length.HasValue && length.Value > _budgetBytes)
                {
                    _inner.Abort();
                    return;
                }

                var buffer = ByteArrayPool.Rent((int)Math.Min(DiscardReadBufferBytes, _budgetBytes + 1));
                try
                {
                    long total = 0;
                    while (true)
                    {
                        var toRead = (int)Math.Min(buffer.Length, _budgetBytes - total + 1);
                        var read = await _inner.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                        if (read <= 0)
                            return;

                        total += read;
                        if (total > _budgetBytes)
                        {
                            _inner.Abort();
                            return;
                        }
                    }
                }
                finally
                {
                    ByteArrayPool.Return(buffer);
                }
            }

            public void Abort() => _inner.Abort();

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => _inner.GetTrailersAsync(ct);

            public ValueTask DisposeAsync() => _inner.DisposeAsync();
        }
    }
}
