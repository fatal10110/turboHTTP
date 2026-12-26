using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// The bytes of one HTTP/1.1 response head read off a stream: the status line through the
    /// blank line that ends the header section, and the bytes the same reads returned past it.
    /// </summary>
    internal readonly struct HttpResponseHeadBytes
    {
        internal HttpResponseHeadBytes(byte[] head, byte[] trailing)
        {
            Head = head;
            Trailing = trailing;
        }

        /// <summary>Status line, field lines and the terminating blank line.</summary>
        internal byte[] Head { get; }

        /// <summary>Bytes read past the head (never null; usually empty).</summary>
        internal byte[] Trailing { get; }
    }

    /// <summary>
    /// Bounded reader and parser for an HTTP/1.1 response head (RFC 9112 Sections 2-5), shared by
    /// the transport and the WebSocket opening handshake, which may reference only Core (#1153).
    /// The status-line and field-line rules are the ones <c>Http11ResponseParser</c> applies:
    /// <see cref="TryParseStatusLine"/> and <see cref="TryParseHeaderField"/> (built on
    /// <see cref="HttpFieldSyntax"/>), so both stacks reject the same malformed heads.
    /// <list type="bullet">
    /// <item>Lines end at LF; one preceding CR is ignored (RFC 9112 Section 2.2).</item>
    /// <item>A line longer than <see cref="MaxLineBytes"/> (terminator excluded) fails, as in
    /// <c>Http11ResponseParser</c>; the whole head is capped by the caller's limit.</item>
    /// <item>Bytes are decoded as Latin-1, so obs-text reaches the field-value check intact
    /// (RFC 9110 Section 5.5).</item>
    /// <item>An obs-fold continuation line is joined to the previous field with SP before the
    /// value is checked, as <c>Http11ResponseParser</c> does (RFC 9112 Section 5.2, #1430); a
    /// whitespace-led line directly after the status line is invalid (Section 2.2).
    /// <see cref="TryParseHeaderField"/> alone still rejects any whitespace-led line, for callers
    /// that parse one line at a time.</item>
    /// <item>Error messages never echo a field line or value.</item>
    /// </list>
    /// </summary>
    internal static class HttpResponseHeadReader
    {
        /// <summary>Largest status or field line accepted, terminator excluded (same as the HTTP/1.1 parser).</summary>
        internal const int MaxLineBytes = 8192;

        private const int InitialBufferBytes = 4096;
        private const string LineTooLongMessage = "HTTP header line exceeds maximum length";

        /// <summary>
        /// Reads from <paramref name="stream"/> until the blank line that ends the header section.
        /// Reads are buffered: bytes the last read returned past the head are handed back in
        /// <see cref="HttpResponseHeadBytes.Trailing"/>. Never reads more than
        /// <paramref name="maxHeadBytes"/> bytes in total.
        /// </summary>
        /// <exception cref="IOException">
        /// EOF before the head ends, a line longer than <see cref="MaxLineBytes"/>, or a head
        /// longer than <paramref name="maxHeadBytes"/>.
        /// </exception>
        /// <remarks>
        /// Cancellation ends the call at once even when the platform read ignores the token
        /// (#226/#345): the pending read is abandoned with its pooled buffer (which goes to the GC,
        /// not the pool) and its end disposes <paramref name="stream"/>. The pooled buffer is
        /// otherwise returned on every path.
        /// </remarks>
        internal static async Task<HttpResponseHeadBytes> ReadAsync(Stream stream, int maxHeadBytes, CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (maxHeadBytes < 1)
                throw new ArgumentOutOfRangeException(nameof(maxHeadBytes), "Must be > 0.");

            var buffer = ByteArrayPool.Rent(Math.Min(maxHeadBytes, InitialBufferBytes));
            Task<int> abandonedRead = null;

            try
            {
                int total = 0;
                int lineStart = 0;
                while (true)
                {
                    if (total >= maxHeadBytes)
                        throw new IOException("Response header section exceeded " + maxHeadBytes + " bytes.");

                    if (total == buffer.Length)
                    {
                        // No read is pending here, so the old buffer can go back to the pool.
                        var larger = ByteArrayPool.Rent((int)Math.Min((long)buffer.Length * 2, maxHeadBytes));
                        Buffer.BlockCopy(buffer, 0, larger, 0, total);
                        ByteArrayPool.Return(buffer);
                        buffer = larger;
                    }

                    int toRead = Math.Min(buffer.Length, maxHeadBytes) - total;
                    var pending = stream.ReadAsync(buffer, total, toRead, ct);
                    int read;
                    if (!ct.CanBeCanceled || pending.IsCompleted)
                    {
                        read = await pending.ConfigureAwait(false);
                    }
                    else
                    {
                        // #226/#345: Mono and IL2CPP may never end a pending socket read after the token
                        // fired and the owner disposed the stream, so the token wins the race. The
                        // abandoned read keeps the buffer (see finally) and its end disposes the stream,
                        // which can no longer be read in order.
                        abandonedRead = pending;
                        read = await AbandonOnCancel.WaitAsync(pending, ct, stream).ConfigureAwait(false);
                        abandonedRead = null;
                    }

                    if (read == 0)
                        throw new IOException("Unexpected end of stream while reading the response header section.");

                    int scanFrom = total;
                    total += read;
                    for (int i = scanFrom; i < total; i++)
                    {
                        if (buffer[i] != (byte)'\n')
                            continue;

                        int lineEnd = i;
                        if (lineEnd > lineStart && buffer[lineEnd - 1] == (byte)'\r')
                            lineEnd--;

                        int lineLength = lineEnd - lineStart;
                        if (lineLength > MaxLineBytes)
                            throw new IOException(LineTooLongMessage);
                        if (lineLength == 0)
                            return Split(buffer, i + 1, total);

                        lineStart = i + 1;
                    }

                    // An open line may still end in CR LF: fail once its content alone is too long.
                    if (total - lineStart > MaxLineBytes + 1)
                        throw new IOException(LineTooLongMessage);
                }
            }
            finally
            {
                if (abandonedRead == null || abandonedRead.IsCompleted)
                    ByteArrayPool.Return(buffer);
                else
                    ByteArrayPool.Abandon(buffer);
            }
        }

        /// <summary>
        /// Parses a head returned by <see cref="ReadAsync"/>. On failure <paramref name="error"/>
        /// says why, and the outputs hold what was parsed before the fault (the status once the
        /// status line parsed).
        /// </summary>
        internal static bool TryParse(
            byte[] head,
            out int statusCode,
            out string reasonPhrase,
            out HttpHeaders headers,
            out string error)
        {
            statusCode = 0;
            reasonPhrase = string.Empty;
            headers = new HttpHeaders();
            error = null;

            if (head == null || head.Length == 0)
            {
                error = "Empty HTTP status line";
                return false;
            }

            var chars = ArrayPool<char>.Shared.Rent(head.Length);
            try
            {
                for (int i = 0; i < head.Length; i++)
                    chars[i] = (char)head[i];

                var text = new ReadOnlySpan<char>(chars, 0, head.Length);
                bool statusLineParsed = false;

                // RFC 9112 Section 5.2 (#1430): the field being read stays pending until the next
                // field line or the end of the head, so an obs-fold continuation joins its value (one
                // SP per fold, the line's OWS dropped) and never becomes a field of its own. Its bytes
                // were already charged to the caller's head cap by ReadAsync.
                string pendingName = null;
                string pendingValue = null;
                StringBuilder foldedValue = null;
                while (true)
                {
                    int lf = text.IndexOf('\n');
                    if (lf < 0)
                    {
                        error = "Response header section is not terminated by an empty line";
                        return false;
                    }

                    var line = text.Slice(0, lf);
                    text = text.Slice(lf + 1);
                    if (line.Length > 0 && line[line.Length - 1] == '\r')
                        line = line.Slice(0, line.Length - 1);

                    if (line.Length > MaxLineBytes)
                    {
                        error = LineTooLongMessage;
                        return false;
                    }

                    if (!statusLineParsed)
                    {
                        if (line.Length == 0)
                        {
                            error = "Empty HTTP status line";
                            return false;
                        }

                        if (!TryParseStatusLine(line, out _, out statusCode, out var reason, out error))
                            return false;

                        reasonPhrase = reason.ToString();
                        statusLineParsed = true;
                        continue;
                    }

                    if (line.Length == 0)
                        return pendingName == null || TryAddField(headers, pendingName, pendingValue, foldedValue, out error);

                    if (HttpFieldSyntax.IsOws(line[0]))
                    {
                        // RFC 9112 Section 2.2: whitespace between the status line and the first
                        // field line is invalid; it is not a fold of anything.
                        if (pendingName == null)
                        {
                            error = "Whitespace-led line before the first response header field";
                            return false;
                        }

                        if (foldedValue == null)
                            foldedValue = new StringBuilder(pendingValue);

                        var continuation = HttpFieldSyntax.TrimOws(line);
                        if (continuation.Length != 0)
                        {
                            if (foldedValue.Length != 0)
                                foldedValue.Append(' ');
                            foldedValue.Append(continuation);
                        }

                        continue;
                    }

                    if (pendingName != null)
                    {
                        if (!TryAddField(headers, pendingName, pendingValue, foldedValue, out error))
                            return false;
                        foldedValue = null;
                    }

                    if (!TryParseHeaderField(line, out pendingName, out pendingValue, out error))
                        return false;
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(chars);
            }
        }

        // Adds one parsed field. A value joined from obs-fold lines (foldedValue non-null) is checked
        // again as a whole: the continuation text was never checked (RFC 9112 Section 5.2).
        private static bool TryAddField(
            HttpHeaders headers,
            string name,
            string value,
            StringBuilder foldedValue,
            out string error)
        {
            error = null;
            if (foldedValue != null)
            {
                value = foldedValue.ToString();
                var reason = HttpFieldSyntax.GetFieldValueRejectReason(name, value);
                if (reason != null)
                {
                    error = "Response header " + reason;
                    return false;
                }
            }

            headers.Add(name, value);
            return true;
        }

        /// <summary>
        /// Parses a status line (RFC 9112 Section 4): HTTP-version SP status-code [SP reason].
        /// HTTP-version is case-sensitive (Section 2.3) and must be HTTP/1.x: exactly HTTP/1.0, or
        /// HTTP/1.1..HTTP/1.9, which is processed as HTTP/1.1 (RFC 9110 Section 2.5). The status
        /// code is three digits, 100-999.
        /// </summary>
        internal static bool TryParseStatusLine(
            ReadOnlySpan<char> line,
            out bool isHttp10,
            out int statusCode,
            out ReadOnlySpan<char> reasonPhrase,
            out string error)
        {
            isHttp10 = false;
            statusCode = 0;
            reasonPhrase = ReadOnlySpan<char>.Empty;
            error = null;

            int firstSpace = line.IndexOf(' ');
            if (firstSpace <= 0)
            {
                error = "Invalid HTTP status line";
                return false;
            }

            var version = line.Slice(0, firstSpace);
            if (version.SequenceEqual("HTTP/1.0".AsSpan()))
            {
                isHttp10 = true;
            }
            else if (!(version.Length == 8
                && version.StartsWith("HTTP/1.".AsSpan())
                && version[7] >= '1' && version[7] <= '9'))
            {
                error = "Invalid HTTP version in status line";
                return false;
            }

            var statusCodeSpan = line.Slice(firstSpace + 1);
            int secondSpace = statusCodeSpan.IndexOf(' ');
            if (secondSpace >= 0)
            {
                reasonPhrase = HttpFieldSyntax.TrimOws(statusCodeSpan.Slice(secondSpace + 1));
                statusCodeSpan = statusCodeSpan.Slice(0, secondSpace);
            }

            statusCodeSpan = HttpFieldSyntax.TrimOws(statusCodeSpan);
            if (!TryParseStatusCode(statusCodeSpan, out statusCode))
            {
                // Fixed text: the code is peer bytes and may hold control characters (#650).
                error = "Invalid HTTP status code";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Parses one header field line: the field-line grammar of
        /// <see cref="HttpFieldSyntax.TrySplitFieldLine"/>, then the received-field name and value
        /// rules (the HTTP/1.1 header-section verdict of the transport's ResponseFieldValidator).
        /// A header field is never dropped: any fault fails the head.
        /// </summary>
        internal static bool TryParseHeaderField(
            ReadOnlySpan<char> line,
            out string name,
            out string value,
            out string error)
        {
            if (!HttpFieldSyntax.TrySplitFieldLine(line, trailer: false, out name, out value, out error))
                return false;

            var reason = HttpFieldSyntax.GetFieldNameRejectReason(name, rejectUppercase: false)
                ?? HttpFieldSyntax.GetFieldValueRejectReason(name, value);
            if (reason != null)
            {
                error = "Response header " + reason;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Parses a status code (RFC 9110 Section 15): exactly three ASCII digits, 100-999, so a sign,
        /// whitespace, leading zero padding ("0200") or more digits fail. The one rule for the HTTP/1.1 status
        /// line and the HTTP/2 <c>:status</c> value (RFC 9113 Section 8.3.2). Three digits below 100 fail but
        /// are still returned: a failed WebSocket handshake reports them.
        /// </summary>
        internal static bool TryParseStatusCode(ReadOnlySpan<char> span, out int statusCode)
        {
            statusCode = 0;
            if (span.Length != 3)
                return false;

            int c0 = span[0] - '0';
            int c1 = span[1] - '0';
            int c2 = span[2] - '0';
            if ((uint)c0 > 9 || (uint)c1 > 9 || (uint)c2 > 9)
                return false;

            statusCode = (c0 * 100) + (c1 * 10) + c2;
            return statusCode >= 100 && statusCode <= 999;
        }

        private static HttpResponseHeadBytes Split(byte[] buffer, int headLength, int total)
        {
            var head = new byte[headLength];
            Buffer.BlockCopy(buffer, 0, head, 0, headLength);

            int trailingCount = total - headLength;
            if (trailingCount <= 0)
                return new HttpResponseHeadBytes(head, Array.Empty<byte>());

            var trailing = new byte[trailingCount];
            Buffer.BlockCopy(buffer, headLength, trailing, 0, trailingCount);
            return new HttpResponseHeadBytes(head, trailing);
        }
    }
}
