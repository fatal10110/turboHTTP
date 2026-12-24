using System;
using System.IO;
using System.Threading;

namespace TurboHTTP.Middleware
{
    internal sealed partial class InflateLayerStream
    {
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
    }
}
