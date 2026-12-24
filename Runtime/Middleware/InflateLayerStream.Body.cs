using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;

namespace TurboHTTP.Middleware
{
    internal sealed partial class InflateLayerStream
    {
        private DeflateStream CurrentInflater()
        {
            return Volatile.Read(ref _inflater) ?? throw new ObjectDisposedException(nameof(InflateLayerStream));
        }

        /// <summary>
        /// One inflater read into the caller's array (#778, class remarks). Only memory that no array backs goes
        /// through the span overload.
        /// </summary>
        private int RunInflater(Memory<byte> buffer)
        {
            var inflater = CurrentInflater();
            return MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer, out var segment)
                ? inflater.Read(segment.Array, segment.Offset, segment.Count)
                : inflater.Read(buffer.Span);
        }

        /// <summary>
        /// Runs the inflater over the buffered input only (the feeder never reads the source). Returns the decoded
        /// byte count, 0 once the DEFLATE data ended (the phase moved on), or <see cref="NeedsInput"/> when the
        /// inflater consumed every buffered byte before producing output and the source has more.
        /// </summary>
        private int InflateBuffered(Memory<byte> buffer)
        {
            _inflaterNeedsInput = false;
            var read = RunInflater(buffer);
            if (read > 0)
            {
                Observe(buffer.Span.Slice(0, read));
                return read;
            }

            if (_inflaterNeedsInput)
                return NeedsInput;

            if (_format == Format.RawDeflate && _inflaterStarved && !InflaterFinishedAfterStarving(buffer, out read))
                return read;

            EndBody();
            return 0;
        }

        /// <summary>
        /// Raw DEFLATE has no trailer, so a body cut before its final block would end like a complete one (#790):
        /// the inflater asked for input after the source ended (<see cref="_inflaterStarved"/>). A finished
        /// inflater never asks for input again, but Unity's class library inflater may ask once more at the very
        /// end of a complete stream (it calls its feeder whenever its input is empty, before it decodes the
        /// end-of-block code it already holds). So the inflater runs once more: asking for input again means it has
        /// not seen the final block. Returns true when the DEFLATE data ended; false with the decoded byte count in
        /// <paramref name="read"/> when the extra run still produced output.
        /// </summary>
        /// <exception cref="InvalidDataException">The DEFLATE data ended before its final block.</exception>
        private bool InflaterFinishedAfterStarving(Memory<byte> buffer, out int read)
        {
            _inflaterStarved = false;
            read = RunInflater(buffer);
            if (read > 0)
            {
                Observe(buffer.Span.Slice(0, read));
                return false;
            }

            if (_inflaterStarved)
                throw new InvalidDataException("DEFLATE payload is truncated.");

            return true;
        }

        private void StartBody()
        {
            _windowStart = _inPos;
            _handEnd = _inPos;
            _inflaterStarved = false;
            _bodyStarted = true;
            _crc32 = uint.MaxValue;
            _memberBytes = 0;
            _adlerA = 1;
            _adlerB = 0;
            // A dispose may run on another thread while a header phase awaited the source. Publish with a full
            // fence, then re-check: Dispose sets _disposed before it swaps _inflater out, so either it disposes
            // this inflater or the check below sees the dispose and takes the inflater back.
            Interlocked.Exchange(
                ref _inflater,
                InflaterFactoryForTesting?.Invoke(_inflaterInput)
                    ?? new DeflateStream(_inflaterInput, CompressionMode.Decompress, leaveOpen: true));
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Exchange(ref _inflater, null)?.Dispose();
                throw new ObjectDisposedException(nameof(InflateLayerStream));
            }

            _phase = Phase.Body;
        }

        private void EndBody()
        {
            Interlocked.Exchange(ref _inflater, null)?.Dispose();
            _handEnd = _inPos;
            if (_format == Format.RawDeflate)
            {
                _rawTrailingBytes = 0;
                _phase = Phase.RawDrain;
                return;
            }

            // The member end lies in the last chunks handed to the inflater (see the class remarks).
            _windowStart = Math.Max(_windowStart, _handEnd - HistoryBytes);
            _phase = Phase.Trailer;
        }
    }
}
