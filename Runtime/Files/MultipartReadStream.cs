using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Files
{
    /// <summary>
    /// Read-only, forward-only stream over the segments of a <see cref="MultipartContent"/>, or over the one
    /// file of a <see cref="FileRequestBody"/>. One file is open at a time, from the first read of its content
    /// (or <see cref="OpenCurrentFile"/>) until its last byte is checked.
    /// <para>It never yields a body of another length than the one declared: a file that is longer or
    /// shorter than when the length was computed fails the read. The check at the end of a file runs before
    /// its last bytes are returned. A transport stops reading at the declared length, so a check after the
    /// last byte would never run.</para>
    /// </summary>
    internal sealed class MultipartReadStream : Stream
    {
        private const int FileBufferSize = 32768;

        private readonly MultipartSegment[] _segments;
        private readonly byte[] _delimiter;
        private readonly bool _asynchronous;
        private readonly int _fileBufferSize;
        private readonly byte[] _probe = new byte[1];

        // Owned by the single reader. Only _file and _disposed are shared with a Dispose on another thread.
        private int _index;
        private long _offset;
        private MultipartDelimiterScanner _scanner;
        private bool _incompleteRead;

        private FileStream _file;
        private int _disposed;

        internal MultipartReadStream(
            MultipartSegment[] segments,
            byte[] delimiter,
            bool asynchronous,
            int fileBufferSize = FileBufferSize)
        {
            _segments = segments;
            _delimiter = delimiter;
            _asynchronous = asynchronous;
            _fileBufferSize = fileBufferSize;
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

        public override int Read(byte[] buffer, int offset, int count) => Read(new Span<byte>(buffer, offset, count));

        public override int Read(Span<byte> destination)
        {
            BeginRead();
            var read = destination.IsEmpty ? 0 : ReadMemorySegments(destination);
            while (read == 0 && !destination.IsEmpty && _index < _segments.Length)
            {
                var file = OpenCurrentFile();
                var remaining = _segments[_index].Length - _offset;
                if (remaining > 0)
                {
                    read = file.Read(destination.Slice(0, (int)Math.Min(remaining, destination.Length)));
                    AcceptFileBytes(destination.Slice(0, read));
                }

                if (read == remaining)
                {
                    EndFile(file.Read(_probe, 0, 1));
                    read += ReadMemorySegments(destination.Slice(read));
                }
            }

            _incompleteRead = false;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> destination,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BeginRead();
            var read = destination.IsEmpty ? 0 : ReadMemorySegments(destination.Span);
            while (read == 0 && !destination.IsEmpty && _index < _segments.Length)
            {
                var file = OpenCurrentFile();
                var remaining = _segments[_index].Length - _offset;
                if (remaining > 0)
                {
                    read = await file.ReadAsync(
                            destination.Slice(0, (int)Math.Min(remaining, destination.Length)),
                            cancellationToken)
                        .ConfigureAwait(false);
                    AcceptFileBytes(destination.Span.Slice(0, read));
                }

                if (read == remaining)
                {
                    EndFile(await file.ReadAsync(new Memory<byte>(_probe), cancellationToken).ConfigureAwait(false));
                    read += ReadMemorySegments(destination.Span.Slice(read));
                }
            }

            _incompleteRead = false;
            return read;
        }

        // A read that failed or was cancelled leaves the position unknown, so the stream never continues
        // after one: it could skip or repeat bytes, or pass a size check it already failed.
        private void BeginRead()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(MultipartReadStream));
            if (_incompleteRead)
                throw new InvalidOperationException("A previous read of the body did not complete.");

            _incompleteRead = true;
        }

        // Copies in-memory segments up to the next file, the end of the body or a full destination.
        private int ReadMemorySegments(Span<byte> destination)
        {
            var copied = 0;
            while (copied < destination.Length && _index < _segments.Length && _segments[_index].Data != null)
            {
                var data = _segments[_index].Data;
                var count = Math.Min(data.Length - (int)_offset, destination.Length - copied);
                new ReadOnlySpan<byte>(data, (int)_offset, count).CopyTo(destination.Slice(copied));
                copied += count;
                _offset += count;
                if (_offset == data.Length)
                    MoveNext();
            }

            return copied;
        }

        /// <summary>
        /// Opens the file at the current position and checks its length, unless it is open already. Only valid
        /// while the current segment is a file, and only from the single reader.
        /// </summary>
        internal FileStream OpenCurrentFile()
        {
            var file = Volatile.Read(ref _file);
            if (file != null)
                return file;

            var segment = _segments[_index];
            file = new FileStream(
                segment.FilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                _fileBufferSize,
                FileOptions.SequentialScan | (_asynchronous ? FileOptions.Asynchronous : FileOptions.None));

            // Published with a full fence before _disposed is read, and Dispose writes _disposed before it
            // takes _file: whichever runs last closes the file.
            Interlocked.Exchange(ref _file, file);
            if (Volatile.Read(ref _disposed) != 0)
            {
                CloseFile();
                throw new ObjectDisposedException(nameof(MultipartReadStream));
            }

            // Fails before a changed file is sent at all; a change after this point is caught while reading.
            if (file.Length != segment.Length)
                throw SizeChanged();

            _scanner = new MultipartDelimiterScanner(_delimiter);
            return file;
        }

        private void AcceptFileBytes(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
                throw SizeChanged();
            if (_delimiter != null && _scanner.Feed(bytes))
            {
                throw new InvalidOperationException(
                    "The multipart boundary occurs as a delimiter in the content of '" + CurrentFileName +
                    "' (RFC 2046 section 5.1.1): the file changed after the body was built.");
            }

            _offset += bytes.Length;
        }

        private void EndFile(int bytesPastEnd)
        {
            if (bytesPastEnd != 0)
                throw SizeChanged();

            CloseFile();
            MoveNext();
        }

        private void MoveNext()
        {
            _index++;
            _offset = 0;
        }

        private string CurrentFileName => Path.GetFileName(_segments[_index].FilePath);

        private IOException SizeChanged()
        {
            return new IOException(
                "The size of '" + CurrentFileName + "' is no longer the " + _segments[_index].Length +
                " bytes it was when the body length was computed.");
        }

        private void CloseFile() => Interlocked.Exchange(ref _file, null)?.Dispose();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _disposed, 1);
                CloseFile();
            }

            base.Dispose(disposing);
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
