using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Per-chunk callbacks of <see cref="StreamingFileWriter.CopyAsync"/>, called on the copy's own flow, one
    /// at a time. An exception from either one stops the copy and reaches its caller unchanged.
    /// </summary>
    internal interface IStreamingCopyObserver
    {
        /// <summary>A chunk was read and is about to be written; throw to refuse it unwritten.</summary>
        void BeforeWrite(int count);

        /// <summary>
        /// The first <paramref name="count"/> bytes of <paramref name="buffer"/> were written. The buffer is
        /// pooled: it is valid only during the call.
        /// </summary>
        void AfterWrite(byte[] buffer, int count);
    }

    /// <summary>
    /// The one streaming-to-file copy of the Files downloader and the Unity download helpers (#1003, #1363):
    /// it moves a body through one pooled transfer buffer, so a download to disk never holds the whole body in
    /// memory. The caller owns the source, the destination stream and the observer or hash; the transfer buffer
    /// is returned on every path.
    /// </summary>
    internal static class StreamingFileWriter
    {
        /// <summary>Size of the pooled transfer buffer and of the file stream buffer.</summary>
        internal const int TransferBufferSize = 32 * 1024;

        /// <summary>
        /// Copies <paramref name="source"/> to the current position of <paramref name="destination"/> until the
        /// end of the source, then flushes it (<see cref="Stream.FlushAsync(CancellationToken)"/>, not to stable
        /// storage). <paramref name="observer"/> may be null. Returns the number of bytes written. Bytes written
        /// before a failure or cancellation stay in <paramref name="destination"/>.
        /// </summary>
        internal static async Task<long> CopyAsync(
            Stream source,
            Stream destination,
            IStreamingCopyObserver observer,
            CancellationToken cancellationToken)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (destination == null) throw new ArgumentNullException(nameof(destination));

            long written = 0;
            byte[] buffer = ByteArrayPool.Rent(TransferBufferSize);
            try
            {
                while (true)
                {
                    int read = await source.ReadAsync(
                            buffer.AsMemory(0, TransferBufferSize),
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                        break;

                    observer?.BeforeWrite(read);

                    await destination.WriteAsync(
                            new ReadOnlyMemory<byte>(buffer, 0, read),
                            cancellationToken)
                        .ConfigureAwait(false);

                    written += read;
                    observer?.AfterWrite(buffer, read);
                }
            }
            finally
            {
                ByteArrayPool.Return(buffer);
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            return written;
        }

        /// <summary>
        /// Creates <paramref name="path"/> (it must not exist) and copies <paramref name="source"/>
        /// into it until the end of the stream, appending each chunk to <paramref name="hash"/> when
        /// it is not null. Returns the number of bytes written. On failure or cancellation the
        /// partial file is left for the caller to delete.
        /// </summary>
        internal static async Task<long> CopyToNewFileAsync(
            Stream source,
            string path,
            IncrementalHash hash,
            CancellationToken cancellationToken)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Path cannot be null or empty.", nameof(path));

            using (var file = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                TransferBufferSize,
                FileOptions.Asynchronous))
            {
                return await CopyAsync(
                        source,
                        file,
                        hash == null ? null : new HashObserver(hash),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private sealed class HashObserver : IStreamingCopyObserver
        {
            private readonly IncrementalHash _hash;

            internal HashObserver(IncrementalHash hash)
            {
                _hash = hash;
            }

            public void BeforeWrite(int count)
            {
            }

            public void AfterWrite(byte[] buffer, int count)
            {
                _hash.AppendData(buffer, 0, count);
            }
        }
    }
}
