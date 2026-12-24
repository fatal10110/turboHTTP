using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    internal sealed class DecompressionHandler : IHttpHandler
    {
        /// <summary>
        /// Most content codings a response may stack (#783), counted over every <c>Content-Encoding</c> field line;
        /// <c>identity</c> does not count. Real servers apply one coding, rarely two; a longer chain only multiplies
        /// decoder state and work, so it fails before any decoder is created.
        /// </summary>
        internal const int MaxContentCodings = 3;

        private const int PartialContentStatusCode = 206;

        private readonly IHttpHandler _inner;
        // The one size limit (#773): it caps the decoded body and, through the budget, the compressed input too.
        private readonly long _maxDecompressedBodySizeBytes;
        private readonly long _maxIntermediateBytes;
        private readonly CancellationToken _cancellationToken;

        // Written by OnRequestStart, read by OnResponseStartAsync of the same dispatch.
        private int _isHeadRequest;

        /// <param name="inner">The next handler.</param>
        /// <param name="maxDecompressedBodySizeBytes">
        /// Decoded-size limit. The same value caps the compressed input (a known Content-Length is checked before
        /// decoding); there is no separate compressed-size setting.
        /// </param>
        /// <param name="cancellationToken">
        /// The dispatch token, observed while a buffered body is decoded inside <see cref="OnResponseStartAsync"/>.
        /// </param>
        internal DecompressionHandler(
            IHttpHandler inner,
            long maxDecompressedBodySizeBytes,
            CancellationToken cancellationToken = default)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            if (maxDecompressedBodySizeBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxDecompressedBodySizeBytes),
                    maxDecompressedBodySizeBytes,
                    "Must be > 0.");
            }

            _maxDecompressedBodySizeBytes = maxDecompressedBodySizeBytes;
            // #774: the inner layers of a chain may together inflate MaxContentCodings times the decoded limit, room
            // for every inner layer of an allowed chain even when a coding grows its input (incompressible data).
            _maxIntermediateBytes = maxDecompressedBodySizeBytes > long.MaxValue / MaxContentCodings
                ? long.MaxValue
                : maxDecompressedBodySizeBytes * MaxContentCodings;
            _cancellationToken = cancellationToken;
        }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
            Volatile.Write(ref _isHeadRequest, request != null && request.Method == HttpMethod.HEAD ? 1 : 0);
            _inner.OnRequestStart(request, context);
        }

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            CompressionKind[] compressionChain = null;
            var resolution = CompressionResolution.PassThrough;
            if (body != null && statusCode != PartialContentStatusCode && !HasNoContent(statusCode, body, context))
                resolution = ContentEncodingParser.ResolveCompression(headers, out compressionChain);

            if (resolution == CompressionResolution.PassThrough)
            {
                // RFC 9110 sections 6.4.1, 9.3.2, 15.4.5: HEAD responses and 1xx/204/304 carry no content, so
                // Content-Encoding describes the selected representation, not bytes on the wire. Forward the
                // response and its headers untouched instead of failing to decode an empty body.
                // RFC 9110 sections 14.2 and 15.3.7: a 206 carries a part of the (coded) selected representation,
                // which cannot be decoded on its own; it is forwarded undecoded with Content-Encoding,
                // Content-Range and Content-Length intact (#784).
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                return;
            }

            if (resolution == CompressionResolution.TooManyCodings)
            {
                // #783: fail before any decoder (and its buffers) exists; the body is never read.
                body.Abort();
                _inner.OnResponseError(
                    CreateDecompressionError(
                        new InvalidDataException(
                            $"Content-Encoding lists more than {MaxContentCodings} content codings.")),
                    context);
                return;
            }

            if (body.Length.HasValue && body.Length.Value > _maxDecompressedBodySizeBytes)
            {
                body.Abort();
                _inner.OnResponseError(
                    CreateDecompressionError(
                        new DecompressionLimitException(
                            $"Compressed response body exceeded the maximum size ({_maxDecompressedBodySizeBytes} bytes).")),
                    context);
                return;
            }

            var forwardHeaders = headers?.Clone() ?? new HttpHeaders();
            forwardHeaders.Remove("Content-Encoding");
            forwardHeaders.Remove("Content-Length");

            if (body.TryGetBufferedData(out var compressed))
            {
                SegmentedResponseBodySource bufferedBody = null;
                try
                {
                    var trailers = await body.GetTrailersAsync(CancellationToken.None).ConfigureAwait(false);
                    var decompressed = DecompressBufferedBody(
                        compressed,
                        compressionChain,
                        _maxDecompressedBodySizeBytes,
                        CreateBudget(_cancellationToken));
                    try
                    {
                        bufferedBody = new SegmentedResponseBodySource(decompressed, trailers);
                    }
                    catch
                    {
                        decompressed.Dispose();
                        throw;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is IOException)
                {
                    body.Abort();
                    _inner.OnResponseError(CreateDecompressionError(ex), context);
                    return;
                }
                finally
                {
                    try
                    {
                        await body.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // The decoded segments are not handed on: return them before the failure propagates.
                        bufferedBody?.Abort();
                        throw;
                    }
                }

                try
                {
                    await _inner.OnResponseStartAsync(statusCode, forwardHeaders, bufferedBody, context)
                        .ConfigureAwait(false);
                    bufferedBody = null;
                }
                catch
                {
                    if (bufferedBody != null)
                        await bufferedBody.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                return;
            }

            var decompressedBody = new DecompressionBodySource(
                body,
                compressionChain,
                _maxDecompressedBodySizeBytes,
                CreateBudget(CancellationToken.None));

            try
            {
                await _inner.OnResponseStartAsync(
                        statusCode,
                        forwardHeaders,
                        decompressedBody,
                        context)
                    .ConfigureAwait(false);
                decompressedBody = null;
            }
            catch
            {
                decompressedBody?.Abort();
                throw;
            }
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            _inner.OnResponseError(error, context);
        }

        private bool HasNoContent(int statusCode, IResponseBodySource body, RequestContext context)
        {
            if (statusCode < 200 || statusCode == 204 || statusCode == 304)
                return true;

            if (Volatile.Read(ref _isHeadRequest) != 0 ||
                (context?.Request != null && context.Request.Method == HttpMethod.HEAD))
            {
                return true;
            }

            if (body.Length.HasValue && body.Length.Value == 0)
                return true;

            return body.TryGetBufferedData(out var buffered) && buffered.IsEmpty;
        }

        private DecompressionBudget CreateBudget(CancellationToken cancellationToken)
        {
            return new DecompressionBudget(_maxDecompressedBodySizeBytes, _maxIntermediateBytes, cancellationToken);
        }

        /// <summary>
        /// Decodes a buffered body into pooled 16 KB segments (#74): no growing contiguous buffer and no final
        /// copy, so the peak is the decoded size plus one segment. The limit is checked before a segment is
        /// added; at the limit a one-byte probe tells a complete body from one that would exceed it. The caller
        /// owns the returned buffer; on failure its segments are returned here. The budget bounds the input and
        /// intermediate work of every layer and carries the dispatch token, checked before every source read
        /// and every output step (#774).
        /// </summary>
        private static SegmentedBuffer DecompressBufferedBody(
            ReadOnlyMemory<byte> compressed,
            CompressionKind[] compressionChain,
            long maxDecompressedBodySizeBytes,
            DecompressionBudget budget)
        {
            var output = new SegmentedBuffer();
            try
            {
                // Every gzip/zlib layer validates its trailers and reads its input to the end (InflateLayerStream).
                using var compressedStream = new ReadOnlySequenceStream(new ReadOnlySequence<byte>(compressed));
                using var decompressionStream = CreateDecompressionStream(
                    compressedStream,
                    compressionChain,
                    budget,
                    compressed.Length);

                DecodeToEnd(decompressionStream, output, maxDecompressedBodySizeBytes, budget);
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Reads <paramref name="decoder"/> to its end into <paramref name="output"/>, straight into the segment
        /// arrays: a decoder without a span override would rent an array and copy every span read (#778).
        /// </summary>
        /// <exception cref="DecompressionLimitException">The decoded body exceeds the limit.</exception>
        internal static void DecodeToEnd(
            Stream decoder,
            SegmentedBuffer output,
            long maxDecompressedBodySizeBytes,
            DecompressionBudget budget)
        {
            while (true)
            {
                budget.ThrowIfCancellationRequested();
                var remainingBudget = maxDecompressedBodySizeBytes - output.Length;
                if (remainingBudget <= 0)
                {
                    if (decoder.Read(new byte[1], 0, 1) > 0)
                    {
                        throw new DecompressionLimitException(
                            $"Response decompression exceeded the maximum size ({maxDecompressedBodySizeBytes} bytes).");
                    }

                    return;
                }

                if (!MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)output.GetWriteMemory(), out var segment))
                    throw new InvalidOperationException("Segmented buffer memory must be array-backed.");

                var read = decoder.Read(segment.Array, segment.Offset, (int)Math.Min(segment.Count, remainingBudget));
                if (read <= 0)
                    return;

                output.Advance(read);
            }
        }

        internal static Stream CreateDecompressionStream(
            Stream compressedStream,
            CompressionKind[] compressionChain,
            DecompressionBudget budget,
            long? compressedLength)
        {
            // Content-Encoding lists codings in the order they were applied (RFC 9110 section 8.4), so the last
            // one wraps the wire bytes. The caller owns compressedStream; every decoder created here owns the
            // decoder below it, so disposing the returned stream releases the whole chain. The first decoder reads
            // the wire bytes; every later one reads intermediate output, both charged to the shared budget.
            Stream current = compressedStream;
            var wire = true;
            for (int i = compressionChain.Length - 1; i >= 0; i--)
            {
                // Only the wire length is known (it sizes the input buffer); a layer's decoded length is not.
                current = CreateSingleDecompressionStream(
                    current,
                    compressionChain[i],
                    wire,
                    budget,
                    wire ? compressedLength : null);
                wire = false;
            }

            return current;
        }

        private static Stream CreateSingleDecompressionStream(
            Stream compressedStream,
            CompressionKind compression,
            bool wire,
            DecompressionBudget budget,
            long? sourceLength)
        {
            // Only the wire stream is owned by the caller (leaveOpen); every decoder owns the decoder below it.
            switch (compression)
            {
                case CompressionKind.Gzip:
                    // Member-aware gzip decoder (RFC 1952 section 2.2): checks every member's CRC32 + ISIZE itself,
                    // because Unity's Mono GZipStream can report a truncated member as a clean end of stream.
                    return new InflateLayerStream(compressedStream, leaveOpen: wire, gzip: true, budget, wire, sourceLength);
                case CompressionKind.Deflate:
                    // RFC 9110 section 8.4.1.2: zlib (RFC 1950) with its Adler-32 checked; raw DEFLATE as fallback.
                    return new InflateLayerStream(compressedStream, leaveOpen: wire, gzip: false, budget, wire, sourceLength);
                default:
                    throw new InvalidOperationException("Compression mode is not active.");
            }
        }

        /// <summary>
        /// Maps a decode failure to the error type Core uses for the same class (#781, #780): a limit derived from
        /// the configured maximum decompressed size (<see cref="DecompressionLimitException"/>) is
        /// <see cref="UHttpErrorType.LimitExceeded"/>, like a buffered body over
        /// <c>MaxBufferedResponseBodySize</c> (not retryable: the same response exceeds it again). Every other
        /// failure is malformed response content (a truncated or corrupt coding, a coding chain over
        /// <see cref="MaxContentCodings"/>, a failed read of the coded body) and is
        /// <see cref="UHttpErrorType.NetworkError"/>, the type the transport gives a malformed or truncated
        /// identity response, so retry policies treat a cut gzip body like a cut identity body. The message carries
        /// the decoder's own reason (for example "GZIP payload is truncated."); decoder messages hold no body bytes.
        /// </summary>
        internal static UHttpException CreateDecompressionError(Exception ex)
        {
            if (IsLimitFailure(ex))
            {
                return new UHttpException(
                    new UHttpError(
                        UHttpErrorType.LimitExceeded,
                        "Response decompression exceeded a size limit: " + ex.Message,
                        ex));
            }

            return new UHttpException(
                new UHttpError(UHttpErrorType.NetworkError, "Response decompression failed: " + ex.Message, ex));
        }

        private static bool IsLimitFailure(Exception ex)
        {
            // A wrapping stream may report the limit of the layer below as its inner exception.
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is DecompressionLimitException)
                    return true;
            }

            return false;
        }
    }
}
