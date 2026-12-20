#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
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
        /// <summary>
        /// HTTP status code. May be cast from a non-standard int (e.g., 451, 425).
        /// Consumers should use integer range checks rather than enum comparisons.
        /// </summary>
        public HttpStatusCode StatusCode { get; set; }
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

    internal sealed class ParsedResponseHead : IDisposable
    {
        private Http11ResponseParser.BufferedStreamReader _reader;

        internal ParsedResponseHead(Http11ResponseParser.BufferedStreamReader reader)
        {
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _reader.MarkHeadComplete();
        }

        public HttpStatusCode StatusCode { get; internal set; }

        public HttpHeaders Headers { get; internal set; }

        public bool KeepAlive { get; internal set; }

        /// <summary>
        /// True when the status line named HTTP/1.0 (RFC 9112 Section 2.3): the peer may not handle
        /// chunked requests (RFC 9112 Section 6.1), so the transport does not keep the connection (#627).
        /// </summary>
        internal bool IsHttp10 { get; set; }

        public Http11ResponseBodyKind BodyKind { get; internal set; }

        public long? ContentLength { get; internal set; }

        internal Http11ResponseParser.BufferedStreamReader Reader =>
            _reader ?? throw new ObjectDisposedException(nameof(ParsedResponseHead));

        internal Http11ResponseParser.BufferedStreamReader TransferReaderOwnership()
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

        private const string InvalidChunkSizeMessage = "Invalid chunk size";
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

        internal readonly struct ParsedResponseHeadData
        {
            public ParsedResponseHeadData(
                HttpStatusCode statusCode,
                HttpHeaders headers,
                bool keepAlive,
                Http11ResponseBodyKind bodyKind,
                long? contentLength,
                bool isHttp10 = false)
            {
                StatusCode = statusCode;
                Headers = headers;
                KeepAlive = keepAlive;
                BodyKind = bodyKind;
                ContentLength = contentLength;
                IsHttp10 = isHttp10;
            }

            public bool IsHttp10 { get; }

            public HttpStatusCode StatusCode { get; }

            public HttpHeaders Headers { get; }

            public bool KeepAlive { get; }

            public Http11ResponseBodyKind BodyKind { get; }

            public long? ContentLength { get; }
        }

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

            int interim1xxCount = initialInterim1xxCount;
            while (true)
            {
                var data = await ParseNextHeadDataAsync(reader, requestMethod, ct, context)
                    .ConfigureAwait(false);
                var statusCode = (int)data.StatusCode;
                if (statusCode == 101 || statusCode < 100 || statusCode >= 200)
                    return CreateParsedResponseHead(reader, data);

                interim1xxCount++;
                if (interim1xxCount > Max1xxResponses)
                    throw Http11ResponseException.Malformed("Too many 1xx interim responses");
            }
        }

        internal static async Task<ParsedResponseHeadData> ParseNextHeadDataAsync(
            BufferedStreamReader reader,
            HttpMethod requestMethod,
            CancellationToken ct,
            RequestContext context = null)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));

            var scratch = HeaderParseScratchPool.Rent();
            try
            {
                // RFC 9112 Section 2.2: empty lines before the start-line are ignored, at most
                // MaxLeadingEmptyLines of them (#646). null = the peer closed before sending any byte
                // other than those CRLFs: no response started, so the kind, not the message, makes
                // RawSocketTransport retry it as a stale reused connection (RFC 9112 Section 9.3.1, #669).
                int leadingEmptyLines = 0;
                string statusLine;
                while (true)
                {
                    statusLine = await reader.ReadLineAsync(ct, MaxHeaderLineLength).ConfigureAwait(false);
                    if (statusLine == null)
                    {
                        throw new Http11ResponseException(
                            Http11FailureKind.ClosedBeforeStatusLine,
                            ClosedBeforeStatusLineMessage);
                    }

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
                    if (line == null)
                    {
                        // RFC 9112 Section 8: a head cut off before the empty line is incomplete.
                        throw new IOException("Unexpected end of stream in HTTP response headers");
                    }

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
                var bodyKind = DetermineBodyKind(
                    requestMethod,
                    statusCode,
                    isHttp10,
                    headers,
                    context,
                    out var contentLength,
                    out var faultyFraming);

                bool keepAlive = IsKeepAlive(httpVersion, headers);
                if (bodyKind == Http11ResponseBodyKind.ReadToEnd || faultyFraming)
                    keepAlive = false;

                // RFC 9110 sec 15.2.2 / sec 7.8: after a 101 the connection speaks the protocol
                // named in Upgrade, so it can never carry another HTTP/1.1 request.
                if (statusCode == 101)
                    keepAlive = false;

                return new ParsedResponseHeadData(
                    (HttpStatusCode)statusCode,
                    headers,
                    keepAlive,
                    bodyKind,
                    contentLength,
                    isHttp10);
            }
            finally
            {
                HeaderParseScratchPool.Return(scratch);
            }
        }

        internal static ParsedResponseHead CreateParsedResponseHead(
            BufferedStreamReader reader,
            ParsedResponseHeadData data)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));

            return new ParsedResponseHead(reader)
            {
                StatusCode = data.StatusCode,
                Headers = data.Headers,
                KeepAlive = data.KeepAlive,
                IsHttp10 = data.IsHttp10,
                BodyKind = data.BodyKind,
                ContentLength = data.ContentLength
            };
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

        /// <summary>
        /// Message body length per RFC 9112 Section 6.3 for a response.
        /// <paramref name="faultyFraming"/> is true when the connection must be closed after the
        /// response even though the body itself is delimited: Transfer-Encoding together with
        /// Content-Length (Section 6.1, 6.3 item 3) or Transfer-Encoding in an HTTP/1.0 response
        /// (Section 6.1). In both cases Content-Length is removed from <paramref name="headers"/>
        /// so callers never see a length that did not frame the body.
        /// </summary>
        private static Http11ResponseBodyKind DetermineBodyKind(
            HttpMethod requestMethod,
            int statusCode,
            bool isHttp10,
            HttpHeaders headers,
            RequestContext context,
            out long? contentLength,
            out bool faultyFraming)
        {
            contentLength = null;

            var transferEncodingValues = headers.GetValues("Transfer-Encoding");
            bool hasTransferEncoding = transferEncodingValues.Count > 0;
            bool hasContentLength = headers.Get("Content-Length") != null;
            faultyFraming = hasTransferEncoding && (isHttp10 || hasContentLength);

            if (hasTransferEncoding && hasContentLength)
            {
                context?.RecordEvent(
                    "Http11DualFramingHeaders",
                    new Dictionary<string, object>
                    {
                        ["transfer_encoding"] = string.Join(", ", transferEncodingValues),
                        ["content_length"] = headers.Get("Content-Length")
                    });
            }

            if (requestMethod == HttpMethod.HEAD ||
                statusCode == 101 ||
                (statusCode >= 100 && statusCode < 200) ||
                statusCode == 204 ||
                statusCode == 304)
            {
                return Http11ResponseBodyKind.Empty;
            }

            if (!hasTransferEncoding)
            {
                if (TryGetValidatedContentLength(headers, out var length))
                {
                    contentLength = length;
                    return Http11ResponseBodyKind.ContentLength;
                }

                return Http11ResponseBodyKind.ReadToEnd;
            }

            var transferCoding = ClassifyTransferEncoding(transferEncodingValues);
            if (isHttp10 && transferCoding == TransferCodingKind.IdentityOnly)
            {
                // RFC 9112 Section 6.1: an HTTP/1.0 message with Transfer-Encoding has faulty
                // framing "even if a Content-Length is present". With no coding to decode, the body
                // is delimited by connection close. A chunked final coding still frames the body
                // (Section 6.3 item 4, #649); faultyFraming closes the connection after either.
                if (hasContentLength)
                    headers.Remove("Content-Length");
                return Http11ResponseBodyKind.ReadToEnd;
            }

            switch (transferCoding)
            {
                case TransferCodingKind.IdentityOnly:
                    // "identity" (RFC 2616, no transformation) is treated as absent; the
                    // connection still closes afterwards when Content-Length was also sent.
                    if (TryGetValidatedContentLength(headers, out var identityLength))
                    {
                        contentLength = identityLength;
                        return Http11ResponseBodyKind.ContentLength;
                    }

                    return Http11ResponseBodyKind.ReadToEnd;

                case TransferCodingKind.Chunked:
                    // RFC 9112 Section 6.3 item 3: Transfer-Encoding overrides Content-Length.
                    if (hasContentLength)
                        headers.Remove("Content-Length");
                    return Http11ResponseBodyKind.Chunked;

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
            for (int i = 0; i < values.Count; i++)
            {
                var span = values[i].AsSpan();
                while (true)
                {
                    int comma = span.IndexOf(',');
                    var token = HttpFieldSyntax.TrimOws(comma >= 0 ? span.Slice(0, comma) : span);
                    if (!token.IsEmpty &&
                        !token.Equals("identity".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        if (!token.Equals("chunked".AsSpan(), StringComparison.OrdinalIgnoreCase))
                            return TransferCodingKind.Unsupported;

                        // Chunked applied more than once is invalid (RFC 9112 Section 6.1).
                        if (++chunkedCount > 1)
                            return TransferCodingKind.Unsupported;
                    }

                    if (comma < 0)
                        break;

                    span = span.Slice(comma + 1);
                }
            }

            return chunkedCount == 1 ? TransferCodingKind.Chunked : TransferCodingKind.IdentityOnly;
        }

        private static bool TryGetValidatedContentLength(HttpHeaders headers, out long contentLength)
        {
            contentLength = 0;
            var contentLengthStr = headers.Get("Content-Length");
            if (contentLengthStr == null)
                return false;

            var clValues = headers.GetValues("Content-Length");
            if (clValues.Count > 1)
            {
                for (int i = 1; i < clValues.Count; i++)
                {
                    // Values are already SP/HTAB-trimmed by ParseResponseHeaderLine.
                    if (!string.Equals(clValues[i], clValues[0], StringComparison.Ordinal))
                        throw Http11ResponseException.Malformed("Conflicting Content-Length values");
                }
            }

            if (!long.TryParse(contentLengthStr, NumberStyles.None,
                CultureInfo.InvariantCulture, out contentLength))
            {
                throw Http11ResponseException.Malformed("Invalid Content-Length value");
            }

            if (contentLength < 0)
                throw Http11ResponseException.Malformed("Negative Content-Length");

            // No size cap here: the head also frames streamed bodies, which never accumulate. The
            // buffered paths below cap what they collect.

            return true;
        }

        private static bool IsKeepAlive(string httpVersion, HttpHeaders headers)
        {
            bool sawKeepAliveToken = false;
            var connectionValues = headers.GetValues("Connection");
            for (int i = 0; i < connectionValues.Count; i++)
            {
                var value = connectionValues[i];
                if (string.IsNullOrWhiteSpace(value))
                    continue;

                var span = value.AsSpan();
                while (span.Length > 0)
                {
                    int comma = span.IndexOf(',');
                    var token = comma >= 0
                        ? HttpFieldSyntax.TrimOws(span.Slice(0, comma))
                        : HttpFieldSyntax.TrimOws(span);

                    if (!token.IsEmpty)
                    {
                        if (MemoryExtensions.Equals(
                            token,
                            "close".AsSpan(),
                            StringComparison.OrdinalIgnoreCase))
                            return false;

                        if (MemoryExtensions.Equals(
                            token,
                            "keep-alive".AsSpan(),
                            StringComparison.OrdinalIgnoreCase))
                            sawKeepAliveToken = true;
                    }

                    if (comma < 0)
                        break;

                    span = span.Slice(comma + 1);
                }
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
                var line = await reader.ReadLineAsync(ct, MaxHeaderLineLength).ConfigureAwait(false);
                if (line == null)
                {
                    // RFC 9112 Sections 7.1, 8: the trailer section ends with an empty line.
                    throw new IOException("Unexpected end of stream in HTTP response trailers");
                }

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

        internal sealed class BufferedStreamReader : IDisposable, IValueTaskSource<int>
        {
            private const int DefaultBufferSize = 4096;
            private const int MaxBodyReadBufferBytes = 64 * 1024;

            private const int BodyReadIdle = 0;
            private const int BodyReadPending = 1;
            private const int BodyReadAbandoned = 2;
            private const int BodyReadStarting = 3;

            private static readonly Action<object> s_abandonBodyRead =
                static state => ((BufferedStreamReader)state).AbandonBodyRead();

            private static readonly WaitCallback s_failAbandonedBodyRead =
                static state => ((BufferedStreamReader)state).FailAbandonedBodyRead();

            private readonly Stream _stream;
            private readonly byte[] _buffer;
            private int _start;
            private int _end;
            private int _disposed;
            private bool _headComplete;
            private Task<int> _raceRead;

            // Body phase (#345, #656): every pending body read is raced, without a per-read Task,
            // closure or TaskCompletionSource, against its token and against Dispose. This reader is
            // the IValueTaskSource of the race; the reading flow owns _bodyReadCore/_bodyReadAwaiter/
            // _bodyReadToken/_bodyReadRegistration from Idle->Starting until the read's completion,
            // and _bodyReadState (Interlocked) decides whether the read's completion, the token or
            // Dispose wins. Starting/Pending also mean "a read owns the reader": a second read is
            // refused (#639) and Dispose leaves the buffers to the GC (#656).
            private ManualResetValueTaskSourceCore<int> _bodyReadCore;
            private ConfiguredTaskAwaitable<int>.ConfiguredTaskAwaiter _bodyReadAwaiter;
            private CancellationToken _bodyReadToken;
            private CancellationTokenRegistration _bodyReadRegistration;
            private Action _onBodyReadCompleted;
            private int _bodyReadState;

            // Written by whichever of AbandonBodyRead/Dispose wins the Pending->Abandoned CAS, before it
            // queues FailAbandonedBodyRead (the queue publishes it).
            private bool _bodyReadAbandonedByDispose;

            // #369: the abandoned body read's entry in AbandonedSocketIo. Interlocked: AbandonBodyRead
            // (token callback) stores it, the read's completion swaps in Entry.Ended and ends it;
            // whichever of the two runs second ends the entry.
            private AbandonedSocketIo.Entry _abandonedBodyRead;

            // Reader-owned target for large body reads that can be abandoned: an abandoned read must
            // never write into caller memory (often a pooled buffer the caller returns on cancel).
            private byte[] _bodyBuffer;

            // #1176: reader methods running now (Interlocked), and whether the buffers were released
            // (Interlocked; Dispose or the last running method's exit releases them, once).
            private int _activeOperations;
            private int _buffersReleased;

            /// <summary>
            /// Test seam (#1176): runs inside <see cref="ReadAsync(Memory{byte}, CancellationToken)"/>
            /// after the operation entered and right before bytes already buffered are copied out.
            /// Null outside tests.
            /// </summary>
            internal Action BeforeBufferedCopyForTest;

            public BufferedStreamReader(Stream stream, int bufferSize = DefaultBufferSize)
            {
                _stream = stream ?? throw new ArgumentNullException(nameof(stream));
                if (bufferSize <= 0)
                    throw new ArgumentOutOfRangeException(nameof(bufferSize), bufferSize, "Must be > 0.");
                _buffer = ByteArrayPool.Rent(bufferSize);
            }

            /// <summary>
            /// True when bytes were read from the stream but not consumed yet. After a response whose
            /// length the framing defined, such bytes mean the connection state is unknown (RFC 9112
            /// Section 9.3), so it must not be reused (#643). Read it before <see cref="Dispose"/>.
            /// </summary>
            internal bool HasBufferedData => _end > _start;

            /// <summary>
            /// Releases the buffers. A body read still pending (#656) is failed with
            /// <see cref="ObjectDisposedException"/> at once, even when the platform never ends the
            /// socket read: it may still write into the reader's buffers, so they go to the GC instead
            /// of the pool, and its later end disposes the stream. Safe to call while another thread
            /// reads: while a reader method still runs (a buffered copy included, #1176) the pool
            /// return is left to that method's exit, so no method ever touches a returned buffer.
            /// The buffers are released exactly once.
            /// </summary>
            public void Dispose()
            {
                // Full fence: an operation that enters after this sees _disposed (EnterOperation), or
                // this sees its count below; a body read that starts after this sees _disposed, or
                // this sees its state.
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                bool abandon = TryAbandonBodyReadOnDispose();

                // A head read raced against its token (#293) and still pending may never end on Mono
                // or IL2CPP: its buffer goes to the GC now (as before #1176) rather than waiting for
                // the token or the socket. Decided once here: a race read that completes after this
                // check must not turn the release into a pool return while its method still copies.
                var raceRead = Volatile.Read(ref _raceRead);
                if (raceRead != null && !raceRead.IsCompleted)
                    abandon = true;

                // A buffer that goes to the GC is safe at once even while a method still reads it;
                // a pool return waits for the last running method (ExitOperation).
                if (abandon)
                    ReleaseBuffers(abandon: true);
                else if (Volatile.Read(ref _activeOperations) == 0)
                    ReleaseBuffers(abandon: false);
            }

            // Runs once, from Dispose or from the exit of the last operation that was running when
            // Dispose ran. Whoever loses the race does nothing.
            private void ReleaseBuffers(bool abandon)
            {
                if (Interlocked.Exchange(ref _buffersReleased, 1) != 0)
                    return;

                // A head read (#293) or body read (#345, #656) abandoned on cancellation or dispose may
                // still write into the reader's buffers: they go to the GC instead of the pool.
                var raceRead = _raceRead;
                if (abandon ||
                    (raceRead != null && !raceRead.IsCompleted) ||
                    Volatile.Read(ref _bodyReadState) != BodyReadIdle)
                {
                    ByteArrayPool.Abandon(_buffer);
                    ByteArrayPool.Abandon(_bodyBuffer);
                    return;
                }

                ByteArrayPool.Return(_buffer);
                if (_bodyBuffer != null)
                    ByteArrayPool.Return(_bodyBuffer);
            }

            // #1176: every method that reads or writes _buffer/_bodyBuffer runs between these two.
            // Interlocked full fence, then the _disposed check (Dekker with Dispose): either this sees
            // _disposed and refuses to start, or Dispose sees the count and leaves the pool return to
            // the last ExitOperation. Two Interlocked operations per call, no allocation.
            private void EnterOperation()
            {
                Interlocked.Increment(ref _activeOperations);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    ExitOperation();
                    throw CreateAbandonedReadException();
                }
            }

            private void ExitOperation()
            {
                if (Interlocked.Decrement(ref _activeOperations) == 0 && Volatile.Read(ref _disposed) != 0)
                    ReleaseBuffers(abandon: false);
            }

            private bool TryAbandonBodyReadOnDispose()
            {
                int state = Volatile.Read(ref _bodyReadState);
                while (state == BodyReadPending || state == BodyReadStarting)
                {
                    int seen = Interlocked.CompareExchange(ref _bodyReadState, BodyReadAbandoned, state);
                    if (seen != state)
                    {
                        state = seen;
                        continue;
                    }

                    // A read that was still starting sees Abandoned and fails itself without
                    // touching the stream; a pending one is failed here.
                    if (state == BodyReadPending)
                        BeginAbandonedBodyRead(byDispose: true);
                    return true;
                }

                return state == BodyReadAbandoned;
            }

            /// <summary>
            /// Called when a <see cref="ParsedResponseHead"/> takes the reader: from here on reads are
            /// body reads, raced against a cancellable token without a per-read allocation
            /// (<see cref="ReadBodyAsync"/>) instead of the head-phase <see cref="AbandonableTask"/>.
            /// </summary>
            internal void MarkHeadComplete()
            {
                _headComplete = true;
            }

            /// <summary>
            /// Waits until at least one byte is buffered. Returns false when the stream ended first.
            /// </summary>
            public async Task<bool> EnsureBufferedAsync(CancellationToken ct)
            {
                EnterOperation();
                try
                {
                    if (_end > _start)
                        return true;

                    return await FillBufferAsync(ct).ConfigureAwait(false) > 0;
                }
                finally
                {
                    ExitOperation();
                }
            }

            /// <summary>
            /// Reads one CRLF- (or bare LF-) terminated line without the terminator.
            /// Returns <c>""</c> for an empty line, <c>null</c> when the stream ended before any
            /// byte of the line, and throws <see cref="IOException"/> when it ended mid-line.
            /// </summary>
            public async Task<string> ReadLineAsync(CancellationToken ct, int maxLength)
            {
                if (maxLength <= 0)
                    throw new ArgumentOutOfRangeException(nameof(maxLength), maxLength, "Must be > 0.");

                byte[] accumulator = null;
                int accumulatorCount = 0;

                EnterOperation();
                try
                {
                    while (true)
                    {
                        int lfIndex = IndexOfLf();
                        if (lfIndex >= 0)
                        {
                            int segmentLength = lfIndex - _start + 1;

                            if (accumulator == null)
                            {
                                var line = DecodeLineFromBuffer(_buffer, _start, segmentLength, maxLength);
                                _start = lfIndex + 1;
                                return line;
                            }

                            if (accumulatorCount + segmentLength > maxLength + 2)
                                throw Http11ResponseException.Malformed("HTTP header line exceeds maximum length");

                            EnsureCapacity(ref accumulator, accumulatorCount + segmentLength, accumulatorCount);
                            Buffer.BlockCopy(_buffer, _start, accumulator, accumulatorCount, segmentLength);
                            accumulatorCount += segmentLength;
                            _start = lfIndex + 1;

                            return DecodeLineFromBuffer(accumulator, 0, accumulatorCount, maxLength);
                        }

                        int available = _end - _start;
                        if (available > 0)
                        {
                            if (accumulatorCount + available > maxLength + 2)
                                throw Http11ResponseException.Malformed("HTTP header line exceeds maximum length");

                            EnsureCapacity(ref accumulator, accumulatorCount + available, accumulatorCount);
                            Buffer.BlockCopy(_buffer, _start, accumulator, accumulatorCount, available);
                            accumulatorCount += available;
                            _start = _end;
                        }

                        int read = await FillBufferAsync(ct).ConfigureAwait(false);
                        if (read == 0)
                        {
                            // EOF is never an empty line: null when no byte of the line was
                            // read, and a partial (unterminated) line is an incomplete message.
                            if (accumulatorCount == 0)
                                return null;

                            throw new IOException("Unexpected end of stream inside an HTTP line");
                        }
                    }
                }
                finally
                {
                    ExitOperation();
                    if (accumulator != null)
                        // clearArray: true — accumulator may contain sensitive header values
                        // (Authorization, Cookie, etc.). Clearing before pool return prevents
                        // stale data from being visible to the next renter.
                        ByteArrayPool.Return(accumulator, clearArray: true);
                }
            }

            public async ValueTask<long> ReadChunkSizeAsync(CancellationToken ct, int maxLength)
            {
                if (maxLength <= 0)
                    throw new ArgumentOutOfRangeException(nameof(maxLength), maxLength, "Must be > 0.");

                byte[] accumulator = null;
                int accumulatorCount = 0;

                EnterOperation();
                try
                {
                    while (true)
                    {
                        int lfIndex = IndexOfLf();
                        if (lfIndex >= 0)
                        {
                            int segmentLength = lfIndex - _start + 1;
                            if (accumulator == null)
                            {
                                var chunkSize = ParseChunkSizeFromBuffer(_buffer, _start, segmentLength, maxLength);
                                _start = lfIndex + 1;
                                return chunkSize;
                            }

                            if (accumulatorCount + segmentLength > maxLength + 2)
                                throw Http11ResponseException.Malformed("HTTP header line exceeds maximum length");

                            EnsureCapacity(ref accumulator, accumulatorCount + segmentLength, accumulatorCount);
                            Buffer.BlockCopy(_buffer, _start, accumulator, accumulatorCount, segmentLength);
                            accumulatorCount += segmentLength;
                            _start = lfIndex + 1;
                            return ParseChunkSizeFromBuffer(accumulator, 0, accumulatorCount, maxLength);
                        }

                        int available = _end - _start;
                        if (available > 0)
                        {
                            if (accumulatorCount + available > maxLength + 2)
                                throw Http11ResponseException.Malformed("HTTP header line exceeds maximum length");

                            EnsureCapacity(ref accumulator, accumulatorCount + available, accumulatorCount);
                            Buffer.BlockCopy(_buffer, _start, accumulator, accumulatorCount, available);
                            accumulatorCount += available;
                            _start = _end;
                        }

                        int read = await FillBufferAsync(ct).ConfigureAwait(false);
                        if (read == 0)
                        {
                            // RFC 9112 Section 8: a chunked body that ends before a chunk-size
                            // line's CRLF is incomplete; the partial line is never parsed (#661).
                            throw new IOException("Unexpected end of stream in a chunk-size line");
                        }
                    }
                }
                finally
                {
                    ExitOperation();
                    if (accumulator != null)
                        ByteArrayPool.Return(accumulator, clearArray: true);
                }
            }

            public async ValueTask ReadExpectedCrlfAsync(CancellationToken ct)
            {
                byte first;
                byte second;
                EnterOperation();
                try
                {
                    first = await ReadRequiredByteAsync(ct).ConfigureAwait(false);
                    second = await ReadRequiredByteAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    ExitOperation();
                }

                if (first != (byte)'\r' || second != (byte)'\n')
                    throw Http11ResponseException.Malformed("Unexpected data after chunk body (expected CRLF)");
            }

            public async Task ReadExactAsync(byte[] target, int offset, int count, CancellationToken ct)
            {
                int copied = 0;
                while (copied < count)
                {
                    int read = await ReadAsync(target, offset + copied, count - copied, ct).ConfigureAwait(false);
                    if (read == 0)
                        throw new IOException("Unexpected end of stream");
                    copied += read;
                }
            }

            public Task<int> ReadAsync(byte[] target, int offset, int count, CancellationToken ct)
            {
                if (target == null)
                    throw new ArgumentNullException(nameof(target));
                if (offset < 0 || count < 0 || offset + count > target.Length)
                    throw new ArgumentOutOfRangeException();

                return ReadAsync(new Memory<byte>(target, offset, count), ct).AsTask();
            }

            public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                if (destination.IsEmpty)
                    return 0;

                // One state machine: a nested async layer would box a second ValueTask per read.
                EnterOperation();
                try
                {
                    int available = _end - _start;
                    if (available > 0)
                    {
                        BeforeBufferedCopyForTest?.Invoke();
                        int toCopy = Math.Min(available, destination.Length);
                        new ReadOnlyMemory<byte>(_buffer, _start, toCopy).CopyTo(destination);
                        _start += toCopy;
                        return toCopy;
                    }

                    if (destination.Length >= _buffer.Length)
                    {
                        if (!_headComplete)
                            return await _stream.ReadAsync(destination, ct).ConfigureAwait(false);

                        // Every body read can be abandoned (token or Dispose, #656), so it targets
                        // reader-owned memory, never the caller's.
                        var bodyBuffer = _bodyBuffer ??= ByteArrayPool.Rent(
                            Math.Min(destination.Length, MaxBodyReadBufferBytes));
                        int direct = await ReadBodyAsync(
                            bodyBuffer,
                            Math.Min(destination.Length, bodyBuffer.Length),
                            ct).ConfigureAwait(false);
                        if (direct > 0)
                            new ReadOnlySpan<byte>(bodyBuffer, 0, direct).CopyTo(destination.Span);
                        return direct;
                    }

                    int read = await FillBufferAsync(ct).ConfigureAwait(false);
                    if (read == 0)
                        return 0;

                    int copy = Math.Min(read, destination.Length);
                    new ReadOnlyMemory<byte>(_buffer, _start, copy).CopyTo(destination);
                    _start += copy;
                    return copy;
                }
                finally
                {
                    ExitOperation();
                }
            }

            private int IndexOfLf()
            {
                for (int i = _start; i < _end; i++)
                {
                    if (_buffer[i] == (byte)'\n')
                        return i;
                }

                return -1;
            }

            private async ValueTask<byte> ReadRequiredByteAsync(CancellationToken ct)
            {
                if (_start < _end)
                    return _buffer[_start++];

                int read = await FillBufferAsync(ct).ConfigureAwait(false);
                if (read == 0)
                    throw new IOException("Unexpected end of stream");

                return _buffer[_start++];
            }

            private async Task<int> FillBufferAsync(CancellationToken ct)
            {
                _start = 0;
                _end = 0;

                int read;
                if (_headComplete)
                {
                    read = await ReadBodyAsync(_buffer, _buffer.Length, ct).ConfigureAwait(false);
                    if (read > 0)
                        _end = read;

                    return read;
                }

                var pending = _stream.ReadAsync(_buffer, 0, _buffer.Length, ct);
                if (!ct.CanBeCanceled || pending.IsCompleted)
                {
                    read = await pending.ConfigureAwait(false);
                }
                else
                {
                    // Head phase (#293): Mono and IL2CPP may never end a pending socket read after
                    // the token fired and the transport disposed the connection, so the token wins
                    // the race and the read is abandoned. The abandoned read keeps the buffer
                    // (Dispose leaves it to the GC) and its end disposes the stream.
                    // Published before the await so a concurrent Dispose sees it (Volatile: ARM64).
                    Volatile.Write(ref _raceRead, pending);
                    read = await AbandonableTask.WaitAsync(pending, ct, _stream).ConfigureAwait(false);
                    _raceRead = null;
                }

                if (read > 0)
                    _end = read;

                return read;
            }

            /// <summary>
            /// One body-phase read into reader-owned <paramref name="buffer"/> (#345, #656). A read
            /// that completes synchronously is returned as is. A pending read is raced against its
            /// token (when it can fire) and against <see cref="Dispose"/>: Mono and IL2CPP may never
            /// end a pending socket read after the token fired or the connection was disposed (#293),
            /// so the token or Dispose wins and the read is abandoned. The abandoned read keeps the
            /// reader's buffers out of the pool, its fault is observed and its end disposes the
            /// stream. Only one body read owns the reader at a time: a second one is refused (#639).
            /// No allocation beyond the token registration the body source used to make per read.
            /// </summary>
            private ValueTask<int> ReadBodyAsync(byte[] buffer, int count, CancellationToken ct)
            {
                int state = Interlocked.CompareExchange(ref _bodyReadState, BodyReadStarting, BodyReadIdle);
                if (state == BodyReadAbandoned)
                    throw CreateAbandonedReadException();
                if (state != BodyReadIdle)
                    throw new InvalidOperationException("Another HTTP/1.1 body read is already in progress.");

                // Full fence above: Dispose either sees Starting (and abandons) or is seen here.
                if (Volatile.Read(ref _disposed) != 0)
                {
                    Interlocked.CompareExchange(ref _bodyReadState, BodyReadIdle, BodyReadStarting);
                    throw CreateAbandonedReadException();
                }

                // Owned by this flow until the read completes; set before Pending is published so the
                // winner of the race completes the right operation.
                _bodyReadCore.Reset();
                _bodyReadToken = ct;
                if (Interlocked.CompareExchange(ref _bodyReadState, BodyReadPending, BodyReadStarting) != BodyReadStarting)
                    throw CreateAbandonedReadException(); // Dispose won before the stream was touched.

                // From here Dispose may abandon the read at any time; it then fails _bodyReadCore and
                // leaves `buffer` to the GC, so starting the stream read below is still safe.
                // A stream that throws synchronously (a closed socket racing the read start) goes
                // through the completed/abandoned paths below like any other fault, so an abandon that
                // already began is ended and the state goes back to Idle.
                Task<int> pending;
                try
                {
                    pending = _stream.ReadAsync(buffer, 0, count, ct);
                }
                catch (Exception ex)
                {
                    pending = Task.FromException<int>(ex);
                }

                if (pending.IsCompleted &&
                    Interlocked.CompareExchange(ref _bodyReadState, BodyReadIdle, BodyReadPending) == BodyReadPending)
                {
                    _bodyReadToken = default;
                    return new ValueTask<int>(pending);
                }

                _bodyReadAwaiter = pending.ConfigureAwait(false).GetAwaiter();

                // A token that already fired runs AbandonBodyRead inline here.
                if (ct.CanBeCanceled)
                    _bodyReadRegistration = ct.Register(s_abandonBodyRead, this);
                _bodyReadAwaiter.UnsafeOnCompleted(_onBodyReadCompleted ??= OnBodyReadCompleted);
                return new ValueTask<int>(this, _bodyReadCore.Version);
            }

            private ObjectDisposedException CreateAbandonedReadException() =>
                new ObjectDisposedException(
                    nameof(BufferedStreamReader),
                    Volatile.Read(ref _disposed) != 0
                        ? "The HTTP/1.1 response body was closed."
                        : "A body read was abandoned on cancellation.");

            // Runs as the read's continuation, so GetResult never blocks (the awaiter pattern `await` uses).
            private void OnBodyReadCompleted()
            {
                var read = _bodyReadAwaiter;
                if (Interlocked.CompareExchange(ref _bodyReadState, BodyReadIdle, BodyReadPending) == BodyReadPending)
                {
                    // Waits only for a token callback that is running right now and lost the race.
                    _bodyReadRegistration.Dispose();
                    _bodyReadRegistration = default;
                    _bodyReadAwaiter = default;
                    _bodyReadToken = default;

                    int result;
                    try
                    {
                        result = read.GetResult();
                    }
                    catch (Exception ex)
                    {
                        _bodyReadCore.SetException(ex);
                        return;
                    }

                    _bodyReadCore.SetResult(result);
                    return;
                }

                // Abandoned: the caller already saw the cancellation. Drop the token registration
                // (after Dispose it is the caller's own, possibly long-lived token, whose callback
                // list would otherwise root this reader), observe the outcome and drop the stream,
                // which can no longer be read in order. _bodyReadToken stays: the queued
                // FailAbandonedBodyRead may still read it.
                _bodyReadRegistration.Dispose();
                _bodyReadRegistration = default;
                _bodyReadAwaiter = default;
                try
                {
                    read.GetResult();
                }
                catch
                {
                    // Observed: the result of an abandoned read is discarded.
                }

                try
                {
                    _stream.Dispose();
                }
                catch
                {
                    // Best effort.
                }

                // The read ended, so the platform no longer holds its socket job: new sockets may be
                // created again (#369).
                Interlocked.Exchange(ref _abandonedBodyRead, AbandonedSocketIo.Entry.Ended)?.End();
            }

            private void AbandonBodyRead()
            {
                if (Interlocked.CompareExchange(ref _bodyReadState, BodyReadAbandoned, BodyReadPending) != BodyReadPending)
                    return;

                BeginAbandonedBodyRead(byDispose: false);
            }

            // Runs once, on the side that won the Pending->Abandoned CAS.
            private void BeginAbandonedBodyRead(bool byDispose)
            {
                _bodyReadAbandonedByDispose = byDispose;

                // Recorded before the caller sees the cancellation, so its next socket waits for this
                // read (#369). A completion that already ran left Entry.Ended: end the entry at once.
                var entry = AbandonedSocketIo.Begin();
                if (Interlocked.CompareExchange(ref _abandonedBodyRead, entry, null) != null)
                    entry.End();

                // Not inline: the caller's continuation must not run inside CancellationTokenSource.Cancel.
                ThreadPool.QueueUserWorkItem(s_failAbandonedBodyRead, this);
            }

            private void FailAbandonedBodyRead()
            {
                if (_bodyReadAbandonedByDispose)
                {
                    _bodyReadCore.SetException(new ObjectDisposedException(
                        nameof(BufferedStreamReader),
                        "The HTTP/1.1 response body was closed while a read was pending."));
                    return;
                }

                _bodyReadCore.SetException(new OperationCanceledException(
                    "HTTP/1.1 body read was cancelled.",
                    _bodyReadToken));
            }

            int IValueTaskSource<int>.GetResult(short token) => _bodyReadCore.GetResult(token);

            ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _bodyReadCore.GetStatus(token);

            void IValueTaskSource<int>.OnCompleted(
                Action<object> continuation,
                object state,
                short token,
                ValueTaskSourceOnCompletedFlags flags) =>
                _bodyReadCore.OnCompleted(continuation, state, token, flags);

            private static string DecodeLineFromBuffer(byte[] source, int offset, int length, int maxLength)
            {
                if (length == 0)
                    return string.Empty;

                int end = offset + length;
                if (source[end - 1] == (byte)'\n')
                    end--;
                if (end > offset && source[end - 1] == (byte)'\r')
                    end--;

                int payloadLength = end - offset;
                if (payloadLength > maxLength)
                    throw Http11ResponseException.Malformed("HTTP header line exceeds maximum length");
                if (payloadLength == 0)
                    return string.Empty;

                return EncodingHelper.Latin1.GetString(source, offset, payloadLength);
            }

            /// <summary>
            /// Parses the chunk-size line in <paramref name="source"/>, whose last byte is its LF.
            /// RFC 9112 Section 7.1 requires CRLF: the bare-LF tolerance of Section 2.2 covers the
            /// start-line and fields only, so a bare LF fails, and a CR anywhere but before the LF
            /// fails the grammar (#661). Messages never echo the line (#650).
            /// </summary>
            private static long ParseChunkSizeFromBuffer(byte[] source, int offset, int length, int maxLength)
            {
                if (length < 2 || source[offset + length - 2] != (byte)'\r')
                    throw Http11ResponseException.Malformed("Chunk-size line is not terminated by CRLF");

                int payloadLength = length - 2;
                if (payloadLength > maxLength)
                    throw Http11ResponseException.Malformed("HTTP header line exceeds maximum length");

                if (!HttpFieldSyntax.TryParseChunkSizeLine(new ReadOnlySpan<byte>(source, offset, payloadLength), out var chunkSize))
                    throw Http11ResponseException.Malformed(InvalidChunkSizeMessage);

                return chunkSize;
            }

            private static void EnsureCapacity(ref byte[] buffer, int required, int bytesToCopy)
            {
                if (buffer == null)
                {
                    buffer = ByteArrayPool.Rent(Math.Max(256, required));
                    return;
                }

                if (buffer.Length >= required)
                    return;

                var resized = ByteArrayPool.Rent(Math.Max(required, buffer.Length * 2));
                try
                {
                    if (bytesToCopy > 0)
                        Buffer.BlockCopy(buffer, 0, resized, 0, bytesToCopy);
                }
                catch
                {
                    ByteArrayPool.Return(resized);
                    throw;
                }

                ByteArrayPool.Return(buffer);
                buffer = resized;
            }
        }
    }
}
