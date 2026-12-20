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
    /// is replayable for retries and redirects. The file must not change size while the request
    /// is in flight.</para>
    /// </summary>
    public sealed class FileRequestBody : UHttpRequestBody
    {
        private readonly string _path;
        private readonly int _bufferSize;
        private readonly long _length;

        /// <summary>
        /// Creates a body that streams the file at <paramref name="path"/>.
        /// </summary>
        /// <param name="path">Path of the file to send; it must exist.</param>
        /// <param name="bufferSize">Read buffer size of the file stream, in bytes.</param>
        /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or white space.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is not positive.</exception>
        /// <exception cref="FileNotFoundException">The file does not exist.</exception>
        public FileRequestBody(string path, int bufferSize = 32768)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("File path is required.", nameof(path));
            if (bufferSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(bufferSize), bufferSize, "Must be > 0.");

            _path = path;
            _bufferSize = bufferSize;
            _length = new FileInfo(path).Length;
        }

        /// <summary>Path of the file this body sends, as passed to the constructor.</summary>
        public string Path => _path;

        /// <summary>Read buffer size of the file stream, in bytes.</summary>
        public int BufferSize => _bufferSize;

        /// <inheritdoc />
        public override bool IsEmpty => _length == 0;

        /// <summary>The file length read when the body was created.</summary>
        public override long? Length => _length;

        /// <inheritdoc />
        public override RequestBodyReplayability Replayability => RequestBodyReplayability.Replayable;

        /// <summary>Always <c>false</c>: the body is streamed from disk, never buffered.</summary>
        public override bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            data = default;
            return false;
        }

        internal override ValueTask<RequestBodyReadSession> OpenReadSessionCoreAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var stream = new FileStream(
                _path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                _bufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            return new ValueTask<RequestBodyReadSession>(
                CreateReadSession(stream, _length));
        }

        internal override UHttpRequestBody CloneDetachedCore()
        {
            return new FileRequestBody(_path, _bufferSize);
        }
    }
}
