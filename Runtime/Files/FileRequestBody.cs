using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Files
{
    /// <summary>
    /// A request body streamed from a file on disk, so an upload never buffers the whole file in
    /// managed memory. Usually attached with
    /// <see cref="FileRequestBuilderExtensions.WithFileBody"/>.
    /// <para>The file length is read once, in the constructor, and sent as the body length; the
    /// file is opened for reading (shared read access) each time the body is sent, so the body
    /// is replayable for retries and redirects.</para>
    /// <para>The file must not change size until the request is sent: a file that became longer or
    /// shorter fails the send with an <see cref="IOException"/> as the cause, and its last bytes are
    /// not sent. A change that keeps the size is not detected.</para>
    /// </summary>
    public sealed class FileRequestBody : UHttpRequestBody
    {
        private readonly string _path;
        private readonly int _bufferSize;
        private readonly MultipartSegment[] _file;

        /// <summary>
        /// Creates a body that streams the file at <paramref name="path"/>.
        /// </summary>
        /// <param name="path">Path of the file to send; it must exist.</param>
        /// <param name="bufferSize">Read buffer size of the file stream, in bytes.</param>
        /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or white space.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is not positive.</exception>
        /// <exception cref="FileNotFoundException">The file does not exist.</exception>
        /// <exception cref="IOException">The file cannot be opened.</exception>
        /// <exception cref="UnauthorizedAccessException">The file may not be read.</exception>
        public FileRequestBody(string path, int bufferSize = 32768)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("File path is required.", nameof(path));
            if (bufferSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(bufferSize), bufferSize, "Must be > 0.");

            // Opening a file in a missing directory, or a directory, throws other exception types.
            if (!File.Exists(path))
                throw new FileNotFoundException("Could not find file '" + path + "'.", path);

            _path = path;
            _bufferSize = bufferSize;

            // Only the length is read here, so a file that is still open for writing is accepted; the send
            // opens it again, without sharing it with writers.
            _file = new[] { MultipartSegment.FromFile(path, FileShare.ReadWrite | FileShare.Delete) };
        }

        /// <summary>Path of the file this body sends, as passed to the constructor.</summary>
        public string Path => _path;

        /// <summary>Read buffer size of the file stream, in bytes.</summary>
        public int BufferSize => _bufferSize;

        /// <inheritdoc />
        public override bool IsEmpty => _file[0].Length == 0;

        /// <summary>The file length read when the body was created.</summary>
        public override long? Length => _file[0].Length;

        /// <inheritdoc />
        public override RequestBodyReplayability Replayability => RequestBodyReplayability.Replayable;

        /// <summary>Always <c>false</c>: the body is streamed from disk, never buffered.</summary>
        public override bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            data = default;
            return false;
        }

        // A file that was empty when the body was created may have grown: opening the session checks its size.
        internal override bool ChecksSourceWhenEmpty => true;

        internal override ValueTask<RequestBodyReadSession> OpenReadSessionCoreAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            // The multipart stream over this one file: it carries the size checks both bodies need (#1734).
            var stream = new MultipartReadStream(_file, delimiter: null, asynchronous: true, _bufferSize);
            try
            {
                // Opened now, not on the first read: a missing or changed file fails the opening of the session.
                stream.OpenCurrentFile();
                return new ValueTask<RequestBodyReadSession>(CreateReadSession(stream, Length));
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal override UHttpRequestBody CloneDetachedCore()
        {
            return new FileRequestBody(_path, _bufferSize);
        }
    }
}
