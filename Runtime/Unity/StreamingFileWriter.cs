using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Streams a body into a new file through one pooled transfer buffer, feeding every chunk to an
    /// optional incremental hash, so a download to disk never holds the whole body in memory (#1003).
    /// The caller owns <c>source</c> and the hash; the transfer buffer is returned on every path. It comes from
    /// <see cref="ArrayPool{T}.Shared"/>, not from Core's internal pool, so its counters do not include it (#978).
    /// </summary>
    internal static class StreamingFileWriter
    {
        /// <summary>Size of the pooled transfer buffer and of the file stream buffer.</summary>
        internal const int TransferBufferSize = 32 * 1024;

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

            long written = 0;
            using (var file = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                TransferBufferSize,
                FileOptions.Asynchronous))
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(TransferBufferSize);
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

                        await file.WriteAsync(
                                new ReadOnlyMemory<byte>(buffer, 0, read),
                                cancellationToken)
                            .ConfigureAwait(false);

                        hash?.AppendData(buffer, 0, read);
                        written += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            return written;
        }
    }
}
