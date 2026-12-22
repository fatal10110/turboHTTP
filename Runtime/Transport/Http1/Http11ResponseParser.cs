#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// Parsed HTTP/1.1 response (internal to Transport assembly).
    /// </summary>
    internal class ParsedResponse
    {
        public int StatusCode { get; set; }
        public HttpHeaders Headers { get; set; }

        /// <summary>
        /// Contiguous body slice. Non-null only when <see cref="SegmentedBody"/> is null
        /// (fixed-length responses that fit in a single pooled rent).
        /// </summary>
        public ReadOnlyMemory<byte> Body { get; set; }

        /// <summary>
        /// Pool-ownership flag for the <see cref="Body"/> backing array.
        /// </summary>
        public bool BodyFromPool { get; set; }

        /// <summary>
        /// Segmented body for chunked and read-to-end responses. Owns pooled segment
        /// arrays; the consumer is responsible for disposal. When non-null, <see cref="Body"/>
        /// is <see cref="ReadOnlyMemory{T}.Empty"/> and <see cref="BodyFromPool"/> is false.
        /// </summary>
        public SegmentedBuffer SegmentedBody { get; set; }

        public bool KeepAlive { get; set; }

        public HttpHeaders Trailers { get; set; }

        /// <summary>
        /// Clears all fields so this instance can be safely returned to
        /// <see cref="ParsedResponsePool"/> and rented again for a new response.
        /// Returns any still-owned pooled buffers as a safety net in case the caller
        /// did not transfer or release them before returning the object to the pool.
        /// </summary>
        public void Reset()
        {
            ReleaseBodyBuffers();
            StatusCode = default;
            Headers = null;
            Trailers = null;
            KeepAlive = false;
        }

        internal void ReleaseBodyBuffers()
        {
            // Fixed-body responses currently wrap a direct ByteArrayPool rent in
            // ReadOnlyMemory<byte>, so TryGetArray succeeds here. If the storage model
            // changes in a future phase, this release path must be updated too.
            if (BodyFromPool &&
                MemoryMarshal.TryGetArray(Body, out ArraySegment<byte> bodySegment) &&
                bodySegment.Array != null)
            {
                ByteArrayPool.Return(bodySegment.Array);
            }

            SegmentedBody?.Dispose();
            Body = default;
            BodyFromPool = false;
            SegmentedBody = null;
        }

        internal IEnumerable<ReadOnlyMemory<byte>> EnumerateBodySegments()
        {
            if (SegmentedBody != null)
            {
                var sequence = SegmentedBody.AsSequence();
                var enumerator = sequence.GetEnumerator();
                while (enumerator.MoveNext())
                    yield return enumerator.Current;

                yield break;
            }

            if (!Body.IsEmpty)
                yield return Body;
        }
    }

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
        internal const int MaxHeaderLineLength = 8192;
        internal const int MaxTotalTrailerBytes = 32 * 1024;
        /// <summary>
        /// Byte budget of one response head: the status line and every field line, each charged its
        /// length plus a CRLF whatever terminator it used (#647). The budget is per head: each 1xx
        /// interim head gets a fresh one. At most <see cref="Max1xxResponses"/> interim heads are read,
        /// so the heads of one response total at most (Max1xxResponses + 1) times this, and only one
        /// head's fields are held at a time.
        /// </summary>
        private const int MaxTotalHeaderBytes = 102400; // 100KB

        /// <summary>
        /// Most field lines one response head may carry (#647), with the per-head scope of
        /// <see cref="MaxTotalHeaderBytes"/>. Bounds the parsed field list, not only its bytes:
        /// minimal "a:" lines would otherwise fit tens of thousands of fields in the byte budget.
        /// </summary>
        internal const int MaxHeaderFieldCount = 512;

        internal const string InvalidChunkSizeMessage = "Invalid chunk size";
        private const int MaxResponseBodySize = 100 * 1024 * 1024; // 100MB, buffered parse paths only
        internal const int Max1xxResponses = 10;

        /// <summary>
        /// Most empty lines skipped before a status line (RFC 9112 Section 2.2 asks a recipient to
        /// ignore at least one, #646); one more fails the head as malformed, so a stream of CRLFs
        /// cannot hold the read loop.
        /// </summary>
        internal const int MaxLeadingEmptyLines = 4;

        /// <summary>Message of <see cref="Http11FailureKind.ClosedBeforeStatusLine"/>: the peer closed before any response.</summary>
        internal const string ClosedBeforeStatusLineMessage = "Connection closed before the HTTP status line";
        private const string Http10Version = "HTTP/1.0";
        private const string Http11Version = "HTTP/1.1";

        /// <summary>
        /// Parse an HTTP/1.1 response from the stream.
        /// </summary>
        /// <param name="stream">The network stream to read from.</param>
        /// <param name="requestMethod">The HTTP method of the originating request (needed for HEAD handling).</param>
        /// <param name="ct">Cancellation token.</param>
        public static async Task<ParsedResponse> ParseAsync(
            Stream stream, HttpMethod requestMethod, CancellationToken ct)
        {
            using var head = await ParseHeadAsync(stream, requestMethod, ct).ConfigureAwait(false);
            return await CompleteBufferedResponseAsync(head, ct).ConfigureAwait(false);
        }

        internal static async Task<ParsedResponseHead> ParseHeadAsync(
            Stream stream,
            HttpMethod requestMethod,
            CancellationToken ct,
            RequestContext context = null)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            BufferedStreamReader reader = null;
            ParsedResponseHead head = null;
            try
            {
                reader = new BufferedStreamReader(stream);
                head = await ParseHeadAsync(reader, requestMethod, ct, context).ConfigureAwait(false);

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
            int initialInterim1xxCount = 0)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));

            var head = new ParsedResponseHead(reader);
            int interim1xxCount = initialInterim1xxCount;
            while (true)
            {
                await ParseNextHeadAsync(head, requestMethod, ct, context).ConfigureAwait(false);
                if (!head.IsInterim)
                {
                    reader.BeginBody();
                    return head;
                }

                interim1xxCount++;
                if (interim1xxCount > Max1xxResponses)
                    throw Http11ResponseException.Malformed("Too many 1xx interim responses");
            }
        }

        /// <summary>
        /// Reads the next head, interim or final, from the head's reader into <paramref name="head"/>. Its
        /// values are set together once the whole head is valid. The caller ends the head phase
        /// (<see cref="BufferedStreamReader.BeginBody"/>) when it accepts the head as final.
        /// </summary>
        internal static async Task ParseNextHeadAsync(
            ParsedResponseHead head,
            HttpMethod requestMethod,
            CancellationToken ct,
            RequestContext context = null)
        {
            if (head == null)
                throw new ArgumentNullException(nameof(head));

            var reader = head.Reader;
            var scratch = HeaderParseScratchPool.Rent();
            try
            {
                // RFC 9112 Section 2.2: empty lines before the start-line are ignored, at most
                // MaxLeadingEmptyLines of them (#646). A stream that ends here sent no byte other than
                // those CRLFs: no response started, so it is not a truncated message, and the kind, not
                // the message, makes RawSocketTransport retry it as a stale reused connection
                // (RFC 9112 Section 9.3.1, #669).
                int leadingEmptyLines = 0;
                string statusLine;
                while (true)
                {
                    if (!await reader.EnsureBufferedAsync(ct).ConfigureAwait(false))
                    {
                        throw new Http11ResponseException(
                            Http11FailureKind.ClosedBeforeStatusLine,
                            ClosedBeforeStatusLineMessage);
                    }

                    statusLine = await reader.ReadLineAsync(ct, MaxHeaderLineLength).ConfigureAwait(false);
                    if (statusLine.Length != 0)
                        break;

                    if (++leadingEmptyLines > MaxLeadingEmptyLines)
                        throw Http11ResponseException.Malformed("Too many empty lines before the HTTP status line");
                }

                ParseStatusLine(statusLine, out var httpVersion, out var statusCode);

                scratch.RawHeaders.Clear();
                // #647: the status line and every field line are charged their bytes plus CRLF, and
                // a line past either cap fails before it is parsed or stored. Skipped leading empty
                // lines and obs-fold continuation lines are charged too.
                int totalHeaderBytes = (leadingEmptyLines * 2) + statusLine.Length + 2;

                // RFC 9112 Section 5.2: a user agent replaces each obs-fold with SP before
                // interpreting the message (#651). The field being read stays pending until the next
                // field line or the end of the head, so a continuation line joins its value before
                // anything (framing included) reads it. A continuation never creates a field and is
                // not counted against MaxHeaderFieldCount; its bytes are.
                string pendingName = null;
                string pendingValue = null;
                StringBuilder foldedValue = null;
                bool pendingFolded = false;
                while (true)
                {
                    var line = await reader.ReadLineAsync(ct, MaxHeaderLineLength).ConfigureAwait(false);
                    if (line.Length == 0)
                        break;

                    totalHeaderBytes += line.Length + 2;
                    if (totalHeaderBytes > MaxTotalHeaderBytes)
                        throw Http11ResponseException.Malformed("Response headers exceed maximum size");

                    if (HttpFieldSyntax.IsOws(line[0]))
                    {
                        // RFC 9112 Section 2.2: whitespace between the start-line and the first
                        // field line is invalid; it is not a fold of anything.
                        if (pendingName == null)
                        {
                            throw Http11ResponseException.Malformed(
                                "Whitespace-led line before the first response header field");
                        }

                        if (!pendingFolded)
                        {
                            foldedValue ??= new StringBuilder();
                            foldedValue.Clear();
                            foldedValue.Append(pendingValue);
                            pendingFolded = true;
                        }

                        AppendObsFoldContinuation(foldedValue, line);
                        continue;
                    }

                    if (pendingName != null)
                    {
                        AddResponseHeader(scratch.RawHeaders, pendingName, pendingValue, pendingFolded ? foldedValue : null);
                        pendingFolded = false;
                    }

                    if (scratch.RawHeaders.Count >= MaxHeaderFieldCount)
                        throw Http11ResponseException.Malformed("Response header field count exceeds maximum");

                    ParseResponseHeaderLine(line, out pendingName, out pendingValue);
                }

                if (pendingName != null)
                    AddResponseHeader(scratch.RawHeaders, pendingName, pendingValue, pendingFolded ? foldedValue : null);

                var headers = new HttpHeaders();
                foreach (var (n, v) in scratch.RawHeaders)
                    headers.Add(n, v);

                bool isHttp10 = string.Equals(httpVersion, Http10Version, StringComparison.Ordinal);
                RecordDualFraming(headers, context);
                var framing = DetermineBodyKind(requestMethod, statusCode, isHttp10, headers);
                if (framing.DiscardsContentLength)
                    headers.Remove("Content-Length");

                bool keepAlive = IsKeepAlive(httpVersion, headers);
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
            finally
            {
                HeaderParseScratchPool.Return(scratch);
            }
        }

        internal static async Task<ParsedResponse> CompleteBufferedResponseAsync(
            ParsedResponseHead head,
            CancellationToken ct)
        {
            if (head == null)
                throw new ArgumentNullException(nameof(head));

            ParsedResponse parsedResult = null;
            try
            {
                parsedResult = ParsedResponsePool.Rent();
                var bodyResult = await ReadBufferedBodyAsync(head, ct).ConfigureAwait(false);
                parsedResult.StatusCode = head.StatusCode;
                parsedResult.Headers = head.Headers;
                parsedResult.Body = bodyResult.Body;
                parsedResult.BodyFromPool = bodyResult.BodyFromPool;
                parsedResult.SegmentedBody = bodyResult.SegmentedBody;
                parsedResult.Trailers = bodyResult.Trailers;
                parsedResult.KeepAlive = head.KeepAlive;

                var toReturn = parsedResult;
                parsedResult = null;
                return toReturn;
            }
            finally
            {
                if (parsedResult != null)
                    ParsedResponsePool.Return(parsedResult);
            }
        }

        private static async Task<(
            ReadOnlyMemory<byte> Body,
            bool BodyFromPool,
            SegmentedBuffer SegmentedBody,
            HttpHeaders Trailers)>
            ReadBufferedBodyAsync(
            ParsedResponseHead head,
            CancellationToken ct)
        {
            switch (head.BodyKind)
            {
                case Http11ResponseBodyKind.Empty:
                    return (ReadOnlyMemory<byte>.Empty, false, null, HttpHeaders.Empty);

                case Http11ResponseBodyKind.Chunked:
                    var chunkedBody = await ReadChunkedBodyAsync(head.Reader, ct).ConfigureAwait(false);
                    return (
                        ReadOnlyMemory<byte>.Empty,
                        false,
                        chunkedBody.Body,
                        chunkedBody.Trailers);

                case Http11ResponseBodyKind.ContentLength:
                    if (head.ContentLength.GetValueOrDefault() == 0)
                        return (ReadOnlyMemory<byte>.Empty, false, null, HttpHeaders.Empty);
                    if (head.ContentLength.Value > MaxResponseBodySize)
                        throw new IOException("Response body exceeds maximum size");

                    var fixedBody = await ReadFixedBodyAsync(
                            head.Reader,
                            checked((int)head.ContentLength.Value),
                            ct)
                        .ConfigureAwait(false);
                    return (fixedBody.Body, fixedBody.BodyFromPool, null, HttpHeaders.Empty);

                case Http11ResponseBodyKind.ReadToEnd:
                    return (
                        ReadOnlyMemory<byte>.Empty,
                        false,
                        await ReadToEndAsync(head.Reader, ct).ConfigureAwait(false),
                        HttpHeaders.Empty);

                default:
                    throw new InvalidOperationException($"Unsupported HTTP/1.1 body kind: {head.BodyKind}");
            }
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
            var transferEncodingValues = headers.GetValues("Transfer-Encoding");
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
        private static TransferCodingKind ClassifyTransferEncoding(IReadOnlyList<string> values)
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
            switch (HttpFieldList.ParseContentLength(headers.GetValues("Content-Length"), out contentLength))
            {
                case ContentLengthParseResult.Absent:
                    contentLength = 0;
                    return false;
                case ContentLengthParseResult.Valid:
                    // No size cap here: the head also frames streamed bodies, which never accumulate. The
                    // buffered paths below cap what they collect.
                    return true;
                case ContentLengthParseResult.Conflicting:
                    throw Http11ResponseException.Malformed("Conflicting Content-Length values");
                default:
                    throw Http11ResponseException.Malformed("Invalid Content-Length value");
            }
        }

        private static bool IsKeepAlive(string httpVersion, HttpHeaders headers)
        {
            bool sawKeepAliveToken = false;
            var options = new HttpFieldListTokenizer(headers.GetValues("Connection"));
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

            // HTTP/1.1 defaults to keep-alive; HTTP/1.0 defaults to close. ParseStatusLine only
            // admits exactly "HTTP/1.0" or "HTTP/1.1" (RFC 9112 Section 2.3).
            return string.Equals(httpVersion, Http11Version, StringComparison.Ordinal);
        }

        // The status-line rule is shared with the WebSocket handshake (#1153): RFC 9112 Section 2.3
        // HTTP-version (exactly HTTP/1.0, or HTTP/1.1..HTTP/1.9 processed as HTTP/1.1 per RFC 9110
        // Section 2.5) and a three-digit status code.
        private static void ParseStatusLine(string statusLine, out string httpVersion, out int statusCode)
        {
            if (!HttpResponseHeadReader.TryParseStatusLine(statusLine.AsSpan(), out bool isHttp10, out statusCode, out _, out var error))
                throw Http11ResponseException.Malformed(error);

            httpVersion = isHttp10 ? Http10Version : Http11Version;
        }

        /// <summary>
        /// Parses one response header field line (RFC 9112 Section 5) and rejects it unless
        /// <see cref="ResponseFieldValidator"/> accepts it. A header field is never dropped.
        /// </summary>
        private static void ParseResponseHeaderLine(string line, out string name, out string value)
        {
            ParseFieldLine(line, ResponseFieldSection.Header, out name, out value);
            if (ResponseFieldValidator.Validate(name, value, ResponseFieldProtocol.Http11,
                    ResponseFieldSection.Header, out var reason) != ResponseFieldVerdict.Accept)
            {
                throw Http11ResponseException.Malformed("Response header " + reason);
            }
        }

        /// <summary>
        /// Appends one obs-fold continuation line to a field value: the fold becomes one SP and the
        /// line's surrounding OWS is dropped (RFC 9112 Section 5.2). A whitespace-only line adds nothing.
        /// </summary>
        private static void AppendObsFoldContinuation(StringBuilder value, string line)
        {
            var continuation = HttpFieldSyntax.TrimOws(line.AsSpan());
            if (continuation.Length == 0)
                return;

            if (value.Length != 0)
                value.Append(' ');
            value.Append(continuation);
        }

        /// <summary>
        /// Adds one parsed header field. A field joined from obs-fold continuation lines
        /// (<paramref name="foldedValue"/> non-null) is validated again as a whole, since its
        /// continuation text was never checked (RFC 9112 Section 5.2, #651).
        /// </summary>
        private static void AddResponseHeader(
            List<(string Name, string Value)> rawHeaders,
            string name,
            string value,
            StringBuilder foldedValue)
        {
            if (foldedValue != null)
            {
                value = foldedValue.ToString();
                if (ResponseFieldValidator.Validate(name, value, ResponseFieldProtocol.Http11,
                        ResponseFieldSection.Header, out var reason) != ResponseFieldVerdict.Accept)
                {
                    throw Http11ResponseException.Malformed("Response header " + reason);
                }
            }

            rawHeaders.Add((name, value));
        }

        /// <summary>
        /// Splits one header or trailer field line. One rule covers both sections (RFC 9112
        /// Sections 5 and 7.1.2, #888): they share the field-line grammar, so a malformed line fails
        /// the response with <see cref="Http11FailureKind.MalformedResponse"/> in either section,
        /// never skipped: a missing colon, an empty name, whitespace between name and colon
        /// (Section 5.1). Both sections unfold obs-fold continuation lines into the previous field
        /// before they reach here (Section 5.2: headers #651, trailers #1430), and both reject a
        /// whitespace-led line that has no field to continue (Section 2.2), so a whitespace-led line
        /// reaching here is rejected as well. The value has its OWS removed. Name and value rules
        /// are <see cref="ResponseFieldValidator"/>'s; the only difference between the sections is
        /// its verdict for a well-formed prohibited trailer (dropped, never a header). Messages
        /// never echo the line.
        /// </summary>
        private static void ParseFieldLine(string line, ResponseFieldSection section, out string name, out string value)
        {
            // The grammar is shared with the WebSocket handshake (HttpFieldSyntax, #1153).
            if (!HttpFieldSyntax.TrySplitFieldLine(line.AsSpan(), section == ResponseFieldSection.Trailer,
                    out name, out value, out var error))
            {
                throw Http11ResponseException.Malformed(error);
            }
        }

        /// <summary>
        /// Parses one trailer field line into <paramref name="trailers"/>. A malformed line throws
        /// <see cref="Http11FailureKind.MalformedResponse"/> exactly as in the header section; a
        /// well-formed prohibited trailer is dropped (<see cref="ResponseFieldValidator"/>).
        /// Returns true when the field was kept.
        /// </summary>
        internal static bool AddResponseTrailer(HttpHeaders trailers, string line)
        {
            if (trailers == null)
                throw new ArgumentNullException(nameof(trailers));

            ParseFieldLine(line, ResponseFieldSection.Trailer, out var name, out var value);
            return AddResponseTrailerField(trailers, name, value);
        }

        private static bool AddResponseTrailerField(HttpHeaders trailers, string name, string value)
        {
            switch (ResponseFieldValidator.Validate(name, value, ResponseFieldProtocol.Http11,
                        ResponseFieldSection.Trailer, out var reason))
            {
                case ResponseFieldVerdict.Accept:
                    trailers.Add(name, value);
                    return true;
                case ResponseFieldVerdict.Drop:
                    return false;
                default:
                    throw Http11ResponseException.Malformed("Response trailer " + reason);
            }
        }

        /// <summary>
        /// The trailer section of one chunked response (RFC 9112 Section 7.1.2), shared by the
        /// buffered parser and <see cref="Http11BodyDecoder"/>. Trailer field lines follow the header
        /// rules: an obs-fold continuation line is joined to the previous trailer with SP before the
        /// value is validated (Section 5.2, #1430), so it never creates a field, and it is not counted
        /// against <see cref="MaxHeaderFieldCount"/>; every line's bytes plus CRLF count against
        /// <see cref="MaxTotalTrailerBytes"/> (#647). A continuation with no previous trailer is
        /// rejected. A prohibited trailer is dropped together with its continuation lines. A mutable
        /// struct owned by the one reading flow; an empty section allocates nothing.
        /// </summary>
        internal struct ResponseTrailerSection
        {
            private HttpHeaders _trailers;
            private int _totalBytes;
            private int _fieldCount;
            private string _pendingName;
            private string _pendingValue;
            private StringBuilder _foldedValue;
            private bool _pendingFolded;

            /// <summary>Adds one trailer line (CRLF removed); the empty line ending the section is the caller's.</summary>
            internal void AddLine(string line)
            {
                if (string.IsNullOrEmpty(line))
                    throw new ArgumentException("A trailer line is never empty.", nameof(line));

                _totalBytes += line.Length + 2;
                if (_totalBytes > MaxTotalTrailerBytes)
                    throw Http11ResponseException.Malformed("Response trailers exceed maximum size");

                if (HttpFieldSyntax.IsOws(line[0]))
                {
                    // RFC 9112 Section 5.2: an obs-fold continues the previous field; with no
                    // previous trailer it continues nothing and is invalid (as in Section 2.2).
                    if (_pendingName == null)
                    {
                        throw Http11ResponseException.Malformed(
                            "Whitespace-led line before the first response trailer field");
                    }

                    if (!_pendingFolded)
                    {
                        _foldedValue ??= new StringBuilder();
                        _foldedValue.Clear();
                        _foldedValue.Append(_pendingValue);
                        _pendingFolded = true;
                    }

                    AppendObsFoldContinuation(_foldedValue, line);
                    return;
                }

                FlushPending();
                if (++_fieldCount > MaxHeaderFieldCount)
                    throw Http11ResponseException.Malformed("Response trailer field count exceeds maximum");

                ParseFieldLine(line, ResponseFieldSection.Trailer, out _pendingName, out _pendingValue);
            }

            /// <summary>Ends the section (its empty line was read) and returns the kept trailers.</summary>
            internal HttpHeaders Complete()
            {
                FlushPending();
                return _trailers == null || _trailers.Count == 0
                    ? HttpHeaders.Empty
                    : _trailers;
            }

            // The joined value is validated as a whole: continuation text was never checked.
            private void FlushPending()
            {
                if (_pendingName == null)
                    return;

                var name = _pendingName;
                var value = _pendingFolded ? _foldedValue.ToString() : _pendingValue;
                _pendingName = null;
                _pendingValue = null;
                _pendingFolded = false;
                _trailers ??= new HttpHeaders();
                AddResponseTrailerField(_trailers, name, value);
            }
        }

        /// <summary>
        /// Parses a chunk-size line whose CRLF the caller has already checked and removed (the proxy
        /// CONNECT reply reader). Same rule as the body readers: RFC 9112 Section 7.1
        /// <c>chunk-size [ chunk-ext ]</c> and nothing else (<see cref="HttpFieldSyntax.TryParseChunkSizeLine(ReadOnlySpan{char}, out long)"/>, #661).
        /// The message never echoes the line (#650).
        /// </summary>
        internal static long ParseChunkSizeLine(string sizeLine)
        {
            if (sizeLine == null || !HttpFieldSyntax.TryParseChunkSizeLine(sizeLine.AsSpan(), out var chunkSize))
                throw Http11ResponseException.Malformed(InvalidChunkSizeMessage);

            return chunkSize;
        }

        /// <returns>
        /// A tuple containing the reassembled body (or <c>null</c> for an empty chunked body)
        /// and any parsed response trailers.
        /// </returns>
        private static async Task<(SegmentedBuffer Body, HttpHeaders Trailers)> ReadChunkedBodyAsync(
            BufferedStreamReader reader,
            CancellationToken ct)
        {
            long totalBodyBytes = 0;
            // Read 8KB at a time into a temporary rent; copy directly into the segmented buffer.
            byte[] readBuf = ByteArrayPool.Rent(8192);
            var segBuffer = new SegmentedBuffer();

            try
            {
                while (true)
                {
                    var chunkSize = await reader.ReadChunkSizeAsync(ct, maxLength: HttpFieldSyntax.MaxChunkSizeLineLength).ConfigureAwait(false);

                    if (chunkSize == 0)
                        break;

                    if (chunkSize > MaxResponseBodySize)
                        throw new IOException("Response body exceeds maximum size");

                    totalBodyBytes += chunkSize;
                    if (totalBodyBytes > MaxResponseBodySize)
                        throw new IOException("Response body exceeds maximum size");

                    if (chunkSize > int.MaxValue)
                        throw new IOException("Chunk size exceeds supported range");

                    int remaining = (int)chunkSize;
                    while (remaining > 0)
                    {
                        int toRead = Math.Min(remaining, readBuf.Length);
                        await reader.ReadExactAsync(readBuf, 0, toRead, ct).ConfigureAwait(false);
                        // Write directly into the segmented buffer — no contiguous copy amplification.
                        segBuffer.Write(new ReadOnlySpan<byte>(readBuf, 0, toRead));
                        remaining -= toRead;
                    }

                    // Read and validate trailing CRLF after chunk data (RFC 9112 Section 7.1)
                    await reader.ReadExpectedCrlfAsync(ct).ConfigureAwait(false);
                }

                var trailers = await ReadChunkedTrailersAsync(reader, ct).ConfigureAwait(false);

                if (segBuffer.IsEmpty)
                {
                    segBuffer.Dispose();
                    return (null, trailers);
                }

                return (segBuffer, trailers);
            }
            catch
            {
                segBuffer.Dispose();
                throw;
            }
            finally
            {
                ByteArrayPool.Return(readBuf);
            }
        }

        private static async Task<HttpHeaders> ReadChunkedTrailersAsync(
            BufferedStreamReader reader,
            CancellationToken ct)
        {
            // Caps, obs-fold unfolding and ResponseFieldValidator verdicts: ResponseTrailerSection.
            var section = default(ResponseTrailerSection);
            while (true)
            {
                // RFC 9112 Section 7.1: the trailer section ends with an empty line.
                var line = await reader.ReadLineAsync(ct, MaxHeaderLineLength).ConfigureAwait(false);
                if (line.Length == 0)
                    return section.Complete();

                section.AddLine(line);
            }
        }

        private static async Task<(ReadOnlyMemory<byte> Body, bool BodyFromPool)> ReadFixedBodyAsync(
            BufferedStreamReader reader,
            int length,
            CancellationToken ct)
        {
            if (length > MaxResponseBodySize)
                throw new IOException("Response body exceeds maximum size");

            var buffer = ByteArrayPool.Rent(length);
            try
            {
                await reader.ReadExactAsync(buffer, 0, length, ct).ConfigureAwait(false);
                return (new ReadOnlyMemory<byte>(buffer, 0, length), true);
            }
            catch
            {
                ByteArrayPool.Return(buffer);
                throw;
            }
        }

        /// <returns>
        /// A <see cref="SegmentedBuffer"/> containing the body, or <c>null</c> if the
        /// server closed the connection without sending any body bytes.
        /// Callers must check for null before use.
        /// </returns>
        private static async Task<SegmentedBuffer> ReadToEndAsync(
            BufferedStreamReader reader,
            CancellationToken ct)
        {
            byte[] readBuffer = ByteArrayPool.Rent(8192);
            var segBuffer = new SegmentedBuffer();
            long totalRead = 0;

            try
            {
                while (true)
                {
                    int read = await reader.ReadAsync(readBuffer, 0, readBuffer.Length, ct).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    totalRead += read;
                    if (totalRead > MaxResponseBodySize)
                        throw new IOException("Response body exceeds maximum size");

                    segBuffer.Write(new ReadOnlySpan<byte>(readBuffer, 0, read));
                }

                if (segBuffer.IsEmpty)
                {
                    segBuffer.Dispose();
                    return null;
                }

                return segBuffer;
            }
            catch
            {
                segBuffer.Dispose();
                throw;
            }
            finally
            {
                ByteArrayPool.Return(readBuffer);
            }
        }
    }
}
