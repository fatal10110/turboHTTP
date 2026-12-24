using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    /// <summary>
    /// Decodes one <c>gzip</c> or <c>deflate</c> content-coding layer (RFC 9110 section 8.4.1) on top of the
    /// platform's raw DEFLATE inflater (<see cref="DeflateStream"/>, the only inflater .NET Standard 2.1 has):
    /// <list type="bullet">
    /// <item><c>gzip</c> (RFC 1952): parses every member header itself, inflates the member's DEFLATE data and
    /// checks the member's CRC32 + ISIZE trailer. A body of several members (section 2.2) decodes member by
    /// member, the same on Mono and .NET (whose <see cref="GZipStream"/> differ on multi-member input).</item>
    /// <item><c>deflate</c>: the zlib format (RFC 1950) when the first two bytes are a valid zlib header, with the
    /// Adler-32 trailer checked; otherwise raw DEFLATE (RFC 1951), which some servers send and browsers accept.</item>
    /// </list>
    /// The layer reads its input to the end: after the zlib trailer only end of input is accepted; after raw
    /// DEFLATE, and after the last gzip member of the layer that reads the wire bytes (#789), at most
    /// <see cref="MaxBytesAfterRawEnd"/> bytes are skipped. After the last gzip member of an inner layer only end
    /// of input is accepted, so a decoder stacked on another layer always drives the layer below to its own end
    /// and checks. Input that ends before the first byte of a gzip header or of deflate data is an empty body
    /// (#789). A truncated or corrupt body, raw DEFLATE that ends before its final block included (#790), fails
    /// with <see cref="InvalidDataException"/> instead of reading as a clean end of stream; disposing before the
    /// end skips the checks by design (early dispose is not a completed body).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Finding a member end: <see cref="DeflateStream"/> does not report how much input it consumed, and the
    /// bytes after the DEFLATE data (trailer, next member) may already sit in its input buffer. The inflater pulls
    /// input only once it has consumed what it was given, so its data ends inside the last chunks it pulled. The
    /// input is therefore handed out in chunks of at most <see cref="MaxHandBytes"/>, the last
    /// <see cref="HistoryBytes"/> handed bytes (at least two chunks) stay in <see cref="_in"/>, and at the member
    /// end the trailer is the first position in that window whose 8 bytes equal the computed CRC32 and ISIZE and
    /// are followed by end of input or the next member's ID1 ID2. A trailer that does not match fails the body.
    /// </para>
    /// <para>
    /// Threading: one reader at a time (the response body source contract), so the parse and buffer fields need
    /// no synchronization; async continuations order the accesses. <see cref="_state"/>,
    /// <see cref="_disposed"/> and <see cref="_inflater"/> are read with <see cref="Volatile"/> or swapped with
    /// <see cref="Interlocked"/> because an abort may dispose the stream from another thread; every read step
    /// re-checks <see cref="_disposed"/>, and an inflater created after a racing dispose is disposed at once.
    /// </para>
    /// <para>
    /// Input buffer (#775): <see cref="_in"/> is pooled, rented by the first source read, sized from the compressed
    /// length when that is known and small, and grown to <see cref="InputBufferBytes"/> when the input needs more.
    /// <see cref="_inputOwner"/> gives it one owner: a running read owns it until the read unwinds, so a dispose
    /// that races the read leaves the release to it. It is released once, at the first of: the body ended, the body
    /// failed, the layer was disposed. If any source read threw (cancelled, aborted or failed), the array goes to
    /// the GC instead of the pool: a source that gave up a read may still write into it.
    /// </para>
    /// <para>
    /// Input feeding (#788, #791): the inflater never reads the source. Its feeder (<see cref="InflaterInput"/>)
    /// hands out bytes already in <see cref="_in"/> and returns 0 when none are buffered; the layer's own read then
    /// refills <see cref="_in"/> (awaiting the source on the async path) and runs the inflater again. Unity's class
    /// library inflater loops natively until its output buffer is full or the feeder returns 0, so a feeder that
    /// read the source would hold every read until the destination filled and park a thread in a synchronous wait
    /// for each pending network read. The inflater only runs over buffered input, so its synchronous
    /// <see cref="Stream.Read(byte[], int, int)"/> is CPU work on both paths.
    /// </para>
    /// <para>
    /// Output (#778): the inflater decodes straight into the caller's array. A <see cref="DeflateStream"/> without a
    /// span override (Mono's class library) serves <see cref="Stream.Read(Span{byte})"/> from a rented array and
    /// copies, so this layer has no span override either: its callers pass arrays, or memory backed by one.
    /// </para>
    /// </remarks>
    internal sealed partial class InflateLayerStream : Stream
    {
        internal const int InputBufferBytes = 8 * 1024;
        internal const int MaxHandBytes = 2 * 1024;
        internal const int HistoryBytes = 2 * MaxHandBytes;
        internal const int MaxGzipHeaderBytes = 128 * 1024;
        internal const int MaxBytesAfterRawEnd = 64 * 1024;

        private const int StateReading = 0;
        private const int StateValidated = 1;
        private const int StateFailed = 2;

        private const int NeedsInput = -1;

        private const int InputIdle = 0;
        private const int InputOwnedByRead = 1;
        private const int InputReleased = 2;

        private readonly Stream _source;
        private readonly bool _leaveOpen;
        private readonly bool _gzip;
        private readonly InflaterInput _inflaterInput;
        private readonly DecompressionBudget _budget;
        private readonly bool _sourceIsWire;
        private readonly int _initialInputBytes;

        // Pooled input buffer (class remarks); empty before the first source read and after the release.
        private byte[] _in = Array.Empty<byte>();
        private int _inputOwner;

        // Source reads that started and did not return: nonzero after one threw, and then never zero again.
        private int _unreturnedSourceReads;

        // _in holds [0, _inEnd); bytes before _inPos were consumed (header) or handed to the inflater.
        private int _inPos;
        private int _inEnd;
        private bool _sourceEnded;

        private Phase _phase;
        private Format _format;
        private HeaderStep _headerStep;
        private int _headerFlags;
        private int _headerSkip;
        private int _headerBytes;

        private DeflateStream _inflater;

        /// <summary>
        /// Test seam (#778): creates the inflater over the feeder, to observe the reads it gets. Null uses
        /// <see cref="DeflateStream"/>. Set before the first read.
        /// </summary>
        internal Func<Stream, DeflateStream> InflaterFactoryForTesting;

        private bool _inflaterStarved;

        // Set once the first member's (or the deflate data's) inflater was created; before that, input that ends
        // without a single byte is an empty body (#789).
        private bool _bodyStarted;

        // Set by the feeder when the inflater asked for input while _in was empty and the source has more.
        private bool _inflaterNeedsInput;

        // Trailer search window: [_windowStart, _handEnd] in _in, the candidate positions of the member end.
        private int _windowStart;
        private int _handEnd;
        private long _rawTrailingBytes;

        private uint _crc32;
        private long _memberBytes;
        private uint _adlerA;
        private uint _adlerB;

        private int _state;
        private int _disposed;

        /// <param name="source">The layer input (wire bytes or the decoder below).</param>
        /// <param name="leaveOpen">True when the caller owns <paramref name="source"/>.</param>
        /// <param name="gzip">True for the <c>gzip</c> coding, false for <c>deflate</c>.</param>
        /// <param name="budget">
        /// Work bounds and cancellation of the decode chain (#774); every source read is charged to it. Null for
        /// an unbounded standalone layer.
        /// </param>
        /// <param name="sourceIsWire">
        /// True when <paramref name="source"/> carries the compressed wire bytes (charged as compressed input), false
        /// when it is the layer below (charged as intermediate output). Only the wire layer skips a bounded number of
        /// bytes after its last gzip member (#789); an inner layer accepts only end of input there.
        /// </param>
        /// <param name="sourceLength">
        /// Number of bytes <paramref name="source"/> is expected to deliver, when known. It only sizes the first input
        /// buffer: a source that delivers more or fewer bytes decodes the same.
        /// </param>
        internal InflateLayerStream(
            Stream source,
            bool leaveOpen,
            bool gzip,
            DecompressionBudget budget = null,
            bool sourceIsWire = false,
            long? sourceLength = null)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _leaveOpen = leaveOpen;
            _gzip = gzip;
            _budget = budget;
            _sourceIsWire = sourceIsWire;
            // One byte more than the whole input, so the read that finds the end of the source has room too.
            _initialInputBytes = sourceLength >= 0 && sourceLength < InputBufferBytes
                ? (int)sourceLength.Value + 1
                : InputBufferBytes;
            _inflaterInput = new InflaterInput(this);
            _phase = gzip ? Phase.GzipHeader : Phase.DeflateHeader;
            _format = gzip ? Format.Gzip : Format.RawDeflate;
        }

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return ReadCore(new Memory<byte>(buffer, offset, count));
        }

        private int ReadCore(Memory<byte> buffer)
        {
            if (buffer.IsEmpty || !CheckReadable())
                return 0;

            EnterRead();
            try
            {
                while (true)
                {
                    ThrowIfDisposed();
                    if (_phase == Phase.Body)
                    {
                        var read = InflateBuffered(buffer);
                        if (read > 0)
                            return read;

                        if (read == NeedsInput)
                        {
                            BeforeSourceRead(CancellationToken.None);
                            var fillStart = PrepareInflaterFill();
                            FillFromSource(_source.Read(_in, fillStart, _in.Length - fillStart));
                        }

                        continue;
                    }

                    if (_phase == Phase.Done)
                        return 0;

                    if (!TryAdvance())
                    {
                        BeforeSourceRead(CancellationToken.None);
                        var start = PrepareFill();
                        FillFromSource(_source.Read(_in, start, _in.Length - start));
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException)
            {
                Volatile.Write(ref _state, StateFailed);
                throw;
            }
            finally
            {
                ExitRead();
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty || !CheckReadable())
                return new ValueTask<int>(0);

            return ReadCoreAsync(buffer, cancellationToken);
        }

        private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            EnterRead();
            try
            {
                while (true)
                {
                    ThrowIfDisposed();
                    if (_phase == Phase.Body)
                    {
                        var read = InflateBuffered(buffer);
                        if (read > 0)
                            return read;

                        if (read == NeedsInput)
                        {
                            // The only wait of the body phase: the network read is awaited, never blocked on (#788).
                            BeforeSourceRead(cancellationToken);
                            var fillStart = PrepareInflaterFill();
                            FillFromSource(
                                await _source.ReadAsync(_in.AsMemory(fillStart, _in.Length - fillStart), cancellationToken)
                                    .ConfigureAwait(false));
                        }

                        continue;
                    }

                    if (_phase == Phase.Done)
                        return 0;

                    if (!TryAdvance())
                    {
                        BeforeSourceRead(cancellationToken);
                        var start = PrepareFill();
                        FillFromSource(
                            await _source.ReadAsync(_in.AsMemory(start, _in.Length - start), cancellationToken)
                                .ConfigureAwait(false));
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException)
            {
                Volatile.Write(ref _state, StateFailed);
                throw;
            }
            finally
            {
                ExitRead();
            }
        }

        private void EnterRead()
        {
            if (Interlocked.CompareExchange(ref _inputOwner, InputOwnedByRead, InputIdle) == InputIdle)
                return;

            ThrowIfDisposed();
            throw new InvalidOperationException("Another read of this decoder is already in progress.");
        }

        private void ExitRead()
        {
            // Full fence before the checks: a racing Dispose sets _disposed before it looks at the owner, so either
            // it finds the buffer idle and releases it, or this read sees the dispose.
            Interlocked.Exchange(ref _inputOwner, InputIdle);
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _state) != StateReading)
                ReleaseInputIfIdle();
        }

        private void ReleaseInputIfIdle()
        {
            if (Interlocked.CompareExchange(ref _inputOwner, InputReleased, InputIdle) != InputIdle)
                return;

            ReplaceInput(Array.Empty<byte>());
        }

        /// <summary>Gives up the current input buffer, once: only its owner (a read, or the release) calls this.</summary>
        private void ReplaceInput(byte[] replacement)
        {
            var previous = _in;
            _in = replacement;
            if (_unreturnedSourceReads == 0)
                ByteArrayPool.Return(previous);
            else
                ByteArrayPool.Abandon(previous);
        }

        private bool CheckReadable()
        {
            ThrowIfDisposed();

            var state = Volatile.Read(ref _state);
            if (state == StateFailed)
                throw new InvalidDataException("The compressed payload failed validation.");

            return state == StateReading;
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(InflateLayerStream));
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    Interlocked.Exchange(ref _inflater, null)?.Dispose();
                }
                finally
                {
                    ReleaseInputIfIdle();
                    if (!_leaveOpen)
                        _source.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}
