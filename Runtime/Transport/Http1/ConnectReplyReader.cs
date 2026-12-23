using System;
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
        /// True when any Transfer-Encoding field line carries a coding (RFC 9110 section 5.3: the
        /// lines form one list; a blank field is no coding).
        /// </summary>
        internal bool HasTransferCoding => HttpFieldList.HasMembers(Headers.GetValues("Transfer-Encoding"));

        /// <summary>True when the reply carries a Content-Length field.</summary>
        public bool HasContentLength => Headers.Contains("Content-Length");

        /// <summary>
        /// True when any Connection field line carries the <c>close</c> option (RFC 9112 section 9.6):
        /// every value is evaluated, not only the first (#624).
        /// </summary>
        public bool HasConnectionClose => HttpFieldList.ContainsToken(Headers.GetValues("Connection"), "close");

        /// <summary>True when the status line names HTTP/1.0.</summary>
        public bool IsHttp10 { get; }

        /// <summary>
        /// Reads the body length from every Content-Length value with the HTTP/1.1 parser's rule
        /// (<see cref="HttpFieldList.ParseContentLength(HttpHeaders.FieldValues, out long)"/>, RFC 9110
        /// section 8.6, RFC 9112 section 6.3 rule 5): false when the field is absent, a value is not a decimal length, or the values
        /// disagree (#624). Repeated identical values, on one line or several, are one length.
        /// </summary>
        internal bool TryGetContentLength(out long length)
        {
            return HttpFieldList.ParseContentLength(Headers.GetFieldValues("Content-Length"), out length) ==
                ContentLengthParseResult.Valid;
        }

        /// <summary>
        /// The one reuse rule for a 407 (or any non-2xx) CONNECT reply, shared by the HTTP transport
        /// and the WebSocket proxy tunnel (#229): another CONNECT may follow on the same connection
        /// only when the body has a known length and the proxy keeps the connection open, that is
        /// one valid Content-Length (conflicting values fail, #624) without Transfer-Encoding (RFC 9112
        /// section 6.3 rules 3 and 8: TE with CL is an error, no framing runs to close) and no larger
        /// than the drain cap (<see cref="ConnectReplyReader.MaxDrainBytes"/>: a larger body is not
        /// read, the next CONNECT goes on a new connection, #622), no <c>close</c> option in any
        /// Connection value (RFC 9112 section 9.6), and for HTTP/1.0 an explicit <c>keep-alive</c>
        /// (RFC 9112 section 9.3).
        /// </summary>
        public bool CanRetryOnSameConnection =>
            !HasConnectionClose &&
            !Headers.Contains("Transfer-Encoding") &&
            TryGetContentLength(out var length) &&
            length <= ConnectReplyReader.MaxDrainBytes &&
            (!IsHttp10 || HttpFieldList.ContainsToken(Headers.GetValues("Connection"), "keep-alive"));
    }

    /// <summary>
    /// Bounded reader for CONNECT replies, shared by the HTTP transport and the WebSocket proxy
    /// tunnel. It reads in blocks (#625) and gives what it read past the header block (the tunnel's first
    /// bytes, a 407 body, the next reply after a drained 407) back to the <see cref="ReadAheadStream"/>,
    /// which serves it before the connection. It fails fast on oversized input: every byte parsed counts
    /// against a per-line cap and a header-block cap, and no read asks for more than one byte past them.
    /// </summary>
    internal static class ConnectReplyReader
    {
        /// <summary>Largest status or field line accepted, CR/LF excluded (RFC 9112 section 2.3 asks for at least 8000).</summary>
        internal const int MaxLineBytes = 8 * 1024;

        /// <summary>Largest header block accepted, status line and line terminators included.</summary>
        internal const int MaxHeaderBytes = 16 * 1024;

        /// <summary>
        /// Largest non-2xx body drained so the connection can carry another CONNECT: the one proxy
        /// challenge drain cap, shared with the forward-proxy 407
        /// (<see cref="Proxy.ProxyConnector.MaxProxyChallengeDrainBytes"/>, #622). A larger body is
        /// not drained; the retry uses a new connection.
        /// </summary>
        internal const int MaxDrainBytes = Proxy.ProxyConnector.MaxProxyChallengeDrainBytes;

        /// <summary>
        /// Largest single read of a reply head, so also the most bytes one reply can leave unread in the
        /// <see cref="ReadAheadStream"/>. A usual reply (a few hundred bytes) fits one read.
        /// </summary>
        internal const int ReadBlockBytes = 4 * 1024;

        /// <summary>
        /// Reads the status line and header block of the final CONNECT reply, skipping interim 1xx
        /// heads other than 101 (RFC 9110 section 15.2). The next byte <paramref name="stream"/> serves
        /// is the one right after the blank line that ends the final header block.
        /// </summary>
        /// <exception cref="UHttpException">
        /// <see cref="UHttpErrorType.NetworkError"/> on EOF before the header block ends or a malformed
        /// status line or field line (RFC 9112 sections 4 and 5); the non-retryable
        /// <see cref="UHttpErrorType.LimitExceeded"/> (#1729) on more than
        /// <see cref="Http11ResponseParser.Max1xxResponses"/> interim heads or input beyond
        /// <see cref="MaxLineBytes"/> / <see cref="MaxHeaderBytes"/> (per head).
        /// </exception>
        /// <remarks>
        /// Cancellation ends the call at once even when the platform read ignores the token and the
        /// disposal of its socket (#293): the pending read is abandoned with its pooled buffers (they
        /// are returned only after it ends) and its end disposes <paramref name="stream"/>.
        /// </remarks>
        public static Task<ConnectReply> ReadAsync(ReadAheadStream stream, CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            return AbandonableTask.WaitAsync(ReadCoreAsync(stream, ct), ct, stream);
        }

        private static async Task<ConnectReply> ReadCoreAsync(ReadAheadStream stream, CancellationToken ct)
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
                {
                    reader.UnreadRest();
                    return reply;
                }

                interimCount++;
                if (interimCount > Http11ResponseParser.Max1xxResponses)
                {
                    throw LimitFail(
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
        /// <see cref="UHttpErrorType.NetworkError"/> on EOF inside the body, invalid framing or any
        /// Transfer-Encoding; <see cref="UHttpErrorType.LimitExceeded"/> on a body larger than
        /// <see cref="MaxDrainBytes"/>.
        /// </exception>
        /// <remarks>Cancellation abandons a pending read as <see cref="ReadAsync"/> does (#293).</remarks>
        public static Task DrainBodyAsync(ReadAheadStream stream, ConnectReply reply, CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (reply == null)
                throw new ArgumentNullException(nameof(reply));
            if (reply.IsTunnelEstablished)
                return Task.CompletedTask;

            return AbandonableTask.WaitAsync(DrainBodyCoreAsync(stream, reply, ct), ct, stream);
        }

        private static async Task DrainBodyCoreAsync(ReadAheadStream stream, ConnectReply reply, CancellationToken ct)
        {
            // RFC 9112 section 6.3: Transfer-Encoding overrides Content-Length, so that length does not
            // delimit the body. CanRetryOnSameConnection refuses such a reply; the retry uses a new connection.
            if (reply.HasTransferCoding)
            {
                throw Fail(
                    Http11FailureKind.UnsupportedFraming,
                    "Proxy CONNECT response used an unsupported Transfer-Encoding. " +
                    "The connection cannot be safely reused.");
            }

            if (!reply.HasContentLength)
                return;

            const string drainLimitMessage = "Proxy CONNECT response body is too large to drain.";

            // Every value counts: a non-decimal or conflicting Content-Length fails (#624).
            if (!reply.TryGetContentLength(out var length))
                throw Fail("Proxy CONNECT response has an invalid Content-Length.");
            if (length > MaxDrainBytes)
                throw LimitFail(drainLimitMessage);
            if (length == 0)
                return;

            using var reader = new LineReader(stream, MaxDrainBytes, drainLimitMessage);
            await reader.SkipAsync((int)length, ct).ConfigureAwait(false);
        }

        // Every reply fault maps through the shared HTTP/1.1 mapping (#669): a LimitExceeded for a reply
        // over one of the reader's limits (#1729), else a NetworkError. The inner Http11ResponseException
        // carries the kind.
        private static readonly string HeaderBudgetMessage =
            "Proxy CONNECT response header block exceeded " + MaxHeaderBytes + " bytes.";

        private static UHttpException Fail(string message) =>
            Fail(Http11FailureKind.MalformedResponse, message);

        private static UHttpException LimitFail(string message) =>
            Fail(Http11FailureKind.LimitExceeded, message);

        private static UHttpException Fail(Http11FailureKind kind, string message) =>
            Http11Failure.ResponseFailure(kind, message);

        /// <summary>
        /// Block-buffered line reader over one reply. Owns a pooled line buffer and a pooled read block,
        /// returned on <see cref="Dispose"/>; every byte consumed is charged against <c>budget</c>, a byte
        /// that is only buffered is not. <see cref="UnreadRest"/> gives the buffered rest back.
        /// </summary>
        private sealed class LineReader : IDisposable
        {
            private readonly ReadAheadStream _stream;
            private readonly string _budgetMessage;
            private byte[] _line;
            private byte[] _block;
            private int _blockOffset;
            private int _blockCount;
            private int _budget;

            public LineReader(ReadAheadStream stream, int budget, string budgetMessage)
            {
                _stream = stream;
                _budget = budget;
                _budgetMessage = budgetMessage;
                _line = ByteArrayPool.Rent(MaxLineBytes);
            }

            /// <summary>
            /// Reads one line without its terminator. Returns null on EOF before the first byte of
            /// the line; EOF inside a line is an error. A bare CR (a CR not followed by LF) fails as
            /// MalformedResponse, the same verdict as the main HTTP/1.1 parser (RFC 9112 section 2.2
            /// allows rejecting it; #624).
            /// </summary>
            public async Task<string> ReadLineAsync(CancellationToken ct)
            {
                var count = 0;
                var pendingCr = false;

                while (true)
                {
                    if (_blockOffset == _blockCount)
                    {
                        // Never past the byte that breaks the nearer cap: an endless line or header
                        // block is not read further than a byte-wise reader would.
                        _block ??= ByteArrayPool.Rent(ReadBlockBytes);
                        var wanted = Math.Min(ReadBlockBytes, Math.Min(_budget, MaxLineBytes - count) + 1);
                        var read = await _stream.ReadAsync(_block, 0, wanted, ct).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            if (count == 0 && !pendingCr)
                                return null;
                            throw Fail("Proxy closed the connection in the middle of a CONNECT response line.");
                        }

                        _blockOffset = 0;
                        _blockCount = read;
                    }

                    Charge(1);
                    var b = _block[_blockOffset++];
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

            /// <summary>
            /// Gives the bytes read past the last line back to the stream: they belong to whoever reads
            /// next (the 407 drain, the next reply, the tunnel).
            /// </summary>
            public void UnreadRest()
            {
                _stream.Unread(new ReadOnlySpan<byte>(_block, _blockOffset, _blockCount - _blockOffset));
                _blockOffset = _blockCount;
            }

            /// <summary>
            /// Reads and discards exactly <paramref name="length"/> bytes, straight from the stream: not to
            /// be mixed with <see cref="ReadLineAsync"/> on one reader.
            /// </summary>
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
                var block = _block;
                _line = null;
                _block = null;
                if (line != null)
                    ByteArrayPool.Return(line);
                if (block != null)
                    ByteArrayPool.Return(block);
            }

            private void Charge(int bytes)
            {
                _budget -= bytes;
                if (_budget < 0)
                    throw LimitFail(_budgetMessage);
            }

            private void Append(ref int count, byte value)
            {
                if (count >= MaxLineBytes)
                    throw LimitFail("Proxy CONNECT response line exceeded " + MaxLineBytes + " bytes.");
                _line[count++] = value;
            }
        }
    }
}
