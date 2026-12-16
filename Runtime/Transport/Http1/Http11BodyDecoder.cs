using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// The HTTP/1.1 response body framing decoder (RFC 9112 Sections 6 and 7): Content-Length,
    /// chunked (with its trailer section) and close-delimited bodies, read from a
    /// <see cref="Http11ResponseParser.BufferedStreamReader"/>. It knows no connection, pool, lease,
    /// drain or timeout policy: <see cref="Http11ResponseBodySource"/> owns those and settles the
    /// connection once <see cref="IsComplete"/> turns true or the body is closed.
    /// </summary>
    /// <remarks>
    /// Single consumer: the owner runs one <see cref="ReadAsync"/> at a time (#639). The decoder owns
    /// the reader; <see cref="Dispose"/> releases it and is safe while a read is pending (the reader
    /// fails that read, #656).
    /// </remarks>
    internal sealed class Http11BodyDecoder : IDisposable
    {
        private const int MaxChunkLineLength = HttpFieldSyntax.MaxChunkSizeLineLength;

        private readonly Http11ResponseParser.BufferedStreamReader _reader;
        private readonly Http11ResponseBodyKind _bodyKind;

        private long _remainingContentLength; // Interlocked: the owner's dispose-drain policy reads it
        private long _chunkBytesRemaining;
        private bool _awaitingChunkTerminator;
        private bool _awaitingChunkTrailers;
        private HttpHeaders _trailers;
        private int _complete; // 1 once the framing reached the end of the message; Volatile

        /// <summary>Creates a decoder that takes ownership of <paramref name="reader"/>.</summary>
        internal Http11BodyDecoder(
            Http11ResponseParser.BufferedStreamReader reader,
            Http11ResponseBodyKind bodyKind,
            long? contentLength)
        {
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _bodyKind = bodyKind;
            if (bodyKind == Http11ResponseBodyKind.ContentLength)
                _remainingContentLength = contentLength.GetValueOrDefault();

            if (bodyKind == Http11ResponseBodyKind.Empty ||
                (bodyKind == Http11ResponseBodyKind.ContentLength && _remainingContentLength == 0))
            {
                _complete = 1;
            }
        }

        internal Http11ResponseBodyKind BodyKind => _bodyKind;

        /// <summary>True once the framing reached the end of the message (and the trailers, when chunked).</summary>
        internal bool IsComplete => Volatile.Read(ref _complete) != 0;

        /// <summary>Unread Content-Length bytes; 0 for the other body kinds.</summary>
        internal long RemainingContentLength => Interlocked.Read(ref _remainingContentLength);

        /// <summary>The chunked trailer section once <see cref="IsComplete"/>; null before and for other kinds.</summary>
        internal HttpHeaders Trailers => _trailers;

        /// <summary>
        /// True when the reader holds bytes past what the decoder consumed. After a complete
        /// self-delimited message they leave the connection state unknown (RFC 9112 Section 9.3,
        /// #643). Read it before <see cref="Dispose"/>.
        /// </summary>
        internal bool HasUnreadBufferedBytes => _reader.HasBufferedData;

        /// <summary>
        /// Decodes body bytes into <paramref name="destination"/>; 0 at the end of the message.
        /// <paramref name="readToken"/> bounds every reader operation; a read it cancelled surfaces as
        /// <see cref="OperationCanceledException"/> carrying <paramref name="callerToken"/> when that one
        /// fired (#345). Truncation is an <see cref="IOException"/>, malformed framing an
        /// <see cref="Http11ResponseException"/>.
        /// </summary>
        internal ValueTask<int> ReadAsync(
            Memory<byte> destination,
            CancellationToken readToken,
            CancellationToken callerToken)
        {
            switch (_bodyKind)
            {
                case Http11ResponseBodyKind.Empty:
                    return new ValueTask<int>(0);

                case Http11ResponseBodyKind.ContentLength:
                    return ReadContentLengthAsync(destination, readToken, callerToken);

                case Http11ResponseBodyKind.Chunked:
                    return ReadChunkedAsync(destination, readToken, callerToken);

                case Http11ResponseBodyKind.ReadToEnd:
                    return ReadToEndAsync(destination, readToken, callerToken);

                default:
                    throw new InvalidOperationException($"Unsupported HTTP/1.1 body kind: {_bodyKind}");
            }
        }

        /// <summary>Releases the reader. Idempotent.</summary>
        public void Dispose()
        {
            _reader.Dispose();
        }

        private async ValueTask<int> ReadContentLengthAsync(
            Memory<byte> destination,
            CancellationToken readToken,
            CancellationToken callerToken)
        {
            var remainingContentLength = Interlocked.Read(ref _remainingContentLength);
            if (remainingContentLength == 0)
                return 0;

            var toRead = (int)Math.Min(destination.Length, remainingContentLength);
            var read = await ReadFromReaderAsync(destination.Slice(0, toRead), readToken, callerToken)
                .ConfigureAwait(false);
            if (read == 0)
                throw new IOException("Unexpected end of stream");

            if (Interlocked.Add(ref _remainingContentLength, -read) == 0)
                Volatile.Write(ref _complete, 1);

            return read;
        }

        private async ValueTask<int> ReadChunkedAsync(
            Memory<byte> destination,
            CancellationToken readToken,
            CancellationToken callerToken)
        {
            while (true)
            {
                if (_chunkBytesRemaining > 0)
                {
                    var toRead = (int)Math.Min(destination.Length, _chunkBytesRemaining);
                    var read = await ReadFromReaderAsync(destination.Slice(0, toRead), readToken, callerToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                        throw new IOException("Unexpected end of stream");

                    _chunkBytesRemaining -= read;
                    if (_chunkBytesRemaining == 0)
                        _awaitingChunkTerminator = true;

                    return read;
                }

                if (_awaitingChunkTerminator)
                {
                    await AwaitReaderOperationAsync(
                            _reader.ReadExpectedCrlfAsync(readToken),
                            readToken,
                            callerToken)
                        .ConfigureAwait(false);
                    _awaitingChunkTerminator = false;
                    continue;
                }

                if (_awaitingChunkTrailers)
                {
                    _trailers = await ReadChunkedTrailersAsync(readToken, callerToken).ConfigureAwait(false);
                    Volatile.Write(ref _complete, 1);
                    return 0;
                }

                var chunkSize = await AwaitReaderOperationAsync(
                        _reader.ReadChunkSizeAsync(readToken, MaxChunkLineLength),
                        readToken,
                        callerToken)
                    .ConfigureAwait(false);
                if (chunkSize == 0)
                {
                    _awaitingChunkTrailers = true;
                    continue;
                }

                // No size cap on a streamed body: nothing accumulates here. Buffered responses are
                // capped where they are collected (UHttpClientOptions.MaxBufferedResponseBodySize).
                _chunkBytesRemaining = chunkSize;
            }
        }

        private async ValueTask<int> ReadToEndAsync(
            Memory<byte> destination,
            CancellationToken readToken,
            CancellationToken callerToken)
        {
            var read = await ReadFromReaderAsync(destination, readToken, callerToken).ConfigureAwait(false);
            if (read == 0)
                Volatile.Write(ref _complete, 1);

            return read;
        }

        private async ValueTask<HttpHeaders> ReadChunkedTrailersAsync(
            CancellationToken readToken,
            CancellationToken callerToken)
        {
            HttpHeaders trailers = null;
            int totalTrailerBytes = 0;
            int trailerLineCount = 0;
            while (true)
            {
                var line = await AwaitReaderOperationAsync(
                        new ValueTask<string>(_reader.ReadLineAsync(readToken, Http11ResponseParser.MaxHeaderLineLength)),
                        readToken,
                        callerToken)
                    .ConfigureAwait(false);
                if (line == null)
                {
                    // RFC 9112 Sections 7.1, 8: the trailer section ends with an empty line.
                    throw new IOException("Unexpected end of stream in HTTP response trailers");
                }

                if (line.Length == 0)
                    break;

                // Same accounting as the header section (#647): bytes plus CRLF, and a line count.
                totalTrailerBytes += line.Length + 2;
                if (totalTrailerBytes > Http11ResponseParser.MaxTotalTrailerBytes)
                    throw Http11ResponseException.Malformed("Response trailers exceed maximum size");
                if (++trailerLineCount > Http11ResponseParser.MaxHeaderFieldCount)
                    throw Http11ResponseException.Malformed("Response trailer field count exceeds maximum");

                trailers ??= new HttpHeaders();
                // Same rule as the buffered parser (ResponseFieldValidator): a malformed line throws,
                // a well-formed prohibited trailer is dropped.
                Http11ResponseParser.AddResponseTrailer(trailers, line);
            }

            return trailers == null || trailers.Count == 0
                ? HttpHeaders.Empty
                : trailers;
        }

        private ValueTask<int> ReadFromReaderAsync(
            Memory<byte> destination,
            CancellationToken readToken,
            CancellationToken callerToken)
        {
            return AwaitReaderOperationAsync(
                _reader.ReadAsync(destination, readToken),
                readToken,
                callerToken);
        }

        private static async ValueTask<T> AwaitReaderOperationAsync<T>(
            ValueTask<T> pending,
            CancellationToken readToken,
            CancellationToken callerToken)
        {
            if (!readToken.CanBeCanceled || pending.IsCompleted)
                return await pending.ConfigureAwait(false);

            // The reader races a pending read against readToken itself (#345): Mono and IL2CPP may
            // never end a socket read after the connection is closed, so closing the connection on
            // the token is not what ends the wait. The owner closes the body once the read gave up.
            try
            {
                return await pending.ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCanceledRead(ex, readToken))
            {
                throw CreateCanceledReadException(readToken, callerToken);
            }
        }

        private static async ValueTask AwaitReaderOperationAsync(
            ValueTask pending,
            CancellationToken readToken,
            CancellationToken callerToken)
        {
            if (!readToken.CanBeCanceled || pending.IsCompleted)
            {
                await pending.ConfigureAwait(false);
                return;
            }

            // See the generic overload (#345).
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCanceledRead(ex, readToken))
            {
                throw CreateCanceledReadException(readToken, callerToken);
            }
        }

        // One filtered clause, not one per exception type: under IL2CPP an exception thrown by an
        // earlier clause of a filtered try is caught by a later one (#320).
        private static bool IsCanceledRead(Exception ex, CancellationToken readToken) =>
            readToken.IsCancellationRequested &&
            (ex is OperationCanceledException || ex is ObjectDisposedException || ex is IOException);

        private static OperationCanceledException CreateCanceledReadException(
            CancellationToken readToken,
            CancellationToken callerToken)
        {
            if (callerToken.CanBeCanceled && callerToken.IsCancellationRequested)
                return new OperationCanceledException(callerToken);

            return new OperationCanceledException(readToken);
        }
    }
}
