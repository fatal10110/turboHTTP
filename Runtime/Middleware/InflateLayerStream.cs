using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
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
    internal sealed class InflateLayerStream : Stream
    {
        internal const int InputBufferBytes = 8 * 1024;
        internal const int MaxHandBytes = 2 * 1024;
        internal const int HistoryBytes = 2 * MaxHandBytes;
        internal const int MaxGzipHeaderBytes = 128 * 1024;
        internal const int MaxBytesAfterRawEnd = 64 * 1024;

        private const int GzipFixedHeaderBytes = 10;
        private const int GzipTrailerBytes = 8;
        private const int ZlibTrailerBytes = 4;
        private const byte GzipId1 = 0x1F;
        private const byte GzipId2 = 0x8B;
        private const byte DeflateMethod = 8;
        private const int GzipFlagHeaderCrc = 0x02;
        private const int GzipFlagExtra = 0x04;
        private const int GzipFlagName = 0x08;
        private const int GzipFlagComment = 0x10;
        private const int GzipReservedFlags = 0xE0;
        private const int ZlibFlagDictionary = 0x20;
        private const uint AdlerModulus = 65521;
        private const int AdlerBlockBytes = 5552;

        private const int StateReading = 0;
        private const int StateValidated = 1;
        private const int StateFailed = 2;

        private const int NeedsInput = -1;

        private const int InputIdle = 0;
        private const int InputOwnedByRead = 1;
        private const int InputReleased = 2;

        // Slicing-by-8 (#792): eight 256-entry tables in one array. Entry k * 256 + b is the CRC of byte b followed
        // by k zero bytes.
        private const int Crc32TableEntries = 256;
        private const int Crc32SliceBytes = 8;

        private static readonly uint[] Crc32Tables = BuildCrc32Tables();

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

        private enum Phase
        {
            DeflateHeader,
            GzipHeader,
            Body,
            Trailer,
            RawDrain,
            Done
        }

        private enum Format
        {
            Gzip,
            Zlib,
            RawDeflate
        }

        private enum HeaderStep
        {
            Fixed,
            ExtraLength,
            Extra,
            Name,
            Comment,
            HeaderCrc
        }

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

        /// <summary>
        /// Runs the non-body phases on the buffered input. Returns false when more input is needed; once the
        /// source has ended it always decides (moves on, finishes or throws).
        /// </summary>
        private bool TryAdvance()
        {
            switch (_phase)
            {
                case Phase.DeflateHeader:
                    return TryReadDeflateHeader();
                case Phase.GzipHeader:
                    return TryReadGzipHeader();
                case Phase.Trailer:
                    return _format == Format.Gzip ? TryReadGzipTrailer() : TryReadZlibTrailer();
                case Phase.RawDrain:
                    return TryDrainRaw();
                default:
                    throw new InvalidOperationException("Unexpected decoder phase.");
            }
        }

        private bool TryReadDeflateHeader()
        {
            var available = _inEnd - _inPos;
            if (available < 2 && !_sourceEnded)
                return false;

            if (available == 0)
            {
                // #789: the input ended before any byte of the coding: an empty body, as for gzip.
                Finish();
                return true;
            }

            // RFC 1950 section 2.2: CM = 8, CINFO <= 7, (CMF * 256 + FLG) is a multiple of 31. Anything else is
            // taken as raw DEFLATE (RFC 9110 section 8.4.1.2 names zlib; raw DEFLATE is a common server error).
            _format = Format.RawDeflate;
            if (available >= 2)
            {
                int cmf = _in[_inPos];
                int flg = _in[_inPos + 1];
                if ((cmf & 0x0F) == DeflateMethod && (cmf >> 4) <= 7 && ((cmf << 8) | flg) % 31 == 0)
                {
                    // RFC 1950 section 2.3: a decoder without the preset dictionary must report an error.
                    if ((flg & ZlibFlagDictionary) != 0)
                        throw new InvalidDataException("zlib streams with a preset dictionary are not supported.");

                    _format = Format.Zlib;
                    _inPos += 2;
                }
            }

            StartBody();
            return true;
        }

        private bool TryReadGzipHeader()
        {
            // RFC 1952 section 2.3: ID1 ID2 CM FLG MTIME(4) XFL OS, then FEXTRA, FNAME, FCOMMENT, FHCRC when flagged.
            while (true)
            {
                var available = _inEnd - _inPos;
                switch (_headerStep)
                {
                    case HeaderStep.Fixed:
                        if (available == 0 && _sourceEnded && !_bodyStarted)
                        {
                            // #789: the input ended before the first header byte (an empty body of unknown
                            // length, sent with Content-Encoding: gzip): an empty body, not a truncated member.
                            // A later member starts only after its ID1 ID2 were seen, so this is the first one.
                            Finish();
                            return true;
                        }

                        if (available < GzipFixedHeaderBytes)
                            return NeedHeaderBytes();
                        if (_in[_inPos] != GzipId1 || _in[_inPos + 1] != GzipId2)
                            throw new InvalidDataException("The GZIP header is invalid.");
                        if (_in[_inPos + 2] != DeflateMethod)
                            throw new InvalidDataException("The GZIP compression method is not supported.");

                        _headerFlags = _in[_inPos + 3];
                        if ((_headerFlags & GzipReservedFlags) != 0)
                            throw new InvalidDataException("The GZIP header sets reserved flags.");

                        ConsumeHeader(GzipFixedHeaderBytes);
                        _headerStep = HeaderStep.ExtraLength;
                        break;
                    case HeaderStep.ExtraLength:
                        if ((_headerFlags & GzipFlagExtra) == 0)
                        {
                            _headerStep = HeaderStep.Name;
                            break;
                        }

                        if (available < 2)
                            return NeedHeaderBytes();

                        _headerSkip = _in[_inPos] | (_in[_inPos + 1] << 8);
                        ConsumeHeader(2);
                        _headerStep = HeaderStep.Extra;
                        break;
                    case HeaderStep.Extra:
                        if (_headerSkip == 0)
                        {
                            _headerStep = HeaderStep.Name;
                            break;
                        }

                        if (available == 0)
                            return NeedHeaderBytes();

                        var skip = Math.Min(available, _headerSkip);
                        ConsumeHeader(skip);
                        _headerSkip -= skip;
                        break;
                    case HeaderStep.Name:
                    case HeaderStep.Comment:
                        var flag = _headerStep == HeaderStep.Name ? GzipFlagName : GzipFlagComment;
                        if ((_headerFlags & flag) != 0)
                        {
                            if (available == 0)
                                return NeedHeaderBytes();

                            // Zero-terminated field: skip through the terminator.
                            var terminator = _in.AsSpan(_inPos, available).IndexOf((byte)0);
                            if (terminator < 0)
                            {
                                ConsumeHeader(available);
                                break;
                            }

                            ConsumeHeader(terminator + 1);
                        }

                        _headerStep = _headerStep == HeaderStep.Name ? HeaderStep.Comment : HeaderStep.HeaderCrc;
                        break;
                    case HeaderStep.HeaderCrc:
                        if ((_headerFlags & GzipFlagHeaderCrc) != 0)
                        {
                            // RFC 1952 section 2.3.1.2: a decoder may skip the header CRC16 without checking it.
                            if (available < 2)
                                return NeedHeaderBytes();

                            ConsumeHeader(2);
                        }

                        StartBody();
                        return true;
                }
            }
        }

        private bool NeedHeaderBytes()
        {
            if (_sourceEnded)
                throw new InvalidDataException("GZIP payload is truncated.");

            return false;
        }

        private void ConsumeHeader(int count)
        {
            _inPos += count;
            _headerBytes += count;
            if (_headerBytes > MaxGzipHeaderBytes)
                throw new InvalidDataException($"The GZIP header exceeds {MaxGzipHeaderBytes} bytes.");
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

        private bool TryReadGzipTrailer()
        {
            // Every candidate needs its 8 trailer bytes plus 2 more to tell end of input from the next member.
            var needed = _handEnd - _windowStart + GzipTrailerBytes + 2;
            if (_inEnd - _windowStart < needed && !_sourceEnded)
                return false;

            var expectedCrc32 = _crc32 ^ uint.MaxValue;
            var expectedSize = unchecked((uint)_memberBytes);
            var trailingCandidate = -1;
            for (var position = _windowStart; position <= _handEnd; position++)
            {
                if (_inEnd - position < GzipTrailerBytes)
                    break;

                if (ReadUInt32LittleEndian(position) != expectedCrc32 ||
                    ReadUInt32LittleEndian(position + 4) != expectedSize)
                {
                    continue;
                }

                var next = position + GzipTrailerBytes;
                var after = _inEnd - next;
                if (after == 0 && _sourceEnded)
                {
                    _inPos = next;
                    Finish();
                    return true;
                }

                if (after >= 2 && _in[next] == GzipId1 && _in[next + 1] == GzipId2)
                {
                    // RFC 1952 section 2.2: another member follows.
                    _inPos = next;
                    _headerStep = HeaderStep.Fixed;
                    _headerBytes = 0;
                    _phase = Phase.GzipHeader;
                    return true;
                }

                if (trailingCandidate < 0 && (after >= 2 || (after > 0 && _sourceEnded)))
                    trailingCandidate = position;
            }

            if (_sourceIsWire && trailingCandidate >= 0)
            {
                // #789: bytes after the last member of the coding on the wire that do not start another member are
                // skipped up to MaxBytesAfterRawEnd, like after raw DEFLATE; the CRC32 and ISIZE matched. Only when
                // no candidate is followed by end of input or a next member: an empty member's all-zero trailer
                // also matches one byte early (the last DEFLATE byte is zero). An inner layer reads the output of
                // the layer below, which has no such padding, so it still accepts only end of input there.
                _inPos = trailingCandidate + GzipTrailerBytes;
                _rawTrailingBytes = 0;
                _phase = Phase.RawDrain;
                return true;
            }

            throw new InvalidDataException(
                _inflaterStarved || _inEnd - _windowStart < GzipTrailerBytes
                    ? "GZIP payload is truncated."
                    : "GZIP trailer validation failed.");
        }

        private bool TryReadZlibTrailer()
        {
            // A zlib stream is one stream: the Adler-32 trailer must be the last 4 bytes of the input.
            var needed = _handEnd - _windowStart + ZlibTrailerBytes + 1;
            if (_inEnd - _windowStart < needed && !_sourceEnded)
                return false;

            var position = _inEnd - ZlibTrailerBytes;
            if (!_sourceEnded || position > _handEnd)
                throw new InvalidDataException("Unexpected data after the end of the compressed payload.");
            if (_inflaterStarved || position < _windowStart)
                throw new InvalidDataException("zlib payload is truncated.");

            var expected = (_adlerB << 16) | _adlerA;
            var actual = (uint)((_in[position] << 24) | (_in[position + 1] << 16) | (_in[position + 2] << 8) |
                                _in[position + 3]);
            if (actual != expected)
                throw new InvalidDataException("zlib Adler-32 validation failed.");

            _inPos = _inEnd;
            Finish();
            return true;
        }

        private bool TryDrainRaw()
        {
            // Raw DEFLATE has no trailer; skip a bounded amount of trailing input so a layer below still ends.
            _rawTrailingBytes += _inEnd - _inPos;
            _inPos = _inEnd;
            if (_rawTrailingBytes > MaxBytesAfterRawEnd)
                throw new InvalidDataException("Unexpected data after the end of the compressed payload.");
            if (!_sourceEnded)
                return false;

            Finish();
            return true;
        }

        private void Finish()
        {
            _phase = Phase.Done;
            Volatile.Write(ref _state, StateValidated);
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

        private int ReadForInflater(Span<byte> destination)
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

        private void Observe(ReadOnlySpan<byte> decoded)
        {
            if (_format == Format.Gzip)
            {
                _crc32 = UpdateCrc32(_crc32, decoded);
                _memberBytes += decoded.Length;
            }
            else if (_format == Format.Zlib)
            {
                UpdateAdler32(decoded);
            }
        }

        private void UpdateAdler32(ReadOnlySpan<byte> data)
        {
            // RFC 1950 section 8.2; reduce every 5552 bytes so the sums cannot overflow 32 bits.
            uint a = _adlerA;
            uint b = _adlerB;
            while (!data.IsEmpty)
            {
                var count = Math.Min(data.Length, AdlerBlockBytes);
                for (var i = 0; i < count; i++)
                {
                    a += data[i];
                    b += a;
                }

                a %= AdlerModulus;
                b %= AdlerModulus;
                data = data.Slice(count);
            }

            _adlerA = a;
            _adlerB = b;
        }

        private uint ReadUInt32LittleEndian(int offset)
        {
            return (uint)(_in[offset] | (_in[offset + 1] << 8) | (_in[offset + 2] << 16) | (_in[offset + 3] << 24));
        }

        /// <summary>
        /// Advances the CRC-32 of RFC 1952 section 8 over <paramref name="data"/>. <paramref name="crc32"/> is the
        /// running value before the final inversion (all ones at the start); the data may be split anywhere.
        /// </summary>
        internal static uint UpdateCrc32(uint crc32, ReadOnlySpan<byte> data)
        {
            var tables = Crc32Tables;
            var crc = crc32;
            var i = 0;
            for (; i <= data.Length - Crc32SliceBytes; i += Crc32SliceBytes)
            {
                // The running value only reaches the first four bytes. Bytes are combined by shifts, so the result
                // depends on neither the byte order nor the alignment of the platform.
                crc ^= (uint)(data[i] | (data[i + 1] << 8) | (data[i + 2] << 16) | (data[i + 3] << 24));
                crc = tables[(7 * Crc32TableEntries) + (int)(crc & 0xFF)]
                    ^ tables[(6 * Crc32TableEntries) + (int)((crc >> 8) & 0xFF)]
                    ^ tables[(5 * Crc32TableEntries) + (int)((crc >> 16) & 0xFF)]
                    ^ tables[(4 * Crc32TableEntries) + (int)(crc >> 24)]
                    ^ tables[(3 * Crc32TableEntries) + data[i + 4]]
                    ^ tables[(2 * Crc32TableEntries) + data[i + 5]]
                    ^ tables[Crc32TableEntries + data[i + 6]]
                    ^ tables[data[i + 7]];
            }

            for (; i < data.Length; i++)
                crc = tables[(int)((crc ^ data[i]) & 0xFF)] ^ (crc >> 8);

            return crc;
        }

        private static uint[] BuildCrc32Tables()
        {
            var tables = new uint[Crc32SliceBytes * Crc32TableEntries];
            for (uint i = 0; i < Crc32TableEntries; i++)
            {
                var value = i;
                for (var bit = 0; bit < 8; bit++)
                {
                    value = (value & 1) != 0
                        ? 0xEDB88320u ^ (value >> 1)
                        : value >> 1;
                }

                tables[(int)i] = value;
            }

            for (var i = Crc32TableEntries; i < tables.Length; i++)
            {
                var previous = tables[i - Crc32TableEntries];
                tables[i] = tables[(int)(previous & 0xFF)] ^ (previous >> 8);
            }

            return tables;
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

        /// <summary>The read-only stream the inflater pulls compressed bytes from; it reads the owning layer.</summary>
        private sealed class InflaterInput : Stream
        {
            private readonly InflateLayerStream _owner;

            internal InflaterInput(InflateLayerStream owner)
            {
                _owner = owner;
            }

            public override bool CanRead => true;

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
                return _owner.ReadForInflater(new Span<byte>(buffer, offset, count));
            }

            public override int Read(Span<byte> buffer)
            {
                return _owner.ReadForInflater(buffer);
            }

            // The feeder never waits, so the async overloads complete synchronously (no thread pool hop).
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(_owner.ReadForInflater(new Span<byte>(buffer, offset, count)));
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new ValueTask<int>(_owner.ReadForInflater(buffer.Span));
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
