using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// Head of a proxy's reply to an HTTP/1.1 CONNECT request (RFC 9110 section 9.3.6).
    /// </summary>
    internal sealed class ConnectReply
    {
        internal ConnectReply(int statusCode, HttpHeaders headers, bool isHttp10 = false)
        {
            StatusCode = statusCode;
            Headers = headers ?? throw new ArgumentNullException(nameof(headers));
            IsHttp10 = isHttp10;
        }

        /// <summary>Three-digit status code from the reply's status line.</summary>
        public int StatusCode { get; }

        /// <summary>Header fields of the reply (status line excluded).</summary>
        public HttpHeaders Headers { get; }

        /// <summary>
        /// True for any 2xx reply. RFC 9110 section 9.3.6: the proxy switches to tunnel mode right
        /// after the header block, so Content-Length and Transfer-Encoding in a 2xx reply are ignored
        /// and every following byte belongs to the tunnel.
        /// </summary>
        public bool IsTunnelEstablished => StatusCode >= 200 && StatusCode <= 299;

        /// <summary>
        /// Every Transfer-Encoding field line joined into one list (RFC 9110 section 5.3), or null
        /// when the field is absent or blank.
        /// </summary>
        internal string TransferEncoding => ConnectReplyReader.JoinValues(Headers.GetValues("Transfer-Encoding"));

        /// <summary>True when the final transfer coding of a non-2xx reply is <c>chunked</c>.</summary>
        public bool IsChunked => ConnectReplyReader.EndsWithChunked(TransferEncoding);

        /// <summary>True when the reply carries a Content-Length field.</summary>
        public bool HasContentLength => Headers.Contains("Content-Length");

        /// <summary>
        /// True when any Connection field line carries the <c>close</c> option (RFC 9112 section 9.6):
        /// every value is evaluated, not only the first (#624).
        /// </summary>
        public bool HasConnectionClose => ConnectReplyReader.ContainsToken(Headers.GetValues("Connection"), "close");

        /// <summary>True when the status line names HTTP/1.0.</summary>
        public bool IsHttp10 { get; }

        /// <summary>
        /// Reads the body length from every Content-Length value (RFC 9110 section 8.6, RFC 9112
        /// section 6.3 rule 5): false when the field is absent, a value is not a decimal length, or
        /// the values disagree (#624). Repeated identical values, on one line or several, are one length.
        /// </summary>
        internal bool TryGetContentLength(out long length)
        {
            return ConnectReplyReader.TryParseContentLength(Headers.GetValues("Content-Length"), out length);
        }

        /// <summary>
        /// The one reuse rule for a 407 (or any non-2xx) CONNECT reply, shared by the HTTP transport
        /// and the WebSocket proxy tunnel (#229): another CONNECT may follow on the same connection
        /// only when the body has a known length and the proxy keeps the connection open, that is
        /// one valid Content-Length (conflicting values fail, #624) without Transfer-Encoding (RFC 9112
        /// section 6.3 rules 3 and 8: TE with CL is an error, no framing runs to close), no
        /// <c>close</c> option in any Connection value (RFC 9112 section 9.6), and for HTTP/1.0 an
        /// explicit <c>keep-alive</c> (RFC 9112 section 9.3).
        /// </summary>
        public bool CanRetryOnSameConnection =>
            !HasConnectionClose &&
            !Headers.Contains("Transfer-Encoding") &&
            TryGetContentLength(out _) &&
            (!IsHttp10 || ConnectReplyReader.ContainsToken(Headers.GetValues("Connection"), "keep-alive"));
    }

    /// <summary>
    /// Bounded reader for CONNECT replies, shared by the HTTP transport and the WebSocket proxy
    /// tunnel. It reads one byte at a time, so it never consumes a byte past the header block (the
    /// tunnel's first bytes, or the next reply after a drained 407), and it fails fast on oversized
    /// input: every byte counts against a per-line cap and a header-block cap.
    /// </summary>
    internal static class ConnectReplyReader
    {
        /// <summary>Largest status or field line accepted, CR/LF excluded (RFC 9112 section 2.3 asks for at least 8000).</summary>
        internal const int MaxLineBytes = 8 * 1024;

        /// <summary>Largest header block accepted, status line and line terminators included.</summary>
        internal const int MaxHeaderBytes = 16 * 1024;

        /// <summary>Largest non-2xx body drained so the connection can carry another CONNECT.</summary>
        internal const int MaxDrainBytes = 1024 * 1024;

        /// <summary>
        /// Reads the status line and header block of the final CONNECT reply, skipping interim 1xx
        /// heads other than 101 (RFC 9110 section 15.2), and leaves the stream positioned right after
        /// the blank line that ends the final header block.
        /// </summary>
        /// <exception cref="UHttpException">
        /// <see cref="UHttpErrorType.NetworkError"/> on EOF before the header block ends, a malformed
        /// status line or field line (RFC 9112 sections 4 and 5), more than
        /// <see cref="Http11ResponseParser.Max1xxResponses"/> interim heads, or input beyond
        /// <see cref="MaxLineBytes"/> / <see cref="MaxHeaderBytes"/> (per head).
        /// </exception>
        /// <remarks>
        /// Cancellation ends the call at once even when the platform read ignores the token and the
        /// disposal of its socket (#293): the pending read is abandoned with its pooled buffers (they
        /// are returned only after it ends) and its end disposes <paramref name="stream"/>.
        /// </remarks>
        public static Task<ConnectReply> ReadAsync(Stream stream, CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            return AbandonableTask.WaitAsync(ReadCoreAsync(stream, ct), ct, stream);
        }

        private static async Task<ConnectReply> ReadCoreAsync(Stream stream, CancellationToken ct)
        {
            // One reader (one pair of pooled buffers, one Dispose) for every head of the reply.
            using var reader = new LineReader(stream, MaxHeaderBytes, HeaderBudgetMessage);

            // RFC 9110 section 15.2: any number of interim 1xx heads may precede the final reply; they
            // are skipped like the main parser does, bounded by its Max1xxResponses, and each head gets
            // the same fresh MaxHeaderBytes budget (#623, #836). A 101 is final: a CONNECT cannot
            // switch protocols, so it is a non-2xx failure, not an interim head.
            var interimCount = 0;
            while (true)
            {
                var reply = await ReadHeadAsync(reader, interimCount == 0, ct).ConfigureAwait(false);
                var statusCode = reply.StatusCode;
                if (statusCode == 101 || statusCode >= 200)
                    return reply;

                interimCount++;
                if (interimCount > Http11ResponseParser.Max1xxResponses)
                {
                    throw Fail(
                        "Proxy sent more than " + Http11ResponseParser.Max1xxResponses +
                        " interim 1xx responses before the final CONNECT response.");
                }

                reader.ResetBudget(MaxHeaderBytes);
            }
        }

        private static async Task<ConnectReply> ReadHeadAsync(LineReader reader, bool firstHead, CancellationToken ct)
        {
            var statusLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (statusLine == null)
            {
                // After an interim head the reply has started: not the idle-close race.
                throw firstHead
                    ? Fail(
                        Http11FailureKind.ClosedBeforeStatusLine,
                        "Proxy closed the connection before sending a CONNECT response.")
                    : Fail("Proxy closed the connection before the final CONNECT response.");
            }

            // RFC 9112 section 4, the main parser's verdict (#624): HTTP/1.0 or HTTP/1.1-1.9 and a
            // three-digit status code. The error text is fixed and never echoes peer bytes.
            if (!HttpResponseHeadReader.TryParseStatusLine(
                    statusLine.AsSpan(),
                    out var isHttp10,
                    out var statusCode,
                    out _,
                    out var statusError))
            {
                throw Fail("Invalid proxy CONNECT status line: " + statusError + ".");
            }

            var headers = new HttpHeaders();
            string pendingName = null;
            string pendingValue = null;
            StringBuilder foldedValue = null;
            while (true)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null)
                    throw Fail("Proxy closed the connection before the CONNECT response header block ended.");

                if (line.Length == 0)
                {
                    if (pendingName != null)
                        AddField(headers, pendingName, pendingValue, foldedValue);
                    break;
                }

                if (HttpFieldSyntax.IsOws(line[0]))
                {
                    // RFC 9112 section 2.2: whitespace between the status line and the first field
                    // line is invalid; it is not a fold of anything.
                    if (pendingName == null)
                        throw Fail("Invalid proxy CONNECT response header: Whitespace-led line before the first response header field.");

                    // RFC 9112 section 5.2 (#1461): a recipient of an obs-fold in a response replaces
                    // it with SP before interpreting the field, like the main parser. The line was
                    // already charged to the LineReader's per-line and header-block caps.
                    foldedValue = AppendContinuation(foldedValue ?? new StringBuilder(pendingValue), line);
                    continue;
                }

                if (pendingName != null)
                {
                    AddField(headers, pendingName, pendingValue, foldedValue);
                    foldedValue = null;
                }

                // RFC 9112 sections 5.1 and 5.2, RFC 9110 sections 5.1 and 5.5 (#624): no line is
                // skipped; whitespace before the colon, a non-token name, a missing colon and
                // NUL/C0/DEL in a value fail the reply, with the main parser's fixed error text.
                if (!HttpResponseHeadReader.TryParseHeaderField(line.AsSpan(), out pendingName, out pendingValue, out var fieldError))
                    throw Fail("Invalid proxy CONNECT response header: " + fieldError + ".");
            }

            return new ConnectReply(statusCode, headers, isHttp10);
        }

        // Joins one obs-fold continuation line to the pending value with a single SP (RFC 9112 section 5.2).
        private static StringBuilder AppendContinuation(StringBuilder foldedValue, string line)
        {
            var continuation = HttpFieldSyntax.TrimOws(line.AsSpan());
            if (continuation.Length != 0)
            {
                if (foldedValue.Length != 0)
                    foldedValue.Append(' ');
                foldedValue.Append(continuation);
            }

            return foldedValue;
        }

        // Adds one parsed field. A value joined from obs-fold lines (foldedValue non-null) is checked
        // again as a whole: the continuation text was never checked (RFC 9112 section 5.2).
        private static void AddField(HttpHeaders headers, string name, string value, StringBuilder foldedValue)
        {
            if (foldedValue != null)
            {
                value = foldedValue.ToString();
                var reason = HttpFieldSyntax.GetFieldValueRejectReason(name, value);
                if (reason != null)
                    throw Fail("Invalid proxy CONNECT response header: Response header " + reason + ".");
            }

            try
            {
                headers.Add(name, value);
            }
            catch (ArgumentException)
            {
                // Never a raw ArgumentException (UHttpErrorType.Unknown) for a peer fault; the
                // inner exception is dropped so no peer text reaches the error.
                throw Fail("Invalid proxy CONNECT response header.");
            }
        }

        /// <summary>
        /// Consumes the body of a non-2xx CONNECT reply (RFC 9112 section 6.3 framing) so the next
        /// CONNECT can reuse the connection. A 2xx reply has no body: this is a no-op for it.
        /// A reply without Content-Length or Transfer-Encoding is not drained; the caller decides
        /// whether such a connection can be reused.
        /// </summary>
        /// <exception cref="UHttpException">
        /// <see cref="UHttpErrorType.NetworkError"/> on EOF inside the body, invalid framing, a
        /// non-chunked Transfer-Encoding, or a body larger than <see cref="MaxDrainBytes"/>.
        /// </exception>
        /// <remarks>Cancellation abandons a pending read as <see cref="ReadAsync"/> does (#293).</remarks>
        public static Task DrainBodyAsync(Stream stream, ConnectReply reply, CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (reply == null)
                throw new ArgumentNullException(nameof(reply));
            if (reply.IsTunnelEstablished)
                return Task.CompletedTask;

            return AbandonableTask.WaitAsync(DrainBodyCoreAsync(stream, reply, ct), ct, stream);
        }

        private static async Task DrainBodyCoreAsync(Stream stream, ConnectReply reply, CancellationToken ct)
        {

            const string drainLimitMessage = "Proxy CONNECT response body is too large to drain.";
            var transferEncoding = reply.TransferEncoding;
            if (transferEncoding != null)
            {
                // RFC 9112 section 6.3: Transfer-Encoding overrides Content-Length; a final coding
                // other than chunked means the body runs to connection close.
                if (!EndsWithChunked(transferEncoding))
                {
                    throw Fail(
                        Http11FailureKind.UnsupportedFraming,
                        "Proxy CONNECT response used an unsupported Transfer-Encoding. " +
                        "The connection cannot be safely reused.");
                }

                using var chunkedReader = new LineReader(stream, MaxDrainBytes, drainLimitMessage);
                await DrainChunkedAsync(chunkedReader, ct).ConfigureAwait(false);
                return;
            }

            if (!reply.HasContentLength)
                return;

            // Every value counts: a non-decimal or conflicting Content-Length fails (#624).
            if (!reply.TryGetContentLength(out var length))
                throw Fail("Proxy CONNECT response has an invalid Content-Length.");
            if (length > MaxDrainBytes)
                throw Fail(drainLimitMessage);
            if (length == 0)
                return;

            using var reader = new LineReader(stream, MaxDrainBytes, drainLimitMessage);
            await reader.SkipAsync((int)length, ct).ConfigureAwait(false);
        }

        private static async Task DrainChunkedAsync(LineReader reader, CancellationToken ct)
        {
            while (true)
            {
                // RFC 9112 section 7.1: chunk-size and delimiter lines end in CRLF (#661).
                var sizeLine = await reader.ReadLineAsync(ct, requireCrlf: true).ConfigureAwait(false);
                if (sizeLine == null)
                    throw Fail("Unexpected EOF while draining proxy CONNECT response body.");

                long chunkSize;
                try
                {
                    chunkSize = Http11ResponseParser.ParseChunkSizeLine(sizeLine);
                }
                catch (Http11ResponseException ex)
                {
                    throw Http11Failure.ResponseFailure(
                        Http11FailureKind.MalformedResponse,
                        "Invalid chunked proxy CONNECT response body.",
                        ex);
                }

                if (chunkSize < 0 || chunkSize > MaxDrainBytes)
                    throw Fail("Proxy CONNECT response body is too large to drain.");

                if (chunkSize == 0)
                {
                    // Trailer section, ended by a blank line.
                    while (true)
                    {
                        var trailer = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (trailer == null)
                            throw Fail("Unexpected EOF while draining proxy CONNECT response body.");
                        if (trailer.Length == 0)
                            return;
                    }
                }

                await reader.SkipAsync((int)chunkSize, ct).ConfigureAwait(false);

                var delimiter = await reader.ReadLineAsync(ct, requireCrlf: true).ConfigureAwait(false);
                if (delimiter == null || delimiter.Length != 0)
                    throw Fail(ChunkedFramingMessage);
            }
        }

        internal static bool TryParseContentLength(IReadOnlyList<string> values, out long length)
        {
            length = -1;
            if (values == null || values.Count == 0)
                return false;

            for (var i = 0; i < values.Count; i++)
            {
                var parts = values[i].Split(',');
                for (var j = 0; j < parts.Length; j++)
                {
                    if (!TryParseDecimalLength(HttpFieldSyntax.TrimOws(parts[j].AsSpan()), out var parsed))
                        return false;
                    if (length >= 0 && parsed != length)
                        return false;
                    length = parsed;
                }
            }

            return length >= 0;
        }

        private static bool TryParseDecimalLength(ReadOnlySpan<char> value, out long length)
        {
            length = 0;
            if (value.Length == 0 || value.Length > 18)
                return false;

            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c < '0' || c > '9')
                    return false;
                length = (length * 10) + (c - '0');
            }

            return true;
        }

        internal static string JoinValues(IReadOnlyList<string> values)
        {
            if (values == null || values.Count == 0)
                return null;

            var joined = values.Count == 1 ? values[0] : string.Join(", ", values);
            return string.IsNullOrWhiteSpace(joined) ? null : joined;
        }

        internal static bool EndsWithChunked(string transferEncoding)
        {
            if (string.IsNullOrWhiteSpace(transferEncoding))
                return false;

            var lastComma = transferEncoding.LastIndexOf(',');
            var last = lastComma >= 0 ? transferEncoding.Substring(lastComma + 1) : transferEncoding;
            return string.Equals(last.Trim(), "chunked", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool ContainsToken(IReadOnlyList<string> values, string token)
        {
            for (var i = 0; i < values.Count; i++)
            {
                if (ContainsToken(values[i], token))
                    return true;
            }

            return false;
        }

        internal static bool ContainsToken(string value, string token)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            var parts = value.Split(',');
            for (var i = 0; i < parts.Length; i++)
            {
                if (HttpFieldSyntax.TrimOws(parts[i].AsSpan()).Equals(token.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        // Every reply fault maps through the shared HTTP/1.1 mapping (#669): a NetworkError whose
        // inner Http11ResponseException carries the kind.
        private const string ChunkedFramingMessage = "Invalid chunked proxy CONNECT response body framing.";

        private static readonly string HeaderBudgetMessage =
            "Proxy CONNECT response header block exceeded " + MaxHeaderBytes + " bytes.";

        private static UHttpException Fail(string message) =>
            Fail(Http11FailureKind.MalformedResponse, message);

        private static UHttpException Fail(Http11FailureKind kind, string message) =>
            Http11Failure.ResponseFailure(kind, message);

        /// <summary>
        /// Byte-at-a-time line reader over one reply. Owns one pooled line buffer, returned on
        /// <see cref="Dispose"/>; every byte read is charged against <c>budget</c>.
        /// </summary>
        private sealed class LineReader : IDisposable
        {
            private readonly Stream _stream;
            private readonly string _budgetMessage;
            private byte[] _line;
            private byte[] _single;
            private int _budget;

            public LineReader(Stream stream, int budget, string budgetMessage)
            {
                _stream = stream;
                _budget = budget;
                _budgetMessage = budgetMessage;
                _line = ByteArrayPool.Rent(MaxLineBytes);
                _single = ByteArrayPool.Rent(1);
            }

            /// <summary>
            /// Reads one line without its terminator. Returns null on EOF before the first byte of
            /// the line; EOF inside a line is an error. A bare CR (a CR not followed by LF) fails as
            /// MalformedResponse, the same verdict as the main HTTP/1.1 parser (RFC 9112 section 2.2
            /// allows rejecting it; #624). With <paramref name="requireCrlf"/> (chunk-size and
            /// chunk-data delimiter lines, RFC 9112 section 7.1) a bare LF fails as well.
            /// </summary>
            public async Task<string> ReadLineAsync(CancellationToken ct, bool requireCrlf = false)
            {
                var count = 0;
                var pendingCr = false;

                while (true)
                {
                    var read = await _stream.ReadAsync(_single, 0, 1, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        if (count == 0 && !pendingCr)
                            return null;
                        throw Fail("Proxy closed the connection in the middle of a CONNECT response line.");
                    }

                    Charge(1);
                    var b = _single[0];
                    if (requireCrlf && (b == (byte)'\n') != pendingCr)
                        throw Fail(ChunkedFramingMessage);

                    if (b == (byte)'\n')
                        return count == 0 ? string.Empty : EncodingHelper.Latin1.GetString(_line, 0, count);

                    if (pendingCr)
                        throw Fail("Proxy CONNECT response line contains a bare CR.");

                    if (b == (byte)'\r')
                    {
                        pendingCr = true;
                        continue;
                    }

                    Append(ref count, b);
                }
            }

            /// <summary>Reads and discards exactly <paramref name="length"/> bytes.</summary>
            public async Task SkipAsync(int length, CancellationToken ct)
            {
                var remaining = length;
                while (remaining > 0)
                {
                    var read = await _stream.ReadAsync(_line, 0, Math.Min(remaining, _line.Length), ct)
                        .ConfigureAwait(false);
                    if (read <= 0)
                        throw Fail("Unexpected EOF while draining proxy CONNECT response body.");

                    Charge(read);
                    remaining -= read;
                }
            }

            /// <summary>Gives the next head of the same reply a fresh byte budget.</summary>
            public void ResetBudget(int budget) => _budget = budget;

            public void Dispose()
            {
                var line = _line;
                var single = _single;
                _line = null;
                _single = null;
                if (line != null)
                    ByteArrayPool.Return(line);
                if (single != null)
                    ByteArrayPool.Return(single);
            }

            private void Charge(int bytes)
            {
                _budget -= bytes;
                if (_budget < 0)
                    throw Fail(_budgetMessage);
            }

            private void Append(ref int count, byte value)
            {
                if (count >= MaxLineBytes)
                    throw Fail("Proxy CONNECT response line exceeded " + MaxLineBytes + " bytes.");
                _line[count++] = value;
            }
        }
    }
}
