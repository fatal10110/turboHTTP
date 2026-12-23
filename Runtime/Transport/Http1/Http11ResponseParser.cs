#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http1
{
    internal enum Http11ResponseBodyKind
    {
        Empty,
        Chunked,
        ContentLength,
        ReadToEnd
    }

    /// <summary>
    /// A response head and the reader positioned after it. <see cref="Http11ResponseParser.ParseNextHeadAsync"/>
    /// fills it, once per head it reads: an interim head is overwritten by the next one. Creating it does
    /// not change the reader's phase; whoever accepts the head as final calls
    /// <see cref="BufferedStreamReader.BeginBody"/>.
    /// </summary>
    internal sealed class ParsedResponseHead : IDisposable
    {
        private BufferedStreamReader _reader;

        internal ParsedResponseHead(BufferedStreamReader reader)
        {
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        }

        public int StatusCode { get; internal set; }

        /// <summary>
        /// True for a 1xx head another head follows. 101 is final: the connection changes protocol
        /// after it (RFC 9110 Section 15.2.2).
        /// </summary>
        internal bool IsInterim => StatusCode >= 100 && StatusCode < 200 && StatusCode != 101;

        public HttpHeaders Headers { get; internal set; }

        public bool KeepAlive { get; internal set; }

        /// <summary>
        /// True when the status line named HTTP/1.0 (RFC 9112 Section 2.3): the peer may not handle
        /// chunked requests (RFC 9112 Section 6.1), so the transport does not keep the connection (#627).
        /// </summary>
        internal bool IsHttp10 { get; set; }

        public Http11ResponseBodyKind BodyKind { get; internal set; }

        public long? ContentLength { get; internal set; }

        internal BufferedStreamReader Reader =>
            _reader ?? throw new ObjectDisposedException(nameof(ParsedResponseHead));

        internal BufferedStreamReader TransferReaderOwnership()
        {
            var reader = _reader;
            if (reader == null)
                throw new ObjectDisposedException(nameof(ParsedResponseHead));

            _reader = null;
            return reader;
        }

        public void Dispose()
        {
            var reader = _reader;
            _reader = null;
            reader?.Dispose();
        }
    }

    /// <summary>
    /// Parses HTTP/1.1 responses from a stream.
    /// </summary>
    internal static class Http11ResponseParser
    {
        /// <summary>
        /// Most field lines one response head may carry (#647), with the per-head scope of
        /// <see cref="StreamingOptions.MaxHttp11HeaderBytes"/>. Bounds the parsed field list, not only its bytes:
        /// minimal "a:" lines would otherwise fit tens of thousands of fields in the byte budget.
        /// </summary>
        internal const int MaxHeaderFieldCount = 512;

        internal const string InvalidChunkSizeMessage = "Invalid chunk size";

        /// <summary>
        /// Most interim 1xx heads read before a final one where no option sets it: HTTP/2 responses and
        /// CONNECT replies. HTTP/1.1 responses use <see cref="StreamingOptions.MaxHttp11InterimResponses"/>.
        /// </summary>
        internal const int Max1xxResponses = StreamingOptions.DefaultMaxHttp11InterimResponses;

        /// <summary>
        /// Most empty lines skipped before a status line (RFC 9112 Section 2.2 asks a recipient to
        /// ignore at least one, #646); one more fails the head as malformed, so a stream of CRLFs
        /// cannot hold the read loop.
        /// </summary>
        internal const int MaxLeadingEmptyLines = 4;

        /// <summary>Message of <see cref="Http11FailureKind.ClosedBeforeStatusLine"/>: the peer closed before any response.</summary>
        internal const string ClosedBeforeStatusLineMessage = "Connection closed before the HTTP status line";

        // Room for the fields of a head that is not buffered whole, so their number is not known yet.
        private const int DefaultHeaderFieldCapacity = 16;

        // A longer status line, always a long reason phrase or a malformed one, is widened on the heap.
        private const int MaxStackStatusLineChars = 256;

        // Cached: a method group conversion allocates a delegate per call in C# 9.
        private static readonly BufferedStreamReader.LineParser<StatusLine> s_parseStatusLine = ParseStatusLine;

        /// <summary>
        /// Reads the final response head from <paramref name="stream"/>, skipping interim 1xx heads. The
        /// returned head owns a reader positioned at the body; <see cref="Http11ResponseBodySource"/>
        /// takes the reader over and decodes the body. <paramref name="options"/> sets the head limits
        /// (#644); null applies their defaults.
        /// </summary>
        internal static async Task<ParsedResponseHead> ParseHeadAsync(
            Stream stream,
            HttpMethod requestMethod,
            CancellationToken ct,
            RequestContext context = null,
            StreamingOptions options = null)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            BufferedStreamReader reader = null;
            ParsedResponseHead head = null;
            try
            {
                reader = new BufferedStreamReader(stream);
                head = await ParseHeadAsync(reader, requestMethod, ct, context, options: options)
                    .ConfigureAwait(false);

                reader = null;
                var toReturn = head;
                head = null;
                return toReturn;
            }
            finally
            {
                head?.Dispose();
                reader?.Dispose();
            }
        }

        internal static async Task<ParsedResponseHead> ParseHeadAsync(
            BufferedStreamReader reader,
            HttpMethod requestMethod,
            CancellationToken ct,
            RequestContext context = null,
            int initialInterim1xxCount = 0,
            StreamingOptions options = null)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));

            var head = new ParsedResponseHead(reader);
            int interim1xxCount = initialInterim1xxCount;
            while (true)
            {
                await ParseNextHeadAsync(head, requestMethod, ct, context, options).ConfigureAwait(false);
                if (!head.IsInterim)
                {
                    reader.BeginBody();
                    return head;
                }

                interim1xxCount = CountInterimResponse(interim1xxCount, options);
            }
        }

        /// <summary>
        /// Counts one more interim 1xx head; fails once the count passes
        /// <see cref="StreamingOptions.MaxHttp11InterimResponses"/>.
        /// </summary>
        internal static int CountInterimResponse(int interim1xxCount, StreamingOptions options)
        {
            interim1xxCount++;
            if (interim1xxCount > (options?.MaxHttp11InterimResponses ?? StreamingOptions.DefaultMaxHttp11InterimResponses))
                throw Http11ResponseException.LimitExceeded("Too many 1xx interim responses");

            return interim1xxCount;
        }

        /// <summary>
        /// Reads the next head, interim or final, from the head's reader into <paramref name="head"/>. Its
        /// values are set together once the whole head is valid. The caller ends the head phase
        /// (<see cref="BufferedStreamReader.BeginBody"/>) when it accepts the head as final. Each call has
        /// its own <see cref="StreamingOptions.MaxHttp11HeaderBytes"/> budget (#647), so the heads of one
        /// response total at most (MaxHttp11InterimResponses + 1) times that, and only one head's fields
        /// are held at a time.
        /// </summary>
        internal static async Task ParseNextHeadAsync(
            ParsedResponseHead head,
            HttpMethod requestMethod,
            CancellationToken ct,
            RequestContext context = null,
            StreamingOptions options = null)
        {
            if (head == null)
                throw new ArgumentNullException(nameof(head));

            int maxHeaderBytes = options?.MaxHttp11HeaderBytes ?? StreamingOptions.DefaultMaxHttp11HeaderBytes;
            // A line longer than the whole head may be fails while it is read, before it is buffered.
            int maxLineBytes = Math.Min(
                options?.MaxHttp11FieldLineBytes ?? StreamingOptions.DefaultMaxHttp11FieldLineBytes,
                maxHeaderBytes);
            var reader = head.Reader;

            // RFC 9112 Section 2.2: empty lines before the start-line are ignored, at most
            // MaxLeadingEmptyLines of them (#646). A stream that ends here sent no byte other than
            // those CRLFs: no response started, so it is not a truncated message, and the kind, not
            // the message, makes RawSocketTransport retry it as a stale reused connection
            // (RFC 9112 Section 9.3.1, #669).
            int leadingEmptyLines = 0;
            StatusLine statusLine;
            while (true)
            {
                if (!await reader.EnsureBufferedAsync(ct).ConfigureAwait(false))
                {
                    throw new Http11ResponseException(
                        Http11FailureKind.ClosedBeforeStatusLine,
                        ClosedBeforeStatusLineMessage);
                }

                statusLine = await reader.ReadLinesAsync(default, s_parseStatusLine, ct, maxLineBytes)
                    .ConfigureAwait(false);
                if (statusLine.Length != 0)
                    break;

                if (++leadingEmptyLines > MaxLeadingEmptyLines)
                    throw Http11ResponseException.Malformed("Too many empty lines before the HTTP status line");
            }

            // #647: the status line and every field line are charged their bytes plus CRLF, and
            // a line past either cap fails before it is parsed or stored. Skipped leading empty
            // lines and obs-fold continuation lines are charged too.
            int chargedBytes = (leadingEmptyLines * 2) + statusLine.Length + 2;
            if (chargedBytes > maxHeaderBytes)
                throw Http11ResponseException.LimitExceeded("Response headers exceed maximum size");

            // The collection is created only now, with the size the buffered bytes show, and filled
            // line by line (#645, #648).
            int fieldLines = reader.CountBufferedFieldLines(MaxHeaderFieldCount, out bool isWholeHead);
            var section = await ResponseFieldLines.ForHeaders(
                    new HttpHeaders(isWholeHead ? fieldLines : Math.Max(fieldLines, DefaultHeaderFieldCapacity)),
                    maxHeaderBytes,
                    chargedBytes)
                .ReadAsync(reader, ct, maxLineBytes)
                .ConfigureAwait(false);
            var headers = section.Complete();

            int statusCode = statusLine.StatusCode;
            bool isHttp10 = statusLine.IsHttp10;
            RecordDualFraming(headers, context);
            var framing = DetermineBodyKind(requestMethod, statusCode, isHttp10, headers);
            if (framing.DiscardsContentLength)
                headers.Remove("Content-Length");

            bool keepAlive = IsKeepAlive(isHttp10, headers);
            if (framing.Kind == Http11ResponseBodyKind.ReadToEnd || framing.IsFaulty)
                keepAlive = false;

            // RFC 9110 sec 15.2.2 / sec 7.8: after a 101 the connection speaks the protocol
            // named in Upgrade, so it can never carry another HTTP/1.1 request.
            if (statusCode == 101)
                keepAlive = false;

            head.StatusCode = statusCode;
            head.Headers = headers;
            head.KeepAlive = keepAlive;
            head.IsHttp10 = isHttp10;
            head.BodyKind = framing.Kind;
            head.ContentLength = framing.ContentLength;
        }

        /// <summary>The framing <see cref="DetermineBodyKind"/> decided for one response head.</summary>
        internal readonly struct BodyFraming
        {
            internal BodyFraming(
                Http11ResponseBodyKind kind,
                bool isFaulty,
                long? contentLength = null,
                bool discardsContentLength = false)
            {
                Kind = kind;
                IsFaulty = isFaulty;
                ContentLength = contentLength;
                DiscardsContentLength = discardsContentLength;
            }

            internal Http11ResponseBodyKind Kind { get; }

            /// <summary>
            /// True when the connection must be closed after the response even though the body itself is
            /// delimited: Transfer-Encoding together with Content-Length (RFC 9112 Section 6.1, 6.3
            /// item 3) or Transfer-Encoding in an HTTP/1.0 response (Section 6.1).
            /// </summary>
            internal bool IsFaulty { get; }

            /// <summary>The validated length of a <see cref="Http11ResponseBodyKind.ContentLength"/> body, else null.</summary>
            internal long? ContentLength { get; }

            /// <summary>
            /// True when a Content-Length was received that does not frame the body: it must be removed
            /// from the headers so callers never see it.
            /// </summary>
            internal bool DiscardsContentLength { get; }
        }

        // Before DetermineBodyKind, which throws for framing it refuses: the event covers that response too.
        private static void RecordDualFraming(HttpHeaders headers, RequestContext context)
        {
            if (context == null)
                return;

            var contentLength = headers.Get("Content-Length");
            if (contentLength == null || headers.Get("Transfer-Encoding") == null)
                return;

            context.RecordEvent(
                "Http11DualFramingHeaders",
                new Dictionary<string, object>
                {
                    ["transfer_encoding"] = string.Join(", ", headers.GetValues("Transfer-Encoding")),
                    ["content_length"] = contentLength
                });
        }

        /// <summary>
        /// Message body length per RFC 9112 Section 6.3 for a response. Pure: it only reads
        /// <paramref name="headers"/>, and the caller applies the decision.
        /// </summary>
        internal static BodyFraming DetermineBodyKind(
            HttpMethod requestMethod,
            int statusCode,
            bool isHttp10,
            HttpHeaders headers)
        {
            var transferEncodingValues = headers.GetFieldValues("Transfer-Encoding");
            bool hasTransferEncoding = transferEncodingValues.Count > 0;
            bool hasContentLength = headers.Get("Content-Length") != null;
            bool isFaulty = hasTransferEncoding && (isHttp10 || hasContentLength);

            if (requestMethod == HttpMethod.HEAD ||
                statusCode == 101 ||
                (statusCode >= 100 && statusCode < 200) ||
                statusCode == 204 ||
                statusCode == 304)
            {
                return new BodyFraming(Http11ResponseBodyKind.Empty, isFaulty);
            }

            if (!hasTransferEncoding)
            {
                return TryGetValidatedContentLength(headers, out var length)
                    ? new BodyFraming(Http11ResponseBodyKind.ContentLength, isFaulty, length)
                    : new BodyFraming(Http11ResponseBodyKind.ReadToEnd, isFaulty);
            }

            var transferCoding = ClassifyTransferEncoding(transferEncodingValues);
            if (isHttp10 && transferCoding == TransferCodingKind.IdentityOnly)
            {
                // RFC 9112 Section 6.1: an HTTP/1.0 message with Transfer-Encoding has faulty
                // framing "even if a Content-Length is present". With no coding to decode, the body
                // is delimited by connection close. A chunked final coding still frames the body
                // (Section 6.3 item 4, #649); IsFaulty closes the connection after either.
                return new BodyFraming(
                    Http11ResponseBodyKind.ReadToEnd, isFaulty, discardsContentLength: hasContentLength);
            }

            switch (transferCoding)
            {
                case TransferCodingKind.IdentityOnly:
                    // "identity" (RFC 2616, no transformation) is treated as absent; the
                    // connection still closes afterwards when Content-Length was also sent.
                    return TryGetValidatedContentLength(headers, out var identityLength)
                        ? new BodyFraming(Http11ResponseBodyKind.ContentLength, isFaulty, identityLength)
                        : new BodyFraming(Http11ResponseBodyKind.ReadToEnd, isFaulty);

                case TransferCodingKind.Chunked:
                    // RFC 9112 Section 6.3 item 3: Transfer-Encoding overrides Content-Length.
                    return new BodyFraming(
                        Http11ResponseBodyKind.Chunked, isFaulty, discardsContentLength: hasContentLength);

                default:
                    // Other transfer codings (gzip, deflate, ...) are never decoded here, and a
                    // final coding other than chunked would need read-to-close framing of
                    // still-encoded content: reject instead of returning undecoded bytes.
                    throw Http11ResponseException.UnsupportedFraming(
                        "Unsupported Transfer-Encoding: only 'chunked' (and 'identity') are supported.");
            }
        }

        private enum TransferCodingKind
        {
            IdentityOnly,
            Chunked,
            Unsupported
        }

        /// <summary>
        /// Classifies the transfer-coding list formed by every Transfer-Encoding field line in
        /// order (RFC 9110 Section 5.3 list combination). Only a list that is exactly
        /// "chunked" (ignoring "identity" members) is <see cref="TransferCodingKind.Chunked"/>.
        /// </summary>
        private static TransferCodingKind ClassifyTransferEncoding(HttpHeaders.FieldValues values)
        {
            int chunkedCount = 0;
            var codings = new HttpFieldListTokenizer(values);
            while (codings.MoveNext())
            {
                var token = codings.Current;
                if (token.Equals("identity".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!token.Equals("chunked".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return TransferCodingKind.Unsupported;

                // Chunked applied more than once is invalid (RFC 9112 Section 6.1).
                if (++chunkedCount > 1)
                    return TransferCodingKind.Unsupported;
            }

            return chunkedCount == 1 ? TransferCodingKind.Chunked : TransferCodingKind.IdentityOnly;
        }

        // The one Content-Length rule of this parser, the CONNECT reply reader and the WebSocket
        // handshake error body (#1376): every member of every line, identical values are one length
        // (RFC 9110 Section 8.6), anything else is unrecoverable framing (RFC 9112 Section 6.3 rule 5).
        private static bool TryGetValidatedContentLength(HttpHeaders headers, out long contentLength)
        {
            switch (HttpFieldList.ParseContentLength(headers.GetFieldValues("Content-Length"), out contentLength))
            {
                case ContentLengthParseResult.Absent:
                    contentLength = 0;
                    return false;
                case ContentLengthParseResult.Valid:
                    // No size cap here: the head also frames streamed bodies, which never accumulate. A
                    // buffered response is capped where it is collected (MaxBufferedResponseBodySize).
                    return true;
                case ContentLengthParseResult.Conflicting:
                    throw Http11ResponseException.Malformed("Conflicting Content-Length values");
                default:
                    throw Http11ResponseException.Malformed("Invalid Content-Length value");
            }
        }

        private static bool IsKeepAlive(bool isHttp10, HttpHeaders headers)
        {
            bool sawKeepAliveToken = false;
            var options = new HttpFieldListTokenizer(headers.GetFieldValues("Connection"));
            while (options.MoveNext())
            {
                var token = options.Current;
                if (token.Equals("close".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return false;

                if (token.Equals("keep-alive".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    sawKeepAliveToken = true;
            }

            if (sawKeepAliveToken)
                return true;

            // HTTP/1.1 defaults to keep-alive; HTTP/1.0 defaults to close (RFC 9112 Section 9.3).
            return !isHttp10;
        }

        // Length: the line's bytes without its terminator; 0 is an empty line and leaves the rest unset.
        private readonly struct StatusLine
        {
            internal StatusLine(int length, int statusCode, bool isHttp10)
            {
                Length = length;
                StatusCode = statusCode;
                IsHttp10 = isHttp10;
            }

            internal int Length { get; }

            internal int StatusCode { get; }

            internal bool IsHttp10 { get; }
        }

        // The status-line rule is shared with the WebSocket handshake (#1153): RFC 9112 Section 2.3
        // HTTP-version (exactly HTTP/1.0, or HTTP/1.1..HTTP/1.9 processed as HTTP/1.1 per RFC 9110
        // Section 2.5) and a three-digit status code. It reads chars, so the Latin-1 bytes are widened
        // on the stack; no string is made.
        private static bool ParseStatusLine(ref StatusLine result, byte[] source, int offset, int length, int maxLength)
        {
            int lineLength = BufferedStreamReader.GetTextLineLength(source, offset, length, maxLength);
            if (lineLength == 0)
                return true;

            Span<char> line = lineLength <= MaxStackStatusLineChars
                ? stackalloc char[MaxStackStatusLineChars]
                : new char[lineLength];
            line = line.Slice(0, lineLength);
            for (int i = 0; i < line.Length; i++)
                line[i] = (char)source[offset + i];

            if (!HttpResponseHeadReader.TryParseStatusLine(line, out bool isHttp10, out int statusCode, out _, out var error))
                throw Http11ResponseException.Malformed(error);

            result = new StatusLine(lineLength, statusCode, isHttp10);
            return true;
        }

        /// <summary>
        /// The field lines of one header section or of the trailer section of one chunked response (RFC 9112
        /// Sections 5 and 7.1.2), parsed from the reader's bytes and added to the collection one by one.
        /// One rule covers both sections (#888): a malformed line fails the response with
        /// <see cref="Http11FailureKind.MalformedResponse"/>, never skipped: a missing colon, an empty name,
        /// whitespace between name and colon (Section 5.1). Every line's bytes plus CRLF count against the
        /// byte limit of the section (#647, #644) and every field against <see cref="MaxHeaderFieldCount"/>.
        /// <para>RFC 9112 Section 5.2: a user agent replaces each obs-fold with SP before interpreting the
        /// message (headers #651, trailers #1430). The field being read stays pending until the next field
        /// line or the end of the section, so a continuation line joins its value before anything (framing
        /// included) reads it. A continuation never creates a field and is not counted as one; with no field
        /// to continue it is rejected (Section 2.2).</para>
        /// <para>Name and value rules are <see cref="ResponseFieldValidator"/>'s; the only difference between
        /// the sections is its verdict for a well-formed prohibited trailer: dropped, with its continuation
        /// lines. Messages never echo the line.</para>
        /// A mutable struct owned by the one reading flow; an empty trailer section allocates nothing.
        /// </summary>
        internal struct ResponseFieldLines
        {
            // Cached: a method group conversion allocates a delegate per call in C# 9.
            private static readonly BufferedStreamReader.LineParser<ResponseFieldLines> s_addLine = AddLine;

            private readonly ResponseFieldSection _section;
            private readonly int _maxTotalBytes;
            private HttpHeaders _fields;
            private int _totalBytes;
            private int _fieldCount;
            private string _pendingName;
            private string _pendingValue;
            private StringBuilder _foldedValue;
            private bool _pendingFolded;

            private ResponseFieldLines(
                ResponseFieldSection section,
                HttpHeaders fields,
                int maxTotalBytes,
                int chargedBytes)
                : this()
            {
                _section = section;
                _fields = fields;
                _maxTotalBytes = maxTotalBytes;
                _totalBytes = chargedBytes;
            }

            /// <summary>
            /// Header lines added to <paramref name="headers"/>; <paramref name="chargedBytes"/> of
            /// <paramref name="maxTotalBytes"/> are already used (the status line).
            /// </summary>
            internal static ResponseFieldLines ForHeaders(HttpHeaders headers, int maxTotalBytes, int chargedBytes) =>
                new ResponseFieldLines(ResponseFieldSection.Header, headers, maxTotalBytes, chargedBytes);

            /// <summary>Trailer lines; their collection is created with the first one.</summary>
            internal static ResponseFieldLines ForTrailers(int maxTotalBytes) =>
                new ResponseFieldLines(ResponseFieldSection.Trailer, null, maxTotalBytes, chargedBytes: 0);

            private bool IsTrailer => _section == ResponseFieldSection.Trailer;

            /// <summary>Reads the section up to and including its empty line; <see cref="Complete"/> the result.</summary>
            internal ValueTask<ResponseFieldLines> ReadAsync(
                BufferedStreamReader reader,
                CancellationToken ct,
                int maxLineBytes) =>
                reader.ReadLinesAsync(this, s_addLine, ct, maxLineBytes);

            /// <summary>Ends the section and returns its fields.</summary>
            internal HttpHeaders Complete()
            {
                FlushPending();
                return IsTrailer && (_fields == null || _fields.Count == 0)
                    ? HttpHeaders.Empty
                    : _fields;
            }

            private static bool AddLine(ref ResponseFieldLines section, byte[] source, int offset, int length, int maxLength)
            {
                int lineLength = BufferedStreamReader.GetTextLineLength(source, offset, length, maxLength);
                if (lineLength == 0)
                    return true;

                section.AddLine(source, offset, lineLength);
                return false;
            }

            private void AddLine(byte[] source, int offset, int length)
            {
                _totalBytes += length + 2;
                if (_totalBytes > _maxTotalBytes)
                {
                    throw Http11ResponseException.LimitExceeded(
                        IsTrailer ? "Response trailers exceed maximum size" : "Response headers exceed maximum size");
                }

                var line = new ReadOnlySpan<byte>(source, offset, length);
                if (HttpFieldSyntax.IsOws((char)line[0]))
                {
                    AddContinuation(line);
                    return;
                }

                FlushPending();
                if (++_fieldCount > MaxHeaderFieldCount)
                {
                    throw Http11ResponseException.LimitExceeded(
                        IsTrailer
                            ? "Response trailer field count exceeds maximum"
                            : "Response header field count exceeds maximum");
                }

                if (!HttpFieldSyntax.TrySplitFieldLineOctets(line, IsTrailer,
                        out int nameLength, out int valueStart, out int valueLength, out var error))
                {
                    throw Http11ResponseException.Malformed(error);
                }

                var name = Http11FieldNames.GetString(source, offset, nameLength);
                var value = valueLength == 0
                    ? string.Empty
                    : EncodingHelper.Latin1.GetString(source, offset + valueStart, valueLength);

                // A header fails on its own line. A trailer is validated once, when it is added.
                if (!IsTrailer)
                    Validate(name, value);

                _pendingName = name;
                _pendingValue = value;
            }

            // The fold becomes one SP and the line's surrounding OWS is dropped (RFC 9112 Section 5.2). A
            // whitespace-only line adds nothing.
            private void AddContinuation(ReadOnlySpan<byte> line)
            {
                if (_pendingName == null)
                {
                    throw Http11ResponseException.Malformed(
                        IsTrailer
                            ? "Whitespace-led line before the first response trailer field"
                            : "Whitespace-led line before the first response header field");
                }

                if (!_pendingFolded)
                {
                    _foldedValue ??= new StringBuilder();
                    _foldedValue.Clear();
                    _foldedValue.Append(_pendingValue);
                    _pendingFolded = true;
                }

                var continuation = HttpFieldSyntax.TrimOwsOctets(line);
                if (continuation.Length == 0)
                    return;

                if (_foldedValue.Length != 0)
                    _foldedValue.Append(' ');
                foreach (byte b in continuation)
                    _foldedValue.Append((char)b);
            }

            private void FlushPending()
            {
                if (_pendingName == null)
                    return;

                var name = _pendingName;
                var value = _pendingFolded ? _foldedValue.ToString() : _pendingValue;

                // A joined value is validated as a whole: continuation text was never checked.
                bool isKept = (!IsTrailer && !_pendingFolded) || Validate(name, value);
                _pendingName = null;
                _pendingValue = null;
                _pendingFolded = false;
                if (!isKept)
                    return;

                _fields ??= new HttpHeaders();
                _fields.Add(name, value);
            }

            // False: a well-formed prohibited trailer, which is dropped. A rejected field fails the response.
            private bool Validate(string name, string value)
            {
                switch (ResponseFieldValidator.Validate(name, value, ResponseFieldProtocol.Http11, _section, out var reason))
                {
                    case ResponseFieldVerdict.Accept:
                        return true;
                    case ResponseFieldVerdict.Drop:
                        return false;
                    default:
                        throw Http11ResponseException.Malformed(
                            (IsTrailer ? "Response trailer " : "Response header ") + reason);
                }
            }
        }
    }
}
