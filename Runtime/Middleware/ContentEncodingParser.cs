using System;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    /// <summary>The <c>Content-Encoding</c> parser of <see cref="DecompressionHandler"/>.</summary>
    internal static class ContentEncodingParser
    {
        // The chain of a single coding, nearly every compressed response (#775). Shared: never written.
        private static readonly CompressionKind[] s_gzipChain = { CompressionKind.Gzip };
        private static readonly CompressionKind[] s_deflateChain = { CompressionKind.Deflate };

        /// <summary>
        /// Builds the coding chain from every <c>Content-Encoding</c> field line in order: RFC 9110 section 5.3
        /// combines field lines of one name into a single comma-separated list, and section 8.4 lists the codings
        /// in the order they were applied (#782). Any coding this handler cannot decode passes the response through
        /// untouched; a chain longer than <see cref="DecompressionHandler.MaxContentCodings"/> (<c>identity</c> not
        /// counted) resolves to <see cref="CompressionResolution.TooManyCodings"/> without growing past the cap (#783).
        /// </summary>
        internal static CompressionResolution ResolveCompression(
            HttpHeaders headers,
            out CompressionKind[] compressionChain)
        {
            compressionChain = Array.Empty<CompressionKind>();
            if (headers == null)
                return CompressionResolution.PassThrough;

            var fieldLines = headers.GetFieldValues("Content-Encoding");
            if (fieldLines.Count == 0)
                return CompressionResolution.PassThrough;

            Span<CompressionKind> resolved = stackalloc CompressionKind[DecompressionHandler.MaxContentCodings];
            var count = 0;
            // The shared list rule (#654): every field line, OWS-only trimming, empty members ignored.
            var codings = new HttpFieldListTokenizer(fieldLines);
            while (codings.MoveNext())
            {
                if (!TryParseCompressionKind(codings.Current, out var compression))
                {
                    // An unknown coding anywhere in the combined list: the body cannot be decoded here.
                    return CompressionResolution.PassThrough;
                }

                if (compression.HasValue)
                {
                    // Keep scanning past the cap: an unknown coding later in the list still passes through.
                    if (count < DecompressionHandler.MaxContentCodings)
                    {
                        resolved[count] = compression.Value;
                        count++;
                    }
                    else
                    {
                        count = DecompressionHandler.MaxContentCodings + 1;
                    }
                }
            }

            if (count == 0)
                return CompressionResolution.PassThrough;

            if (count > DecompressionHandler.MaxContentCodings)
                return CompressionResolution.TooManyCodings;

            if (count == 1)
                compressionChain = resolved[0] == CompressionKind.Gzip ? s_gzipChain : s_deflateChain;
            else
                compressionChain = resolved.Slice(0, count).ToArray();

            return CompressionResolution.Decode;
        }

        private static bool TryParseCompressionKind(ReadOnlySpan<char> token, out CompressionKind? compression)
        {
            if (token.Equals("gzip".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                token.Equals("x-gzip".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                compression = CompressionKind.Gzip;
                return true;
            }

            if (token.Equals("deflate".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                compression = CompressionKind.Deflate;
                return true;
            }

            if (token.Equals("identity".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                compression = null;
                return true;
            }

            compression = null;
            return false;
        }
    }
}
