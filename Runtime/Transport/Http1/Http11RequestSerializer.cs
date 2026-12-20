using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http1
{
    internal sealed class Http11RequestWriteState
    {
        private int _bodyWriteStarted;
        private int _messageWritten;
        private long _bodyBytesWritten;
        private int _bodySourceFailed;
        private int _stoppedForEarlyResponse;

        internal bool HasCommittedBodyBytes => Volatile.Read(ref _bodyWriteStarted) != 0;
        internal long BodyBytesWritten => Interlocked.Read(ref _bodyBytesWritten);

        /// <summary>
        /// True once the last byte of the request message (the head for a bodiless request,
        /// otherwise the body) was handed to the stream without a write failure. From then on
        /// the server may have received and processed the complete request. The one-shot
        /// <c>SerializeAsync</c> path sets it after its last write; the Expect: 100-continue split
        /// path sets it once <c>SerializeBodyAsync</c> returned, so an empty chunked body (only
        /// the terminator, no <see cref="HasCommittedBodyBytes"/>) also counts as sent (#665).
        /// </summary>
        internal bool HasWrittenCompleteMessage => Volatile.Read(ref _messageWritten) != 0;

        /// <summary>
        /// True once opening or reading the request body source failed (or the source ended
        /// before the declared Content-Length). The failure is the caller's, not the connection's:
        /// the server is still waiting for the rest of the body, so the transport must not wait
        /// for a response to it, whatever exception type the source threw (#837).
        /// </summary>
        internal bool BodySourceFailed => Volatile.Read(ref _bodySourceFailed) != 0;

        /// <summary>
        /// True once the one-shot body writer saw a final non-2xx response head arrive while it was
        /// still sending the body, and stopped (RFC 9112 Section 9.5, #1164). The request message is
        /// incomplete on the wire, so the connection cannot be reused after the response.
        /// </summary>
        internal bool StoppedForEarlyResponse => Volatile.Read(ref _stoppedForEarlyResponse) != 0;

        internal void MarkBodySourceFailed()
        {
            Interlocked.Exchange(ref _bodySourceFailed, 1);
        }

        internal void MarkStoppedForEarlyResponse()
        {
            Interlocked.Exchange(ref _stoppedForEarlyResponse, 1);
        }

        internal void MarkMessageWritten()
        {
            Interlocked.Exchange(ref _messageWritten, 1);
        }

        internal void MarkBodyWriteStarted()
        {
            Interlocked.Exchange(ref _bodyWriteStarted, 1);
        }

        internal void RecordBodyBytesWritten(int bytesWritten)
        {
            if (bytesWritten <= 0)
                return;

            MarkBodyWriteStarted();
            Interlocked.Add(ref _bodyBytesWritten, bytesWritten);
        }
    }

    /// <summary>
    /// Serializes a <see cref="UHttpRequest"/> to HTTP/1.1 wire format.
    /// </summary>
    internal static class Http11RequestSerializer
    {
        private const int MaxChunkHeaderBytes = 18;
        private static readonly byte[] ChunkDataTerminator = { (byte)'\r', (byte)'\n' };

        /// <summary>
        /// Serialize the request to the given stream in HTTP/1.1 wire format.
        /// </summary>
        /// <param name="request">The request to write.</param>
        /// <param name="stream">The connection stream.</param>
        /// <param name="ct">Cancels the write.</param>
        /// <param name="writeState">Records how far the message got (stale-retry and failure decisions); may be null.</param>
        /// <param name="streamingOptions">Body buffer sizes; null uses the defaults.</param>
        /// <param name="earlyResponseSocket">
        /// The connection's socket when <paramref name="stream"/> carries plaintext over it (null for TLS or
        /// an unknown stream). Between streamed body chunks the writer checks it for a final non-2xx response
        /// that arrived early and then stops sending the body (RFC 9112 Section 9.5, #1164); the stop is
        /// reported through <see cref="Http11RequestWriteState.StoppedForEarlyResponse"/>, so it needs a
        /// <paramref name="writeState"/>.
        /// </param>
        /// <param name="tlsEarlyResponse">
        /// The early-response check of a TLS connection (#1470), used instead of
        /// <paramref name="earlyResponseSocket"/>: the socket holds ciphertext, so the check reads the
        /// response through the exchange's reader. Null when not armed.
        /// </param>
        public static async Task SerializeAsync(
            UHttpRequest request,
            Stream stream,
            CancellationToken ct,
            Http11RequestWriteState writeState = null,
            StreamingOptions streamingOptions = null,
            Socket earlyResponseSocket = null,
            Http11TlsEarlyResponseRead tlsEarlyResponse = null)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            streamingOptions = streamingOptions ?? new StreamingOptions();

            var bodyWriteMode = ResolveBodyWriteMode(request);
            ValidateTrailerCompatibility(request.Content, bodyWriteMode);
            int smallBufferedRequestThresholdBytes = streamingOptions.SmallBufferedRequestThresholdBytes;
            int streamingSendBufferBytes = streamingOptions.DefaultStreamingSendBufferBytes;
            bool hasRequestTrailers = request.Content.TrailerProvider != null;

            using var headerWriter = new PooledHeaderWriter();
            AppendHeaders(headerWriter, request, bodyWriteMode, hasRequestTrailers);

            // 8. Small buffered bodies can be appended directly to the header writer so
            // the hot JSON/form path reaches the stream with a single write.
            if (await TryWriteSmallBufferedRequestAsync(
                    headerWriter,
                    bodyWriteMode.BufferedBody,
                    stream,
                    writeState,
                    smallBufferedRequestThresholdBytes,
                    ct).ConfigureAwait(false))
            {
                writeState?.MarkMessageWritten();
                await Http11RequestWriteRace.FlushAsync(stream, ct).ConfigureAwait(false);
                return;
            }

            // 9. Write header block
            await headerWriter.WriteToAsync(stream, ct).ConfigureAwait(false);

            // 10. Write body
            if (bodyWriteMode.Kind != RequestBodyWriteKind.None)
            {
                RequestBodyReadSession openedSession;
                try
                {
                    openedSession = await request.Content.OpenReadSessionAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    writeState?.MarkBodySourceFailed();
                    throw Http11RequestException.FromBodySource(ex);
                }

                using var session = openedSession;
                await WriteBodyAsync(
                        request.Content,
                        bodyWriteMode,
                        session,
                        stream,
                        writeState,
                        streamingSendBufferBytes,
                        writeState != null
                            ? new EarlyResponseProbe(earlyResponseSocket, tlsEarlyResponse)
                            : default,
                        ct)
                    .ConfigureAwait(false);
            }

            // A body stopped for an early final response is not a complete message (#1164).
            if (writeState != null && !writeState.StoppedForEarlyResponse)
                writeState.MarkMessageWritten();
            await Http11RequestWriteRace.FlushAsync(stream, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Writes request line, headers, and the terminating CRLF without writing any body bytes.
        /// Does not flush the target stream; callers performing an expect-continue wait must flush explicitly.
        /// </summary>
        internal static async Task SerializeHeadersAsync(
            UHttpRequest request,
            Stream stream,
            CancellationToken ct)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            var bodyWriteMode = ResolveBodyWriteMode(request);
            bool hasRequestTrailers = request.Content.TrailerProvider != null;
            ValidateTrailerCompatibility(request.Content, bodyWriteMode);

            using var headerWriter = new PooledHeaderWriter();
            AppendHeaders(headerWriter, request, bodyWriteMode, hasRequestTrailers);
            await headerWriter.WriteToAsync(stream, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Writes only the request body using the provided read session.
        /// Does not flush the target stream; callers are responsible for flushing after body transmission completes.
        /// </summary>
        internal static async Task SerializeBodyAsync(
            Stream stream,
            UHttpRequestBody body,
            RequestBodyReadSession session,
            CancellationToken ct,
            Http11RequestWriteState writeState = null,
            StreamingOptions streamingOptions = null)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (body == null) throw new ArgumentNullException(nameof(body));

            streamingOptions = streamingOptions ?? new StreamingOptions();
            var bodyWriteMode = ResolveBodyWriteMode(body);
            ValidateTrailerCompatibility(body, bodyWriteMode);

            if (bodyWriteMode.Kind == RequestBodyWriteKind.None)
                return;

            if (bodyWriteMode.BufferedBody.IsEmpty && session == null)
            {
                throw new ArgumentNullException(
                    nameof(session),
                    "A request body read session is required for non-empty streaming or chunked bodies.");
            }

            await WriteBodyAsync(
                    body,
                    bodyWriteMode,
                    session,
                    stream,
                    writeState,
                    streamingOptions.DefaultStreamingSendBufferBytes,
                    earlyResponse: default,
                    ct)
                .ConfigureAwait(false);
        }

        private static async Task<bool> TryWriteSmallBufferedRequestAsync(
            PooledHeaderWriter headerWriter,
            ReadOnlyMemory<byte> bufferedBody,
            Stream stream,
            Http11RequestWriteState writeState,
            int smallBufferedRequestThresholdBytes,
            CancellationToken ct)
        {
            if (bufferedBody.IsEmpty || bufferedBody.Length > smallBufferedRequestThresholdBytes)
                return false;

            writeState?.RecordBodyBytesWritten(bufferedBody.Length);
            headerWriter.Append(bufferedBody.Span);
            await headerWriter.WriteToAsync(stream, ct).ConfigureAwait(false);
            return true;
        }

        private static RequestBodyWriteMode ResolveBodyWriteMode(UHttpRequest request)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            return ResolveBodyWriteMode(request.Content);
        }

        private static RequestBodyWriteMode ResolveBodyWriteMode(UHttpRequestBody content)
        {
            return RequestBodyFraming.Resolve(content);
        }

        private static void ValidateTrailerCompatibility(
            UHttpRequestBody content,
            RequestBodyWriteMode bodyWriteMode)
        {
            if (content == null || content.TrailerProvider == null)
                return;

            if (bodyWriteMode.Kind == RequestBodyWriteKind.Chunked)
                return;

            // A request shape HTTP/1.1 cannot send: the caller's fault, InvalidRequest (#669).
            throw new Http11RequestException(
                "Request trailers require chunked transfer encoding. " +
                "Use an unknown-length body or remove the trailer provider.");
        }

        private static async Task WriteBodyAsync(
            UHttpRequestBody content,
            RequestBodyWriteMode bodyWriteMode,
            RequestBodyReadSession session,
            Stream stream,
            Http11RequestWriteState writeState,
            int streamingSendBufferBytes,
            EarlyResponseProbe earlyResponse,
            CancellationToken ct)
        {
            if (bodyWriteMode.Kind == RequestBodyWriteKind.None)
                return;

            if (!bodyWriteMode.BufferedBody.IsEmpty)
            {
                await WriteBufferedBodyAsync(
                        content,
                        bodyWriteMode.BufferedBody,
                        stream,
                        writeState,
                        streamingSendBufferBytes,
                        earlyResponse,
                        ct)
                    .ConfigureAwait(false);
                return;
            }

            if (bodyWriteMode.Kind == RequestBodyWriteKind.Chunked)
            {
                await WriteChunkedBodyAsync(
                        session,
                        content,
                        stream,
                        writeState,
                        streamingSendBufferBytes,
                        earlyResponse,
                        ct)
                    .ConfigureAwait(false);
                return;
            }

            await WriteKnownLengthBodyAsync(
                    session,
                    bodyWriteMode.KnownLength.Value,
                    stream,
                    writeState,
                    streamingSendBufferBytes,
                    earlyResponse,
                    ct)
                .ConfigureAwait(false);
        }

        private static void AppendHeaders(
            PooledHeaderWriter headerWriter,
            UHttpRequest request,
            RequestBodyWriteMode bodyWriteMode,
            bool hasRequestTrailers)
        {
            // 1. Request line: METHOD /path HTTP/1.1\r\n. The target is checked before anything is
            // written (RFC 9112 Section 3.2, #636).
            var requestTarget = GetRequestTarget(request);
            ValidateRequestTarget(requestTarget);
            headerWriter.Append(request.Method.ToUpperString());
            headerWriter.Append(' ');
            headerWriter.Append(requestTarget);
            headerWriter.Append(" HTTP/1.1\r\n");

            // 2. Host header, exactly one and first (RFC 9112 Section 3.2; #628).
            var hostValue = ResolveHostValue(request);
            ValidateHeader("Host", hostValue);
            headerWriter.Append("Host: ");
            headerWriter.Append(hostValue);
            headerWriter.Append("\r\n");

            // 3. User headers — framing headers are transport-owned in 22a; Host was written above.
            foreach (var name in request.Headers.Names)
            {
                if (IsFramingHeader(name) ||
                    string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase) ||
                    (hasRequestTrailers && string.Equals(name, "Trailer", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var values = request.Headers.GetValues(name);
                foreach (var header in values)
                {
                    var value = header;

                    // RFC 9110 Section 10.1.1: no 100-continue expectation on a request without
                    // content (#629). Other expectations stay; a field line left empty is dropped.
                    if (bodyWriteMode.Kind == RequestBodyWriteKind.None &&
                        string.Equals(name, "Expect", StringComparison.OrdinalIgnoreCase) &&
                        ExpectContinueHelper.HeaderValueContainsToken(value, "100-continue"))
                    {
                        value = RemoveExpectContinueMember(value);
                        if (value.Length == 0)
                            continue;
                    }

                    ValidateHeader(name, value);
                    headerWriter.Append(name);
                    headerWriter.Append(": ");
                    headerWriter.Append(value);
                    headerWriter.Append("\r\n");
                }
            }

            // 4. Transport-owned framing headers. The Content-Length value is the decision HTTP/2 shares
            // (RequestBodyFraming): the body's known length, or 0 for a method that defines content
            // but has none (RFC 9110 Section 8.6, #631). A caller-set Content-Length was skipped
            // above, so the head carries exactly one.
            long contentLengthHeader = RequestBodyFraming.GetContentLengthHeaderValue(request.Method, bodyWriteMode);
            if (contentLengthHeader != RequestBodyFraming.NoContentLength)
            {
                headerWriter.Append("Content-Length: ");
                headerWriter.AppendLong(contentLengthHeader);
                headerWriter.Append("\r\n");
            }
            else if (bodyWriteMode.Kind == RequestBodyWriteKind.Chunked)
            {
                headerWriter.Append("Transfer-Encoding: chunked\r\n");
            }

            if (hasRequestTrailers)
                AppendDeclaredTrailerHeader(headerWriter, request.Content.DeclaredTrailerNames);

            // 5. Auto-add User-Agent
            if (!request.Headers.Contains("User-Agent"))
                headerWriter.Append("User-Agent: TurboHTTP/1.0\r\n");

            // 6. Auto-add Connection: keep-alive
            if (!request.Headers.Contains("Connection"))
                headerWriter.Append("Connection: keep-alive\r\n");

            // 7. End of headers
            headerWriter.Append("\r\n");
        }

        /// <summary>
        /// Writes a buffered body. With an armed early-response check and a body larger than one send
        /// buffer, it goes out in <paramref name="sliceBytes"/> slices with the check before each one
        /// (RFC 9112 Section 9.5, #1470); otherwise in one write.
        /// </summary>
        private static async Task WriteBufferedBodyAsync(
            UHttpRequestBody content,
            ReadOnlyMemory<byte> body,
            Stream stream,
            Http11RequestWriteState writeState,
            int sliceBytes,
            EarlyResponseProbe earlyResponse,
            CancellationToken ct)
        {
            if (!earlyResponse.IsArmed || sliceBytes <= 0 || body.Length <= sliceBytes)
                sliceBytes = body.Length;

            Task pendingWrite = null;
            try
            {
                int offset = 0;
                while (offset < body.Length)
                {
                    // Stopping leaves the rest of the declared Content-Length unsent: the message is
                    // incomplete and the connection is closed after the response.
                    if (StopForEarlyResponse(earlyResponse, writeState))
                        return;

                    int count = Math.Min(sliceBytes, body.Length - offset);
                    writeState?.RecordBodyBytesWritten(count);
                    await Http11RequestWriteRace.WriteAsync(stream, body.Slice(offset, count), ct, out pendingWrite)
                        .ConfigureAwait(false);
                    offset += count;
                }
            }
            catch
            {
                // The memory is the body's (a leased owner for WithLeasedBody): keep it out of
                // its pool until the abandoned write ends.
                if (Http11RequestWriteRace.IsStillRunning(pendingWrite))
                    content?.DeferResourceReleaseUntil(pendingWrite);
                throw;
            }
        }

        private static async Task WriteKnownLengthBodyAsync(
            RequestBodyReadSession session,
            long knownLength,
            Stream stream,
            Http11RequestWriteState writeState,
            int streamingSendBufferBytes,
            EarlyResponseProbe earlyResponse,
            CancellationToken ct)
        {
            var buffer = ByteArrayPool.Rent(streamingSendBufferBytes);
            Task pendingWrite = null;
            try
            {
                long remaining = knownLength;
                while (remaining > 0)
                {
                    if (StopForEarlyResponse(earlyResponse, writeState))
                        return;

                    int bytesToRead = remaining > buffer.Length
                        ? buffer.Length
                        : (int)remaining;

                    int bytesRead;
                    try
                    {
                        bytesRead = await session.ReadAsync(
                                new Memory<byte>(buffer, 0, bytesToRead),
                                ct)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // A body source fault is the request's, never the connection's: not a stale
                        // connection, not retried (#666, #669).
                        writeState?.MarkBodySourceFailed();
                        throw Http11RequestException.FromBodySource(ex);
                    }

                    if (bytesRead <= 0)
                    {
                        writeState?.MarkBodySourceFailed();
                        throw new Http11RequestException(
                            "Request body ended before the declared Content-Length was fully produced.");
                    }

                    await Http11RequestWriteRace.WriteAsync(
                            stream,
                            new ReadOnlyMemory<byte>(buffer, 0, bytesRead),
                            ct,
                            out pendingWrite)
                        .ConfigureAwait(false);
                    writeState?.RecordBodyBytesWritten(bytesRead);
                    remaining -= bytesRead;
                }
            }
            finally
            {
                Http11RequestWriteRace.ReleaseBuffer(buffer, pendingWrite);
            }
        }

        private static async Task WriteChunkedBodyAsync(
            RequestBodyReadSession session,
            UHttpRequestBody content,
            Stream stream,
            Http11RequestWriteState writeState,
            int streamingSendBufferBytes,
            EarlyResponseProbe earlyResponse,
            CancellationToken ct)
        {
            var bodyBuffer = ByteArrayPool.Rent(streamingSendBufferBytes);
            var headerBuffer = ByteArrayPool.Rent(MaxChunkHeaderBytes);
            Task pendingWrite = null;
            try
            {
                while (true)
                {
                    // Stopping here leaves out the last chunk and the trailers: the message is
                    // incomplete and the connection is closed after the response (#1164).
                    if (StopForEarlyResponse(earlyResponse, writeState))
                        return;

                    int bytesRead;
                    try
                    {
                        bytesRead = await session.ReadAsync(
                                new Memory<byte>(bodyBuffer, 0, bodyBuffer.Length),
                                ct)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // A body source fault is the request's, never the connection's: not a stale
                        // connection, not retried (#666, #669).
                        writeState?.MarkBodySourceFailed();
                        throw Http11RequestException.FromBodySource(ex);
                    }

                    if (bytesRead == 0)
                        break;

                    int headerLength = FormatChunkHeader(bytesRead, headerBuffer);
                    await Http11RequestWriteRace.WriteAsync(
                            stream,
                            new ReadOnlyMemory<byte>(headerBuffer, 0, headerLength),
                            ct,
                            out pendingWrite)
                        .ConfigureAwait(false);
                    await Http11RequestWriteRace.WriteAsync(
                            stream,
                            new ReadOnlyMemory<byte>(bodyBuffer, 0, bytesRead),
                            ct,
                            out pendingWrite)
                        .ConfigureAwait(false);
                    writeState?.RecordBodyBytesWritten(bytesRead);
                    await Http11RequestWriteRace.WriteAsync(stream, ChunkDataTerminator, ct, out _)
                        .ConfigureAwait(false);
                }

                using var trailerWriter = new PooledHeaderWriter();
                trailerWriter.Append("0\r\n");
                AppendRequestTrailers(trailerWriter, content.TrailerProvider, writeState);
                trailerWriter.Append("\r\n");
                await trailerWriter.WriteToAsync(stream, ct).ConfigureAwait(false);
            }
            finally
            {
                // An abandoned chunk-size or chunk-data write may still read either buffer.
                Http11RequestWriteRace.ReleaseBuffer(bodyBuffer, pendingWrite);
                Http11RequestWriteRace.ReleaseBuffer(headerBuffer, pendingWrite);
            }
        }

        // "HTTP/1.1 413": the status line prefix that carries the status code (RFC 9112 Section 4).
        private const int EarlyStatusLineBytes = 12;

        private static bool StopForEarlyResponse(EarlyResponseProbe earlyResponse, Http11RequestWriteState writeState)
        {
            if (!earlyResponse.HasFinalNonSuccessResponse())
                return false;

            writeState.MarkStoppedForEarlyResponse();
            return true;
        }

        /// <summary>
        /// The early final response check of one body write (#1164, #1470): a peek at the plaintext
        /// socket, or the TLS connection's response read. <c>default</c> = not armed.
        /// </summary>
        private readonly struct EarlyResponseProbe
        {
            private readonly Socket _plaintextSocket;
            private readonly Http11TlsEarlyResponseRead _tlsRead;

            internal EarlyResponseProbe(Socket plaintextSocket, Http11TlsEarlyResponseRead tlsRead)
            {
                // A TLS check replaces the socket peek: the socket holds ciphertext there.
                _plaintextSocket = tlsRead == null ? plaintextSocket : null;
                _tlsRead = tlsRead;
            }

            internal bool IsArmed => _plaintextSocket != null || _tlsRead != null;

            internal bool HasFinalNonSuccessResponse()
            {
                if (_tlsRead != null)
                    return _tlsRead.HasFinalNonSuccessHead();

                return _plaintextSocket != null && HasEarlyFinalNonSuccessResponse(_plaintextSocket);
            }
        }

        /// <summary>
        /// True when the peer already sent the start of a final non-2xx response while the request body
        /// is still being written (RFC 9112 Section 9.5, #1164). The socket must carry plaintext and have
        /// no read pending. Without received bytes this is one <see cref="Socket.Available"/> query and
        /// allocates nothing; otherwise the status line prefix is peeked, so the response parser still
        /// reads it. An interim 1xx (or a 2xx) does not stop the upload; a 1xx still unread hides any
        /// final response behind it from this check.
        /// The peek uses the <c>byte[]</c> overload: Mono's and Unity's
        /// <c>Socket.Receive(Span&lt;byte&gt;, SocketFlags)</c> drops the flags and receives with
        /// <see cref="SocketFlags.None"/>, so a "peek" there consumed the status line prefix and the
        /// parser read "Content Too Large" as the status line (#1511).
        /// </summary>
        internal static bool HasEarlyFinalNonSuccessResponse(Socket socket)
        {
            byte[] statusLine = null;
            try
            {
                if (socket.Available < EarlyStatusLineBytes)
                    return false;

                statusLine = ByteArrayPool.Rent(EarlyStatusLineBytes);
                int peeked = socket.Receive(statusLine, 0, EarlyStatusLineBytes, SocketFlags.Peek, out var error);
                return error == SocketError.Success &&
                    IsFinalNonSuccessStatusLine(new ReadOnlySpan<byte>(statusLine, 0, peeked));
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                if (statusLine != null)
                    ByteArrayPool.Return(statusLine);
            }
        }

        /// <summary>True for an <c>HTTP/1.x NNN</c> prefix with a status code of 300 or above.</summary>
        internal static bool IsFinalNonSuccessStatusLine(ReadOnlySpan<byte> statusLine)
        {
            if (statusLine.Length < EarlyStatusLineBytes)
                return false;

            if (statusLine[0] != (byte)'H' || statusLine[1] != (byte)'T' || statusLine[2] != (byte)'T' ||
                statusLine[3] != (byte)'P' || statusLine[4] != (byte)'/' || statusLine[5] != (byte)'1' ||
                statusLine[6] != (byte)'.' || !IsAsciiDigit(statusLine[7]) || statusLine[8] != (byte)' ' ||
                !IsAsciiDigit(statusLine[9]) || !IsAsciiDigit(statusLine[10]) || !IsAsciiDigit(statusLine[11]))
            {
                return false;
            }

            int status = (statusLine[9] - '0') * 100 + (statusLine[10] - '0') * 10 + (statusLine[11] - '0');
            return status >= 300;
        }

        private static bool IsAsciiDigit(byte value) => value >= (byte)'0' && value <= (byte)'9';

        private static int FormatChunkHeader(int chunkSize, byte[] destination)
        {
            if (!Utf8Formatter.TryFormat(chunkSize, destination, out int written, new StandardFormat('X')))
            {
                throw new InvalidOperationException("Failed to format HTTP chunk size.");
            }

            destination[written++] = (byte)'\r';
            destination[written++] = (byte)'\n';
            return written;
        }

        private static void AppendDeclaredTrailerHeader(
            PooledHeaderWriter headerWriter,
            IReadOnlyList<string> declaredTrailerNames)
        {
            if (declaredTrailerNames == null || declaredTrailerNames.Count == 0)
                return;

            // A prohibited name is never sent as a trailer, so it is not announced either (RFC 9110
            // Section 6.6.2, #635). The transport records the omission as a context event.
            bool started = false;
            for (int i = 0; i < declaredTrailerNames.Count; i++)
            {
                var name = declaredTrailerNames[i];
                if (TrailerFieldValidator.IsProhibitedRequestTrailer(name))
                    continue;

                headerWriter.Append(started ? ", " : "Trailer: ");
                headerWriter.Append(name);
                started = true;
            }

            if (started)
                headerWriter.Append("\r\n");
        }

        private static void AppendRequestTrailers(
            PooledHeaderWriter headerWriter,
            Func<HttpHeaders> trailerProvider,
            Http11RequestWriteState writeState)
        {
            if (trailerProvider == null)
                return;

            HttpHeaders trailers;
            try
            {
                trailers = trailerProvider();
            }
            catch (Exception ex)
            {
                // The provider is the caller's code, like the body source: its fault is the request's,
                // InvalidRequest and never replayed (#1397). The terminal chunk was not written.
                writeState?.MarkBodySourceFailed();
                throw Http11RequestException.FromTrailerProvider(ex);
            }

            if (trailers == null || trailers.Count == 0)
                return;

            foreach (var name in trailers.Names)
            {
                if (TrailerFieldValidator.IsProhibitedRequestTrailer(name))
                    continue;

                var values = trailers.GetValues(name);
                for (int i = 0; i < values.Count; i++)
                {
                    ValidateHeader(name, values[i]);
                    headerWriter.Append(name);
                    headerWriter.Append(": ");
                    headerWriter.Append(values[i]);
                    headerWriter.Append("\r\n");
                }
            }
        }

        private static bool IsFramingHeader(string name)
        {
            return string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase);
        }

        // The field rules are shared with HTTP/2 (RFC 9110 Sections 5.1 and 5.5): token names,
        // VCHAR / obs-text / SP / HTAB values without surrounding whitespace.
        private static void ValidateHeader(string name, string value) =>
            HttpFieldValidator.ValidateField(name, value);

        /// <summary>
        /// The one Host value of the request (RFC 9112 Section 3.2, #628). More than one caller value
        /// is a request HTTP/1.1 cannot send, direct or proxied. An absolute-form request (forward
        /// proxy) carries the target URI's authority whatever single value the caller set, because
        /// the two must agree (RFC 9112 Section 3.2.2). Otherwise a single caller value overrides the
        /// URI authority (A-label IDN host, single-bracketed IPv6 literal, #46).
        /// </summary>
        private static string ResolveHostValue(UHttpRequest request)
        {
            if (request.Headers.Contains("Host"))
            {
                var values = request.Headers.GetValues("Host");
                if (values.Count > 1)
                {
                    // The caller's fault, InvalidRequest (#669): RFC 9112 Section 3.2 allows one Host.
                    // Checked before the proxy override so the same request fails the same way
                    // whether it goes direct or through a forward proxy.
                    throw new Http11RequestException(
                        "The request carries " + values.Count.ToString(CultureInfo.InvariantCulture) +
                        " Host header values; HTTP/1.1 allows exactly one.");
                }

                if (values.Count == 1 && !IsProxyAbsoluteForm(request))
                    return values[0];
            }

            return HttpAuthority.FromUri(request.Uri);
        }

        /// <summary>
        /// The Expect field value without its 100-continue members (RFC 9110 Section 10.1.1, #629);
        /// empty when no other expectation remains.
        /// </summary>
        private static string RemoveExpectContinueMember(string value)
        {
            var span = value.AsSpan();
            string result = string.Empty;
            while (true)
            {
                int comma = span.IndexOf(',');
                var member = HttpFieldSyntax.TrimOws(comma >= 0 ? span.Slice(0, comma) : span);
                if (member.Length > 0 &&
                    !member.Equals("100-continue".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    result = result.Length == 0 ? member.ToString() : result + ", " + member.ToString();
                }

                if (comma < 0)
                    return result;

                span = span.Slice(comma + 1);
            }
        }

        private static bool IsProxyAbsoluteForm(UHttpRequest request)
        {
            return request.Metadata != null &&
                request.Metadata.TryGetValue(RequestMetadataKeys.ProxyAbsoluteForm, out var absoluteFormObj) &&
                absoluteFormObj is bool useAbsoluteForm &&
                useAbsoluteForm;
        }

        /// <summary>
        /// Rejects a request-target with a character outside visible ASCII (0x21-0x7E): whitespace,
        /// controls, DEL or non-ASCII would split or smuggle the request line (RFC 9112 Sections 3 and
        /// 3.2, #636). A well-formed URI target is already percent-encoded, so it passes unchanged.
        /// </summary>
        internal static void ValidateRequestTarget(string requestTarget)
        {
            for (int i = 0; i < requestTarget.Length; i++)
            {
                char c = requestTarget[i];
                if (c < '\u0021' || c > '\u007E')
                {
                    throw new HttpFieldValidationException(
                        "The request-target contains a character outside visible ASCII at index " +
                        i.ToString(CultureInfo.InvariantCulture) + " (RFC 9112 Section 3.2).");
                }
            }
        }

        private static string GetRequestTarget(UHttpRequest request)
        {
            if (IsProxyAbsoluteForm(request))
            {
                // RFC 9112 Section 3.2.2: the absolute URI, with the same ASCII authority as Host.
                var pathAndQuery = request.Uri.PathAndQuery;
                return request.Uri.Scheme + "://" + HttpAuthority.FromUri(request.Uri) +
                       (string.IsNullOrEmpty(pathAndQuery) ? "/" : pathAndQuery);
            }

            var path = request.Uri.PathAndQuery;
            return string.IsNullOrEmpty(path) ? "/" : path;
        }

        private sealed class PooledHeaderWriter : IDisposable
        {
            private readonly PooledArrayBufferWriter _writer;

            // The last raced write over the writer's buffer (#633): still running after an
            // abandon, it keeps the buffer out of the pool.
            private Task _pendingWrite;

            public PooledHeaderWriter(int initialCapacity = 1024)
            {
                _writer = new PooledArrayBufferWriter(initialCapacity);
            }

            public void Append(string value)
            {
                if (string.IsNullOrEmpty(value))
                    return;

                int byteCount = EncodingHelper.GetLatin1ByteCount(value);
                var destination = _writer.GetSpan(byteCount);
                int written = EncodingHelper.GetLatin1Bytes(value, destination);
                _writer.Advance(written);
            }

            public void Append(char value)
            {
                if (value > 255)
                    throw new ArgumentException(
                        $"Header character U+{(int)value:X4} is not a valid Latin-1 octet.");
                var span = _writer.GetSpan(1);
                span[0] = (byte)value;
                _writer.Advance(1);
            }

            public void Append(ReadOnlySpan<byte> value)
            {
                if (value.IsEmpty)
                    return;

                value.CopyTo(_writer.GetSpan(value.Length));
                _writer.Advance(value.Length);
            }

            public void AppendInt(int value)
            {
                Span<byte> digits = stackalloc byte[11];
                int pos = digits.Length;

                bool negative = value < 0;
                uint uval = negative
                    ? (uint)(-(long)value)
                    : (uint)value;

                do
                {
                    digits[--pos] = (byte)('0' + (uval % 10));
                    uval /= 10;
                } while (uval > 0);

                if (negative)
                    digits[--pos] = (byte)'-';

                int length = digits.Length - pos;
                digits.Slice(pos, length).CopyTo(_writer.GetSpan(length));
                _writer.Advance(length);
            }

            public void AppendLong(long value)
            {
                Span<byte> digits = stackalloc byte[20];
                int pos = digits.Length;

                bool negative = value < 0;
                ulong uval = negative
                    ? (ulong)(-(value + 1)) + 1UL
                    : (ulong)value;

                do
                {
                    digits[--pos] = (byte)('0' + (uval % 10));
                    uval /= 10;
                } while (uval > 0);

                if (negative)
                    digits[--pos] = (byte)'-';

                int length = digits.Length - pos;
                digits.Slice(pos, length).CopyTo(_writer.GetSpan(length));
                _writer.Advance(length);
            }

            public async Task WriteToAsync(Stream stream, CancellationToken ct)
            {
                if (_writer.WrittenCount == 0)
                    return;

                await Http11RequestWriteRace.WriteAsync(stream, _writer.WrittenMemory, ct, out _pendingWrite)
                    .ConfigureAwait(false);
            }

            public void Dispose()
            {
                if (Http11RequestWriteRace.IsStillRunning(_pendingWrite))
                    _writer.AbandonToGc();
                else
                    _writer.Dispose();
            }
        }
    }
}
