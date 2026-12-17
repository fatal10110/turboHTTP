using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// IAsyncEnumerable adapter over WebSocket receive calls. Exclusivity is taken per enumerator: when
    /// <see cref="GetAsyncEnumerator"/> starts an enumeration (it throws when another one is active), and released
    /// when that enumerator is disposed, so a sequence that is created but never enumerated holds nothing (#1111).
    /// </summary>
    internal sealed class WebSocketAsyncEnumerable : IAsyncEnumerable<WebSocketMessage>
    {
        private readonly Func<CancellationToken, ValueTask<WebSocketMessage>> _receiveAsync;
        private readonly Action _acquire;
        private readonly Action _release;
        private readonly CancellationToken _baseCancellationToken;

        /// <param name="receiveAsync">Receives the next message.</param>
        /// <param name="acquire">Takes the owner's exclusivity; throws when it cannot (nothing is held then).</param>
        /// <param name="release">Releases what <paramref name="acquire"/> took; called once per started enumerator.</param>
        /// <param name="baseCancellationToken">The token the sequence was created with.</param>
        public WebSocketAsyncEnumerable(
            Func<CancellationToken, ValueTask<WebSocketMessage>> receiveAsync,
            Action acquire,
            Action release,
            CancellationToken baseCancellationToken)
        {
            _receiveAsync = receiveAsync ?? throw new ArgumentNullException(nameof(receiveAsync));
            _acquire = acquire ?? throw new ArgumentNullException(nameof(acquire));
            _release = release ?? throw new ArgumentNullException(nameof(release));
            _baseCancellationToken = baseCancellationToken;
        }

        public IAsyncEnumerator<WebSocketMessage> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            _acquire();

            CancellationToken effectiveToken;
            CancellationTokenSource linkedCts = null;
            try
            {
                // The same token passed twice (ReceiveAllAsync(ct).WithCancellation(ct)) needs no link (#1115).
                if (_baseCancellationToken.CanBeCanceled &&
                    cancellationToken.CanBeCanceled &&
                    !_baseCancellationToken.Equals(cancellationToken))
                {
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_baseCancellationToken, cancellationToken);
                    effectiveToken = linkedCts.Token;
                }
                else if (_baseCancellationToken.CanBeCanceled)
                {
                    effectiveToken = _baseCancellationToken;
                }
                else
                {
                    effectiveToken = cancellationToken;
                }
            }
            catch
            {
                _release();
                throw;
            }

            return new Enumerator(_receiveAsync, _release, effectiveToken, linkedCts);
        }

        private sealed class Enumerator : IAsyncEnumerator<WebSocketMessage>
        {
            private readonly Func<CancellationToken, ValueTask<WebSocketMessage>> _receiveAsync;
            private readonly Action _onDispose;
            private readonly CancellationToken _cancellationToken;
            private readonly CancellationTokenSource _linkedCts;

            private int _disposed;

            public Enumerator(
                Func<CancellationToken, ValueTask<WebSocketMessage>> receiveAsync,
                Action onDispose,
                CancellationToken cancellationToken,
                CancellationTokenSource linkedCts)
            {
                _receiveAsync = receiveAsync;
                _onDispose = onDispose;
                _cancellationToken = cancellationToken;
                _linkedCts = linkedCts;
            }

            public WebSocketMessage Current { get; private set; }

            public async ValueTask<bool> MoveNextAsync()
            {
                ThrowIfDisposed();

                WebSocketMessage message;
                try
                {
                    message = await _receiveAsync(_cancellationToken).ConfigureAwait(false);
                }
                catch (WebSocketException ex) when (ex.Error == WebSocketError.ConnectionClosed)
                {
                    return false;
                }

                Current = message;
                return true;
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                    return default;

                try
                {
                    _linkedCts?.Dispose();
                }
                finally
                {
                    _onDispose();
                }

                return default;
            }

            private void ThrowIfDisposed()
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(Enumerator));
            }
        }
    }
}
