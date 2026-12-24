using System;
using System.IO;
using System.IO.Compression;

namespace TurboHTTP.Testing
{
    /// <summary>
    /// Decodes one complete <c>gzip</c> (RFC 1952) or <c>deflate</c> body held in memory and throws
    /// <see cref="IncompleteCodingException"/> when it is cut or fails its checksum. The platform streams do not
    /// always tell: <see cref="GZipStream"/> can report a cut member as a clean end, and <see cref="DeflateStream"/>
    /// knows no trailer. <c>deflate</c> is the zlib format (RFC 1950) or, without its header, raw DEFLATE (RFC 1951),
    /// which has no checksum: there only the final block tells that the data is complete.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="DeflateStream"/> does not say how much input it used. It asks for more only when it has used what it
    /// was given (Unity's asks once more at the very end), and gets at most <see cref="MaxHandBytes"/> at a time, so
    /// the DEFLATE data ends within the last two portions, and the trailer is searched there by its known value.
    /// </para>
    /// <para>
    /// Bytes after a complete coding are ignored, as the platform streams do, unless they begin another gzip member:
    /// that one must be complete too. An empty input is an empty body. The trailer of an empty gzip member is all
    /// zeros, like the byte before it may be, so its last byte can be missing unnoticed; no decoded byte is.
    /// </para>
    /// <para>Not thread-safe: one reader, which also disposes it.</para>
    /// </remarks>
    internal sealed class CheckedInflateStream : Stream
    {
        private const int MaxHandBytes = 2 * 1024;
        private const int GzipFixedHeaderBytes = 10;
        private const int GzipTrailerBytes = 8;
        private const int ZlibTrailerBytes = 4;
        private const byte GzipId1 = 0x1F;
        private const byte GzipId2 = 0x8B;
        private const uint AdlerModulus = 65521;
        private const int AdlerBlockBytes = 5552;

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private readonly ArraySegment<byte> _body;
        private readonly InflaterInput _input;
        private readonly bool _gzip;
        private readonly bool _zlib;

        private DeflateStream _inflater;
        private int _dataStart;
        private bool _askedAgain;
        private bool _ended;

        private uint _crc32;
        private uint _size;
        private uint _adlerA;
        private uint _adlerB;

        internal CheckedInflateStream(ArraySegment<byte> body, bool gzip)
        {
            _body = body;
            _gzip = gzip;
            _zlib = !gzip && RecordReplayTransport.HasZlibHeader(body);
            _input = new InflaterInput(body);
            _ended = body.Count == 0;
        }

        private ReadOnlySpan<byte> Body => _body;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <summary>Returns 0 only after a complete body whose checksums match.</summary>
        public override int Read(byte[] buffer, int offset, int count)
        {
            while (!_ended)
            {
                if (_inflater == null)
                    StartInflater();

                var read = _inflater.Read(buffer, offset, count);
                if (read > 0)
                {
                    Observe(new ReadOnlySpan<byte>(buffer, offset, read));
                    _askedAgain = false;
                    return read;
                }

                if (_input.Starved)
                {
                    // A trailer follows gzip and zlib data, so only cut data uses up the input. Raw DEFLATE may end
                    // with it, and Unity's inflater then asks once too often: it is cut only if it asks again.
                    if (_gzip || _zlib || _askedAgain)
                        throw Cut();

                    _input.Starved = false;
                    _askedAgain = true;
                    continue;
                }

                EndInflater();
            }

            return 0;
        }

        private void StartInflater()
        {
            if (_gzip)
            {
                _dataStart = SkipGzipHeader((int)_input.Position);
            }
            else if (_zlib)
            {
                // RFC 1950 section 2.3: FDICT names a dictionary this decoder does not have.
                if ((Body[1] & 0x20) != 0)
                    throw new IncompleteCodingException("it needs a preset dictionary.");
                _dataStart = 2;
            }

            _input.Position = _dataStart;
            _crc32 = uint.MaxValue;
            _size = 0;
            _adlerA = 1;
            _adlerB = 0;
            _inflater = new DeflateStream(_input, CompressionMode.Decompress, leaveOpen: true);
        }

        // RFC 1952 section 2.3. Returns where the DEFLATE data starts.
        private int SkipGzipHeader(int start)
        {
            var body = Body;
            if (body.Length - start < GzipFixedHeaderBytes)
                throw Cut();
            var flags = body[start + 3];
            if (body[start] != GzipId1 || body[start + 1] != GzipId2 || body[start + 2] != 8 || (flags & 0xE0) != 0)
                throw new IncompleteCodingException("a gzip member header is invalid.");

            var position = start + GzipFixedHeaderBytes;
            if ((flags & 0x04) != 0) // FEXTRA
            {
                if (body.Length - position < 2)
                    throw Cut();
                position += 2 + (body[position] | (body[position + 1] << 8));
                if (position > body.Length)
                    throw Cut();
            }

            if ((flags & 0x08) != 0) // FNAME
                position = SkipZeroTerminated(position);
            if ((flags & 0x10) != 0) // FCOMMENT
                position = SkipZeroTerminated(position);
            if ((flags & 0x02) != 0) // FHCRC
            {
                if (body.Length - position < 2)
                    throw Cut();
                var crc16 = ~UpdateCrc32(uint.MaxValue, body.Slice(start, position - start)) & 0xFFFF;
                if ((body[position] | (body[position + 1] << 8)) != crc16)
                    throw ChecksumMismatch();
                position += 2;
            }

            return position;
        }

        private int SkipZeroTerminated(int position)
        {
            var length = Body.Slice(position).IndexOf((byte)0);
            if (length < 0)
                throw Cut();
            return position + length + 1;
        }

        // The DEFLATE data is complete: checks the trailer, and finds out whether another gzip member follows.
        private void EndInflater()
        {
            _inflater.Dispose();
            _inflater = null;
            _ended = true;
            if (!_gzip && !_zlib)
                return;

            var handed = (int)_input.Position;
            var searchStart = Math.Max(_dataStart, handed - (2 * MaxHandBytes));
            if (_gzip)
                CheckGzipTrailer(searchStart, handed);
            else
                CheckZlibTrailer(searchStart, handed);
        }

        private void CheckGzipTrailer(int searchStart, int searchEnd)
        {
            var body = Body;
            var last = Math.Min(searchEnd, body.Length - GzipTrailerBytes);
            var otherBytesFollow = false;
            for (var position = searchStart; position <= last; position++)
            {
                if (ReadUInt32LittleEndian(body, position) != ~_crc32 ||
                    ReadUInt32LittleEndian(body, position + 4) != _size)
                {
                    continue;
                }

                var next = body.Slice(position + GzipTrailerBytes);
                if (next.IsEmpty)
                    return;

                // RFC 1952 section 2.2: the next member. One whose second byte is missing is cut.
                if (next[0] == GzipId1 && (next.Length == 1 || next[1] == GzipId2))
                {
                    _input.Position = position + GzipTrailerBytes;
                    _ended = false;
                    return;
                }

                // Not yet decided: an empty member matches one byte early (see the class remarks).
                otherBytesFollow = true;
            }

            if (!otherBytesFollow)
                throw ChecksumMismatch();
        }

        private void CheckZlibTrailer(int searchStart, int searchEnd)
        {
            var body = Body;
            var adler32 = (_adlerB << 16) | _adlerA;
            var last = Math.Min(searchEnd, body.Length - ZlibTrailerBytes);
            for (var position = searchStart; position <= last; position++)
            {
                if ((uint)((body[position] << 24) | (body[position + 1] << 16) |
                           (body[position + 2] << 8) | body[position + 3]) == adler32)
                {
                    return;
                }
            }

            throw ChecksumMismatch();
        }

        private void Observe(ReadOnlySpan<byte> decoded)
        {
            if (_gzip)
            {
                _crc32 = UpdateCrc32(_crc32, decoded);
                _size = unchecked(_size + (uint)decoded.Length);
            }
            else if (_zlib)
            {
                UpdateAdler32(decoded);
            }
        }

        // RFC 1950 section 8.2; reduced every 5552 bytes, so the sums stay within 32 bits.
        private void UpdateAdler32(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                var count = Math.Min(data.Length, AdlerBlockBytes);
                for (var i = 0; i < count; i++)
                {
                    _adlerA += data[i];
                    _adlerB += _adlerA;
                }

                _adlerA %= AdlerModulus;
                _adlerB %= AdlerModulus;
                data = data.Slice(count);
            }
        }

        // RFC 1952 section 8, without the inversions before the first and after the last byte.
        private static uint UpdateCrc32(uint crc32, ReadOnlySpan<byte> data)
        {
            var table = Crc32Table;
            for (var i = 0; i < data.Length; i++)
                crc32 = table[(int)((crc32 ^ data[i]) & 0xFF)] ^ (crc32 >> 8);
            return crc32;
        }

        private static uint[] BuildCrc32Table()
        {
            var table = new uint[256];
            for (var i = 0; i < table.Length; i++)
            {
                var value = (uint)i;
                for (var bit = 0; bit < 8; bit++)
                    value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
                table[i] = value;
            }

            return table;
        }

        private static uint ReadUInt32LittleEndian(ReadOnlySpan<byte> data, int offset)
        {
            return (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
        }

        private static IncompleteCodingException Cut() => new IncompleteCodingException("it ends early.");

        private static IncompleteCodingException ChecksumMismatch()
        {
            return new IncompleteCodingException("its checksum is cut or does not match.");
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inflater?.Dispose();
                _inflater = null;
                _ended = true;
                _input.Dispose();
            }

            base.Dispose(disposing);
        }

        // The body in portions of MaxHandBytes. Position is the end of the last one. A class derived from MemoryStream
        // serves span reads through this override too.
        private sealed class InflaterInput : MemoryStream
        {
            internal InflaterInput(ArraySegment<byte> body)
                : base(body.Array, body.Offset, body.Count, writable: false)
            {
            }

            // The inflater asked for input after the last byte.
            internal bool Starved { get; set; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = base.Read(buffer, offset, Math.Min(count, MaxHandBytes));
                if (read == 0)
                    Starved = true;
                return read;
            }
        }
    }

    /// <summary>A content-coded body is cut or damaged. The message quotes none of its bytes.</summary>
    internal sealed class IncompleteCodingException : IOException
    {
        internal IncompleteCodingException(string message)
            : base(message)
        {
        }
    }
}
