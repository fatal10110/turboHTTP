using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// A response body over an array that completes every call synchronously: exposed as buffered data, or only
    /// through reads of at most the chunk size.
    /// </summary>
    internal sealed class RecordReplayTestBodySource : IResponseBodySource
    {
        private readonly byte[] _payload;
        private readonly bool _streamed;
        private readonly int _chunkSize;
        private int _offset;

        internal RecordReplayTestBodySource(byte[] payload, bool streamed, int chunkSize)
        {
            _payload = payload;
            _streamed = streamed;
            _chunkSize = chunkSize;
        }

        internal bool Disposed { get; private set; }

        public long? Length => _streamed ? (long?)null : _payload.Length;

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            data = _streamed ? default : new ReadOnlyMemory<byte>(_payload);
            return !_streamed;
        }

        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            body = default;
            return false;
        }

        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            var count = Math.Min(Math.Min(_chunkSize, destination.Length), _payload.Length - _offset);
            _payload.AsMemory(_offset, count).CopyTo(destination);
            _offset += count;
            return new ValueTask<int>(count);
        }

        public ValueTask DrainAsync(CancellationToken ct)
        {
            _offset = _payload.Length;
            return default;
        }

        public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
        {
            return new ValueTask<HttpHeaders>(HttpHeaders.Empty);
        }

        public void Abort()
        {
            Disposed = true;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return default;
        }
    }
}
