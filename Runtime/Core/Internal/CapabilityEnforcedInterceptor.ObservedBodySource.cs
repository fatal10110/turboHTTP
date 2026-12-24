using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    internal sealed partial class CapabilityEnforcedInterceptor
    {
        private sealed partial class InvocationGuard
        {
            private sealed partial class ObservedHandler
            {
                private sealed class ObservedBodySource : IResponseBodySource, IObservedBodySignature
                {
                    private readonly IResponseBodySource _innerBody;
                    private long _bytesRead;
                    private int _completedNaturally;
                    private int _trailersFetched;
                    private int _aborted;
                    private int _disposed;
                    private int _detached;

                    public ObservedBodySource(IResponseBodySource innerBody)
                    {
                        _innerBody = innerBody ?? throw new ArgumentNullException(nameof(innerBody));
                    }

                    public long? Length => _innerBody.Length;

                    public int ObservationStateHash
                    {
                        get
                        {
                            unchecked
                            {
                                var hash = 17;
                                hash = (hash * 31) ^ Interlocked.Read(ref _bytesRead).GetHashCode();
                                hash = (hash * 31) ^ Volatile.Read(ref _completedNaturally);
                                hash = (hash * 31) ^ Volatile.Read(ref _trailersFetched);
                                hash = (hash * 31) ^ Volatile.Read(ref _aborted);
                                hash = (hash * 31) ^ Volatile.Read(ref _disposed);
                                hash = (hash * 31) ^ Volatile.Read(ref _detached);
                                return hash;
                            }
                        }
                    }

                    public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
                    {
                        return _innerBody.TryGetBufferedData(out data);
                    }

                    public bool TryDetachBufferedBody(out DetachedBufferedBody body)
                    {
                        var detached = _innerBody.TryDetachBufferedBody(out body);
                        if (detached)
                            Interlocked.Exchange(ref _detached, 1);

                        return detached;
                    }

                    public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
                    {
                        var pending = _innerBody.ReadAsync(destination, ct);
                        if (pending.IsCompletedSuccessfully)
                        {
                            return new ValueTask<int>(ObserveReadResult(pending.Result));
                        }

                        return AwaitReadAsync(pending);
                    }

                    public ValueTask DrainAsync(CancellationToken ct)
                    {
                        return _innerBody.DrainAsync(ct);
                    }

                    public void Abort()
                    {
                        Interlocked.Exchange(ref _aborted, 1);
                        _innerBody.Abort();
                    }

                    public async ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
                    {
                        var trailers = await _innerBody.GetTrailersAsync(ct).ConfigureAwait(false);
                        Interlocked.Exchange(ref _trailersFetched, 1);
                        return trailers;
                    }

                    public async ValueTask DisposeAsync()
                    {
                        if (Interlocked.Exchange(ref _disposed, 1) != 0)
                            return;

                        await _innerBody.DisposeAsync().ConfigureAwait(false);
                    }

                    private async ValueTask<int> AwaitReadAsync(ValueTask<int> pending)
                    {
                        return ObserveReadResult(await pending.ConfigureAwait(false));
                    }

                    private int ObserveReadResult(int read)
                    {
                        if (read > 0)
                        {
                            Interlocked.Add(ref _bytesRead, read);
                        }
                        else if (read == 0)
                        {
                            Interlocked.Exchange(ref _completedNaturally, 1);
                        }

                        return read;
                    }
                }
            }
        }
    }
}
