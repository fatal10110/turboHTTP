using System;
using System.Threading;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    internal sealed partial class InflateLayerStream
    {
        /// <summary>
        /// Checkpoint before every source read (#774). A body that decodes to nothing (empty stored blocks, empty
        /// gzip members, an inner layer's zero output) loops through source reads without returning to the
        /// caller, so disposal and cancellation are observed here, including on the synchronous path, which takes
        /// the token of the read in progress from the budget.
        /// </summary>
        private void BeforeSourceRead(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            _budget?.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Makes room at the end of <see cref="_in"/> for a source read and returns the write offset. Keeps the
        /// trailer window during the trailer phase and only the unconsumed bytes otherwise.
        /// </summary>
        private int PrepareFill()
        {
            Compact(_phase == Phase.Trailer ? _windowStart : _inPos);
            return BeginSourceRead();
        }

        /// <summary>
        /// Rents the buffer for the first source read and grows a small one that is full, so a source read always
        /// asks for at least one byte: a zero-length read would look like the end of the source.
        /// </summary>
        private int BeginSourceRead()
        {
            if (_inEnd == _in.Length)
            {
                if (_in.Length >= InputBufferBytes)
                    throw new InvalidOperationException("Decoder input buffer has no room.");

                var larger = ByteArrayPool.Rent(_in.Length == 0 ? _initialInputBytes : InputBufferBytes);
                Buffer.BlockCopy(_in, 0, larger, 0, _inEnd);
                ReplaceInput(larger);
            }

            _unreturnedSourceReads++;
            return _inEnd;
        }

        private void FillFromSource(int read)
        {
            _unreturnedSourceReads--;
            if (read <= 0)
            {
                _sourceEnded = true;
                return;
            }

            _budget?.Charge(read, _sourceIsWire);
            _inEnd += read;
        }

        private void Compact(int keepFrom)
        {
            if (keepFrom <= 0)
                return;

            var keep = _inEnd - keepFrom;
            if (keep > 0)
                Buffer.BlockCopy(_in, keepFrom, _in, 0, keep);

            _inEnd = keep;
            _inPos -= keepFrom;
            _windowStart = Math.Max(0, _windowStart - keepFrom);
            _handEnd = Math.Max(0, _handEnd - keepFrom);
        }

        // Inflater input: hands out buffered bytes in chunks of at most MaxHandBytes; the layer refills _in from the
        // source only when everything handed so far was pulled, keeping the last HistoryBytes for the trailer.
        private int HandToInflater(Span<byte> destination)
        {
            var count = Math.Min(destination.Length, Math.Min(_inEnd - _inPos, MaxHandBytes));
            _in.AsSpan(_inPos, count).CopyTo(destination);
            _inPos += count;
            return count;
        }

        private int PrepareInflaterFill()
        {
            Compact(Math.Max(_windowStart, _inPos - HistoryBytes));
            return BeginSourceRead();
        }

        internal int ReadForInflater(Span<byte> destination)
        {
            if (destination.IsEmpty)
                return 0;

            if (_inPos == _inEnd)
            {
                // Nothing buffered: report it instead of reading the source here (#788, #791). The inflater returns
                // what it decoded so far; the layer's read refills _in and runs it again. After the source ended,
                // an inflater still asking for input marks the body as truncated.
                if (_sourceEnded)
                    _inflaterStarved = true;
                else
                    _inflaterNeedsInput = true;

                return 0;
            }

            return HandToInflater(destination);
        }
    }
}
