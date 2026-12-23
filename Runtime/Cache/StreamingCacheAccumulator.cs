using System;
using System.Buffers;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Cache
{
    /// <summary>
    /// The body a store owns: pooled segments, or one exact-size array that becomes the entry's body as it is
    /// (#492). The default value is an empty body.
    /// </summary>
    internal readonly struct CacheStoreBody
    {
        private readonly SegmentedBuffer _segments;
        private readonly byte[] _array;

        private CacheStoreBody(SegmentedBuffer segments, byte[] array, bool isTooLargeForStorage = false)
        {
            _segments = segments;
            _array = array;
            IsTooLargeForStorage = isTooLargeForStorage;
        }

        /// <summary>A body above the storage's own limit, never collected: its store only removes what the response
        /// supersedes (#1725).</summary>
        internal static CacheStoreBody TooLargeForStorage => new CacheStoreBody(null, null, isTooLargeForStorage: true);

        internal bool IsTooLargeForStorage { get; }

        /// <summary>Takes over <paramref name="array"/>: nobody else may write to it or return it to a pool.</summary>
        internal static CacheStoreBody FromOwnedArray(byte[] array)
        {
            return new CacheStoreBody(null, array);
        }

        public static implicit operator CacheStoreBody(SegmentedBuffer segments)
        {
            return new CacheStoreBody(segments, null);
        }

        /// <summary>The body as memory that outlives <see cref="Dispose"/>; only pooled segments are copied.</summary>
        internal ReadOnlyMemory<byte> ToEntryBody()
        {
            return _segments != null ? _segments.AsSequence().ToArray() : _array;
        }

        /// <summary>Returns the pooled segments, if any. Safe to call more than once (also on copies).</summary>
        internal void Dispose()
        {
            _segments?.Dispose();
        }
    }

    internal interface IStreamingCacheAccumulator : IDisposable
    {
        void Write(ReadOnlySpan<byte> chunk);
        CacheStoreBody DetachBuffer();
    }

    /// <summary>Collects a body of unknown length in pooled segments.</summary>
    internal sealed class SegmentedBufferStreamingCacheAccumulator : IStreamingCacheAccumulator
    {
        private SegmentedBuffer _buffer = new SegmentedBuffer();

        public void Write(ReadOnlySpan<byte> chunk)
        {
            _buffer.Write(chunk);
        }

        public CacheStoreBody DetachBuffer()
        {
            var buffer = _buffer;
            _buffer = null;
            return buffer;
        }

        public void Dispose()
        {
            _buffer?.Dispose();
            _buffer = null;
        }
    }

    /// <summary>
    /// Collects a body of known length straight into the array the cache entry keeps (#492). The caller bounds the
    /// length by the storage limit. The array is allocated by the first Write, so a response whose body never
    /// arrives or is never read costs nothing.
    /// </summary>
    internal sealed class ExactLengthStreamingCacheAccumulator : IStreamingCacheAccumulator
    {
        // The largest byte[] .NET allows; a policy may raise the storage limit past it.
        private const int MaxArrayBytes = 0x7FFFFFC7;

        private readonly int _length;
        private byte[] _body;
        private int _written;

        /// <summary>True when the length is known and fits one array.</summary>
        internal static bool Supports(long? length)
        {
            return length.HasValue && length.Value >= 0 && length.Value <= MaxArrayBytes;
        }

        internal ExactLengthStreamingCacheAccumulator(int length)
        {
            if (length < 0)
                throw new ArgumentOutOfRangeException(nameof(length));

            _length = length;
        }

        public void Write(ReadOnlySpan<byte> chunk)
        {
            if (chunk.Length > _length - _written)
                throw new InvalidOperationException("The body is longer than its announced length.");
            if (chunk.IsEmpty)
                return;

            _body = _body ?? new byte[_length];
            chunk.CopyTo(_body.AsSpan(_written));
            _written += chunk.Length;
        }

        public CacheStoreBody DetachBuffer()
        {
            if (_written != _length)
                throw new InvalidOperationException("The body is shorter than its announced length.");

            var body = _body;
            _body = null;
            return CacheStoreBody.FromOwnedArray(body);
        }

        public void Dispose()
        {
            _body = null;
        }
    }
}
