using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Proxy;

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

        /// <summary>
        /// The early final response check of an upload over TLS (#1470), or null. <see cref="Http11Exchange"/> sets
        /// and reads it, one step after the other.
        /// </summary>
        internal Http11TlsEarlyResponseRead TlsEarlyResponse { get; set; }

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
        // Room around the chunk data in the send buffer, so a chunk is one write (#634): the size line in
        // front of it (up to 8 hex digits of an int and CRLF) and the CRLF behind it (RFC 9112 Section 7.1).
        private const int ChunkSizeLineBytes = 10;
        private const int ChunkTrailingBytes = 2;

        // Most bytes of one body write while DefaultStreamingSendBufferBytes is not assigned (#1266). On Mono
        // and IL2CPP an asynchronous socket write costs about the same whatever its size, so the size sets the
        // upload throughput. The framing of a chunk counts too: the write then fills a 256 KiB pool array.
        internal const int DefaultWriteBytes = 256 * 1024;

        // The same over SslStream, which splits a write into records itself: a larger write gains little there,
        // and a provider may encrypt all of it into one growing buffer first (Mono's BTLS does).
        internal const int DefaultSslStreamWriteBytes = 32 * 1024;

        // A head that needs more grows the writer's buffer.
        private const int InitialHeadBytes = 1024;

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
        /// <param name="hop">The proxy hop the head is written for (#834); the default is a direct request.</param>
        public static async Task SerializeAsync(
            UHttpRequest request,
            Stream stream,
            CancellationToken ct,
            Http11RequestWriteState writeState = null,
            StreamingOptions streamingOptions = null,
            Socket earlyResponseSocket = null,
            Http11TlsEarlyResponseRead tlsEarlyResponse = null,
            ProxyHop hop = default)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            streamingOptions = streamingOptions ?? new StreamingOptions();

            var bodyWriteMode = ResolveBodyWriteMode(request);
            ValidateTrailerCompatibility(request.Content, bodyWriteMode);
            int smallBufferedRequestThresholdBytes = streamingOptions.SmallBufferedRequestThresholdBytes;
            int streamingSendBufferBytes = GetSendBufferBytes(streamingOptions, bodyWriteMode, stream);
            bool hasRequestTrailers = request.Content.TrailerProvider != null;

            var earlyResponse = writeState != null
                ? new EarlyResponseProbe(earlyResponseSocket, tlsEarlyResponse)
                : default;

            if (bodyWriteMode.Kind != RequestBodyWriteKind.None && bodyWriteMode.BufferedBody.IsEmpty)
            {
                await WriteStreamedRequestAsync(
                        request,
                        bodyWriteMode,
                        hasRequestTrailers,
                        stream,
                        writeState,
                        streamingSendBufferBytes,
                        smallBufferedRequestThresholdBytes,
                        earlyResponse,
                        hop,
                        ct)
                    .ConfigureAwait(false);
            }
            else
            {
                // Before the head, so a file that is no longer empty fails with nothing on the wire.
                if (RequestBodyFraming.NeedsEmptySourceCheck(request.Content, bodyWriteMode))
                {
                    try
                    {
                        await RequestBodyFraming.CheckEmptySourceAsync(request.Content, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        writeState?.MarkBodySourceFailed();
                        throw Http11RequestException.FromBodySource(ex);
                    }
                }

                // Small buffered bodies are appended to the head, so the hot JSON/form path reaches the
                // stream with a single write.
                bool bodyWithHead = !bodyWriteMode.BufferedBody.IsEmpty &&
                    bodyWriteMode.BufferedBody.Length <= smallBufferedRequestThresholdBytes;
                var headerWriter = new PooledHeaderWriter(InitialHeadBytes);
                try
                {
                    AppendHeaders(ref headerWriter, request, bodyWriteMode, hasRequestTrailers, hop);
                    if (bodyWithHead)
                    {
                        writeState?.RecordBodyBytesWritten(bodyWriteMode.BufferedBody.Length);
                        headerWriter.Append(bodyWriteMode.BufferedBody.Span);
                    }

                    await headerWriter.WriteToAsync(stream, ct).ConfigureAwait(false);
                }
                finally
                {
                    headerWriter.Dispose();
                }

                if (bodyWriteMode.Kind != RequestBodyWriteKind.None && !bodyWithHead)
                {
                    // The session keeps a leased body's memory alive during the write.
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
                    await WriteBufferedBodyAsync(
                            request.Content,
                            bodyWriteMode.BufferedBody,
                            stream,
                            writeState,
                            streamingSendBufferBytes,
                            earlyResponse,
                            ct)
                        .ConfigureAwait(false);
                }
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
            CancellationToken ct,
            ProxyHop hop = default)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            var bodyWriteMode = ResolveBodyWriteMode(request);
            bool hasRequestTrailers = request.Content.TrailerProvider != null;
            ValidateTrailerCompatibility(request.Content, bodyWriteMode);

            var headerWriter = new PooledHeaderWriter(InitialHeadBytes);
            try
            {
                AppendHeaders(ref headerWriter, request, bodyWriteMode, hasRequestTrailers, hop);
                await headerWriter.WriteToAsync(stream, ct).ConfigureAwait(false);
            }
            finally
            {
                headerWriter.Dispose();
            }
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
            StreamingOptions streamingOptions = null,
            IReadOnlyList<string> withheldTrailerNames = null)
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

            int sendBufferBytes = GetSendBufferBytes(streamingOptions, bodyWriteMode, stream);
            if (!bodyWriteMode.BufferedBody.IsEmpty)
            {
                await WriteBufferedBodyAsync(
                        body,
                        bodyWriteMode.BufferedBody,
                        stream,
                        writeState,
                        sendBufferBytes,
                        earlyResponse: default,
                        ct)
                    .ConfigureAwait(false);
                return;
            }

            await WriteStreamedBodyAsync(
                    body,
                    withheldTrailerNames,
                    bodyWriteMode,
                    session,
                    RentSendBuffer(bodyWriteMode, sendBufferBytes),
                    firstRead: null,
                    bytesSentWithHead: 0,
                    stream,
                    writeState,
                    sendBufferBytes,
                    earlyResponse: default,
                    ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Writes the head and a body read from its source. The source is opened and first read before the
        /// head is written: a first read that completes without waiting, and fits
        /// <paramref name="maxBytesWithHead"/>, leaves with the head in one write (#634). A source that is not
        /// ready (or failed, or is empty) never holds the head back: the head goes out alone and that same
        /// first read is awaited after it.
        /// </summary>
        private static async Task WriteStreamedRequestAsync(
            UHttpRequest request,
            RequestBodyWriteMode bodyWriteMode,
            bool hasRequestTrailers,
            Stream stream,
            Http11RequestWriteState writeState,
            int sendBufferBytes,
            int maxBytesWithHead,
            EarlyResponseProbe earlyResponse,
            ProxyHop hop,
            CancellationToken ct)
        {
            // Ends a source still working when the head cannot be sent. It lives as long as the body write:
            // a body factory may keep the token it was given for the reads of the stream it returned.
            using var sourceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<RequestBodyReadSession> pendingOpen = null;
            Task<int> pendingRead = null;
            RequestBodyReadSession openedSession = null;
            byte[] buffer = null;
            ValueTask<int>? firstRead = null;
            int bytesWithHead = 0;
            bool stopped;

            var headerWriter = new PooledHeaderWriter(InitialHeadBytes);
            try
            {
                AppendHeaders(ref headerWriter, request, bodyWriteMode, hasRequestTrailers, hop);

                var open = StartOpen(request.Content, sourceCts.Token);
                if (open.IsCompletedSuccessfully)
                {
                    openedSession = open.Result;
                    buffer = RentSendBuffer(bodyWriteMode, sendBufferBytes);
                    var target = NextReadTarget(bodyWriteMode, buffer, sendBufferBytes, bytesSent: 0);
                    var read = StartRead(openedSession, target, sourceCts.Token);
                    if (!read.IsCompletedSuccessfully)
                    {
                        pendingRead = read.AsTask();
                        firstRead = new ValueTask<int>(pendingRead);
                    }
                    else
                    {
                        int bytesRead = read.Result;
                        if (bytesRead > 0 && bytesRead <= target.Length && bytesRead <= maxBytesWithHead)
                        {
                            bytesWithHead = bytesRead;
                            headerWriter.Append(FrameBodyBytes(bodyWriteMode, buffer, bytesRead).Span);
                        }
                        else
                        {
                            firstRead = new ValueTask<int>(bytesRead);
                        }
                    }
                }
                else
                {
                    pendingOpen = open.AsTask();
                }

                await headerWriter.WriteToAsync(stream, ct).ConfigureAwait(false);

                // After the write, like every streamed body write: a failed one is not a committed body.
                if (bytesWithHead > 0)
                    writeState?.RecordBodyBytesWritten(bytesWithHead);

                // The body writer checks before every read it starts; this one is started already.
                stopped = firstRead.HasValue && StopForEarlyResponse(earlyResponse, writeState);
            }
            catch
            {
                await ReleaseUnusedSourceAsync(pendingOpen, openedSession, pendingRead, buffer, sourceCts, ct)
                    .ConfigureAwait(false);
                throw;
            }
            finally
            {
                headerWriter.Dispose();
            }

            if (stopped)
            {
                await ReleaseUnusedSourceAsync(pendingOpen, openedSession, pendingRead, buffer, sourceCts, ct)
                    .ConfigureAwait(false);
                return;
            }

            if (pendingOpen != null)
            {
                try
                {
                    openedSession = await pendingOpen.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    writeState?.MarkBodySourceFailed();
                    throw Http11RequestException.FromBodySource(ex);
                }
            }

            using var session = openedSession;
            await WriteStreamedBodyAsync(
                    request.Content,
                    request.WithheldTrailerNames,
                    bodyWriteMode,
                    session,
                    buffer ?? RentSendBuffer(bodyWriteMode, sendBufferBytes),
                    firstRead,
                    bytesWithHead,
                    stream,
                    writeState,
                    sendBufferBytes,
                    earlyResponse,
                    ct)
                .ConfigureAwait(false);
        }

        /// <summary>Opens the body source; a synchronous failure is returned as a failed task.</summary>
        private static ValueTask<RequestBodyReadSession> StartOpen(UHttpRequestBody content, CancellationToken ct)
        {
            try
            {
                return content.OpenReadSessionAsync(ct);
            }
            catch (Exception ex)
            {
                return new ValueTask<RequestBodyReadSession>(Task.FromException<RequestBodyReadSession>(ex));
            }
        }

        /// <summary>Starts a read of the body source; a synchronous failure is returned as a failed task.</summary>
        private static ValueTask<int> StartRead(
            RequestBodyReadSession session,
            Memory<byte> destination,
            CancellationToken ct)
        {
            try
            {
                return session.ReadAsync(destination, ct);
            }
            catch (Exception ex)
            {
                return new ValueTask<int>(Task.FromException<int>(ex));
            }
        }

        /// <summary>
        /// Releases a body source whose first read will not be sent (the head write failed, or an early final
        /// response arrived). A source still working is cancelled and waited for, because a retry reopens the
        /// same body and a seekable one would be rewound under the running read. Once
        /// <paramref name="ct"/> fired nothing retries here, so a source that ignores its token does not hold
        /// the request: the release then follows whenever the source ends.
        /// </summary>
        private static async Task ReleaseUnusedSourceAsync(
            Task<RequestBodyReadSession> pendingOpen,
            RequestBodyReadSession session,
            Task<int> pendingRead,
            byte[] buffer,
            CancellationTokenSource sourceCts,
            CancellationToken ct)
        {
            var release = ReleaseWhenSourceEndsAsync(pendingOpen, session, pendingRead, buffer);
            if (release.IsCompleted)
                return;

            try
            {
                sourceCts.Cancel();
            }
            catch (AggregateException)
            {
                // A callback of the caller's source threw; the request already failed for another reason.
            }

            // Not AbandonableTask: that one records abandoned socket I/O and holds back new sockets (#369).
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(static state => ((TaskCompletionSource<bool>)state).TrySetResult(true), cancelled))
                await Task.WhenAny(release, cancelled.Task).ConfigureAwait(false);
        }

        /// <summary>
        /// Disposes the session and returns the buffer once neither the open nor the read uses them. Never
        /// fails: a fault of the source here is a consequence of the request that already ended.
        /// </summary>
        private static async Task ReleaseWhenSourceEndsAsync(
            Task<RequestBodyReadSession> pendingOpen,
            RequestBodyReadSession session,
            Task<int> pendingRead,
            byte[] buffer)
        {
            try
            {
                if (pendingOpen != null)
                    session = await pendingOpen.ConfigureAwait(false);
                if (pendingRead != null)
                    await pendingRead.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Observed; see the summary.
            }

            ByteArrayPool.Return(buffer);
            try
            {
                session?.Dispose();
            }
            catch (Exception)
            {
                // The body marked itself unusable (RequestBodyReadSession); see the summary.
            }
        }

        /// <summary>
        /// Most body bytes of one write: <see cref="StreamingOptions.DefaultStreamingSendBufferBytes"/> once it
        /// was assigned, else what fits a write of <see cref="GetDefaultWriteBytes"/>.
        /// </summary>
        private static int GetSendBufferBytes(
            StreamingOptions options,
            RequestBodyWriteMode bodyWriteMode,
            Stream stream)
        {
            if (options.IsStreamingSendBufferBytesSet)
                return options.DefaultStreamingSendBufferBytes;

            int writeBytes = GetDefaultWriteBytes(stream);
            return bodyWriteMode.Kind == RequestBodyWriteKind.Chunked
                ? writeBytes - ChunkSizeLineBytes - ChunkTrailingBytes
                : writeBytes;
        }

        internal static int GetDefaultWriteBytes(Stream stream) =>
            stream is SslStream ? DefaultSslStreamWriteBytes : DefaultWriteBytes;

        /// <summary>
        /// Rents the send buffer of a streamed body: chunk data has room for its framing around it, a known
        /// length never needs more than the whole body.
        /// </summary>
        private static byte[] RentSendBuffer(RequestBodyWriteMode bodyWriteMode, int sendBufferBytes) =>
            ByteArrayPool.Rent(bodyWriteMode.Kind == RequestBodyWriteKind.Chunked
                ? checked(ChunkSizeLineBytes + sendBufferBytes + ChunkTrailingBytes)
                : (int)Math.Min(bodyWriteMode.KnownLength.Value, sendBufferBytes));

        /// <summary>
        /// Where the next body read goes. A known-length body is never read past its Content-Length
        /// (RFC 9112 Section 6.2), so no byte beyond it can be sent.
        /// </summary>
        private static Memory<byte> NextReadTarget(
            RequestBodyWriteMode bodyWriteMode,
            byte[] buffer,
            int sendBufferBytes,
            long bytesSent)
        {
            return bodyWriteMode.Kind == RequestBodyWriteKind.Chunked
                ? new Memory<byte>(buffer, ChunkSizeLineBytes, sendBufferBytes)
                : new Memory<byte>(buffer, 0, (int)Math.Min(bodyWriteMode.KnownLength.Value - bytesSent, sendBufferBytes));
        }

        /// <summary>
        /// The wire bytes of <paramref name="bytesRead"/> body bytes read into <see cref="NextReadTarget"/>:
        /// as they are for a known length, else one chunk, its framing written around the data in the same
        /// buffer (RFC 9112 Section 7.1).
        /// </summary>
        private static ReadOnlyMemory<byte> FrameBodyBytes(
            RequestBodyWriteMode bodyWriteMode,
            byte[] buffer,
            int bytesRead)
        {
            if (bodyWriteMode.Kind != RequestBodyWriteKind.Chunked)
                return new ReadOnlyMemory<byte>(buffer, 0, bytesRead);

            int start = ChunkSizeLineBytes;
            buffer[--start] = (byte)'\n';
            buffer[--start] = (byte)'\r';
            for (int size = bytesRead; size > 0; size >>= 4)
            {
                int digit = size & 0xF;
                buffer[--start] = (byte)(digit < 10 ? '0' + digit : 'A' + digit - 10);
            }

            int end = ChunkSizeLineBytes + bytesRead;
            buffer[end++] = (byte)'\r';
            buffer[end++] = (byte)'\n';
            return new ReadOnlyMemory<byte>(buffer, start, end - start);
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

        private static void AppendHeaders(
            ref PooledHeaderWriter headerWriter,
            UHttpRequest request,
            RequestBodyWriteMode bodyWriteMode,
            bool hasRequestTrailers,
            ProxyHop hop)
        {
            // A forwarded or tunneled request takes its form from the hop, never from metadata (#834).
            bool absoluteForm = hop.OmitsCallerProxyAuthorization ? hop.IsForward : IsProxyAbsoluteForm(request);

            // 1. Request line: METHOD /path HTTP/1.1\r\n. The target is checked before anything is
            // written (RFC 9112 Section 3.2, #636).
            var requestTarget = GetRequestTarget(request, absoluteForm);
            ValidateRequestTarget(requestTarget);
            headerWriter.Append(request.Method.ToUpperString());
            headerWriter.Append(' ');
            headerWriter.Append(requestTarget);
            headerWriter.Append(" HTTP/1.1\r\n");

            // 2. Host header, exactly one and first (RFC 9112 Section 3.2; #628).
            var callerHost = ResolveCallerHost(request, absoluteForm);
            var hostValue = callerHost ?? HttpAuthority.HostFromUri(request.Uri);
            ValidateHeader("Host", hostValue);
            headerWriter.Append("Host: ");
            headerWriter.Append(hostValue);
            if (callerHost == null && !HttpAuthority.IsDefaultPort(request.Uri))
            {
                // Written in place: HttpAuthority.FromUri builds two strings per request here (#120).
                headerWriter.Append(':');
                headerWriter.AppendLong(request.Uri.Port);
            }

            headerWriter.Append("\r\n");

            // 3. User headers — framing headers are transport-owned in 22a; Host was written above.
            var proxyAuthorization = hop.ProxyAuthorization;
            foreach (var field in request.Headers.Fields)
            {
                var name = field.Name;

                // Proxy-Authorization is for the next-hop proxy only (RFC 9110 Section 11.7.2): the
                // transport's own value takes the place of the caller's, or nothing does (#834).
                if (hop.OmitsCallerProxyAuthorization &&
                    string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    AppendProxyAuthorization(ref headerWriter, proxyAuthorization);
                    proxyAuthorization = null;
                    continue;
                }

                if (IsFramingHeader(name) ||
                    string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase) ||
                    (hasRequestTrailers && string.Equals(name, "Trailer", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var values = field.Values;
                for (int i = 0; i < values.Count; i++)
                {
                    var value = values[i];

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

            AppendProxyAuthorization(ref headerWriter, proxyAuthorization);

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
            {
                AppendDeclaredTrailerHeader(
                    ref headerWriter, request.Content.DeclaredTrailerNames, request.WithheldTrailerNames);
            }

            // 5. Auto-add User-Agent
            if (!request.Headers.Contains("User-Agent"))
                headerWriter.Append("User-Agent: " + ProtocolDefaults.UserAgentProduct + "\r\n");

            // 6. Auto-add Connection: keep-alive
            if (!request.Headers.Contains("Connection"))
                headerWriter.Append("Connection: keep-alive\r\n");

            // 7. End of headers
            headerWriter.Append("\r\n");
        }

        private static void AppendProxyAuthorization(ref PooledHeaderWriter headerWriter, string value)
        {
            if (value == null)
                return;

            ValidateHeader("Proxy-Authorization", value);
            headerWriter.Append("Proxy-Authorization: ");
            headerWriter.Append(value);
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

        /// <summary>
        /// Writes a body read from <paramref name="session"/>, one stream write per read. Each chunk leaves
        /// with its size line and its CRLF (#634); the last chunk, the trailers and the final CRLF follow in
        /// one more write (RFC 9112 Section 7.1).
        /// </summary>
        /// <param name="content">The body; its trailer provider runs after the last read.</param>
        /// <param name="withheldTrailerNames">Trailers of the body this request does not send; null is none.</param>
        /// <param name="bodyWriteMode">Known length or chunked.</param>
        /// <param name="session">The open body source; the caller disposes it.</param>
        /// <param name="buffer">A <see cref="RentSendBuffer"/> buffer. This method owns and releases it.</param>
        /// <param name="firstRead">The first read when it was already started into the buffer, else null.</param>
        /// <param name="bytesSentWithHead">Body bytes the caller already sent with the head.</param>
        /// <param name="stream">The connection stream.</param>
        /// <param name="writeState">Records how far the body got; may be null.</param>
        /// <param name="sendBufferBytes">The most body bytes of one read and its write.</param>
        /// <param name="earlyResponse">Checked before each read this method starts (RFC 9112 Section 9.5).</param>
        /// <param name="ct">Cancels the body.</param>
        private static async Task WriteStreamedBodyAsync(
            UHttpRequestBody content,
            IReadOnlyList<string> withheldTrailerNames,
            RequestBodyWriteMode bodyWriteMode,
            RequestBodyReadSession session,
            byte[] buffer,
            ValueTask<int>? firstRead,
            long bytesSentWithHead,
            Stream stream,
            Http11RequestWriteState writeState,
            int sendBufferBytes,
            EarlyResponseProbe earlyResponse,
            CancellationToken ct)
        {
            bool chunked = bodyWriteMode.Kind == RequestBodyWriteKind.Chunked;
            long bytesSent = bytesSentWithHead;
            Task pendingWrite = null;
            try
            {
                while (chunked || bytesSent < bodyWriteMode.KnownLength.Value)
                {
                    // Stopping here leaves the message incomplete (the rest of the Content-Length, or the last
                    // chunk and the trailers): the connection is closed after the response (#1164).
                    if (!firstRead.HasValue && StopForEarlyResponse(earlyResponse, writeState))
                        return;

                    int bytesRead;
                    try
                    {
                        var target = NextReadTarget(bodyWriteMode, buffer, sendBufferBytes, bytesSent);
                        var read = firstRead ?? session.ReadAsync(target, ct);
                        firstRead = null;
                        bytesRead = await read.ConfigureAwait(false);

                        // A broken source must not make the message longer than its framing says.
                        if (bytesRead < 0 || bytesRead > target.Length)
                            throw new InvalidOperationException("The request body stream returned an invalid read count.");
                    }
                    catch (Exception ex)
                    {
                        // A body source fault is the request's, never the connection's: not a stale
                        // connection, not retried (#666, #669).
                        writeState?.MarkBodySourceFailed();
                        throw Http11RequestException.FromBodySource(ex);
                    }

                    if (bytesRead == 0)
                    {
                        if (chunked)
                            break;

                        writeState?.MarkBodySourceFailed();
                        throw new Http11RequestException(
                            "Request body ended before the declared Content-Length was fully produced.");
                    }

                    await Http11RequestWriteRace.WriteAsync(
                            stream,
                            FrameBodyBytes(bodyWriteMode, buffer, bytesRead),
                            ct,
                            out pendingWrite)
                        .ConfigureAwait(false);
                    writeState?.RecordBodyBytesWritten(bytesRead);
                    bytesSent += bytesRead;
                }
            }
            finally
            {
                Http11RequestWriteRace.ReleaseBuffer(buffer, pendingWrite);
            }

            if (!chunked)
                return;

            var trailerWriter = new PooledHeaderWriter(InitialHeadBytes);
            try
            {
                trailerWriter.Append("0\r\n");
                AppendRequestTrailers(ref trailerWriter, content.TrailerProvider, withheldTrailerNames, writeState);
                trailerWriter.Append("\r\n");
                await trailerWriter.WriteToAsync(stream, ct).ConfigureAwait(false);
            }
            finally
            {
                trailerWriter.Dispose();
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

        private static void AppendDeclaredTrailerHeader(
            ref PooledHeaderWriter headerWriter,
            IReadOnlyList<string> declaredTrailerNames,
            IReadOnlyList<string> withheldTrailerNames)
        {
            var value = TrailerFieldValidator.BuildTrailerHeaderValue(declaredTrailerNames, withheldTrailerNames);
            if (value == null)
                return;

            headerWriter.Append("Trailer: ");
            headerWriter.Append(value);
            headerWriter.Append("\r\n");
        }

        private static void AppendRequestTrailers(
            ref PooledHeaderWriter headerWriter,
            Func<HttpHeaders> trailerProvider,
            IReadOnlyList<string> withheldTrailerNames,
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

            foreach (var field in trailers.Fields)
            {
                var name = field.Name;
                if (TrailerFieldValidator.IsOmittedRequestTrailer(name, withheldTrailerNames))
                    continue;

                var values = field.Values;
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
        /// The caller's Host value, or null when the request carries the URI's authority
        /// (<see cref="HttpAuthority"/>; RFC 9112 Section 3.2, #628). More than one caller value
        /// is a request HTTP/1.1 cannot send, direct or proxied. An absolute-form request (forward
        /// proxy) carries the target URI's authority whatever single value the caller set, because
        /// the two must agree (RFC 9112 Section 3.2.2). Otherwise a single caller value overrides the
        /// URI authority (A-label IDN host, single-bracketed IPv6 literal, #46).
        /// </summary>
        private static string ResolveCallerHost(UHttpRequest request, bool absoluteForm)
        {
            if (request.Headers.Contains("Host"))
            {
                var values = request.Headers.GetFieldValues("Host");
                if (values.Count > 1)
                {
                    // The caller's fault, InvalidRequest (#669): RFC 9112 Section 3.2 allows one Host.
                    // Checked before the proxy override so the same request fails the same way
                    // whether it goes direct or through a forward proxy.
                    throw new Http11RequestException(
                        "The request carries " + values.Count.ToString(CultureInfo.InvariantCulture) +
                        " Host header values; HTTP/1.1 allows exactly one.");
                }

                if (values.Count == 1 && !absoluteForm)
                    return values[0];
            }

            return null;
        }

        /// <summary>
        /// The Expect field value without its 100-continue members (RFC 9110 Section 10.1.1, #629);
        /// empty when no other expectation remains.
        /// </summary>
        private static string RemoveExpectContinueMember(string value)
        {
            string result = string.Empty;
            var members = new HttpFieldListTokenizer(value.AsSpan());
            while (members.MoveNext())
            {
                var member = members.Current;
                if (!member.Equals("100-continue".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    result = result.Length == 0 ? member.ToString() : result + ", " + member.ToString();
            }

            return result;
        }

        private static bool IsProxyAbsoluteForm(UHttpRequest request)
        {
            return request.MetadataView != null &&
                request.MetadataView.TryGetValue(RequestMetadataKeys.ProxyAbsoluteForm, out var absoluteFormObj) &&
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

        private static string GetRequestTarget(UHttpRequest request, bool absoluteForm)
        {
            if (absoluteForm)
            {
                // RFC 9112 Section 3.2.2: the absolute URI, with the same ASCII authority as Host.
                var pathAndQuery = request.Uri.PathAndQuery;
                return request.Uri.Scheme + "://" + HttpAuthority.FromUri(request.Uri) +
                       (string.IsNullOrEmpty(pathAndQuery) ? "/" : pathAndQuery);
            }

            var path = request.Uri.PathAndQuery;
            return string.IsNullOrEmpty(path) ? "/" : path;
        }

        /// <summary>
        /// Builds a head or a trailer section in one pooled buffer. A struct, so a request allocates no
        /// writer (#630): it is mutable, so keep it in one local and pass it by <c>ref</c>, never copy it.
        /// </summary>
        private struct PooledHeaderWriter
        {
            // Grows with the caller's own headers only; the cap turns a runaway value into a clear error.
            private const int MaxBufferBytes = 64 * 1024 * 1024;

            private byte[] _buffer;
            private int _written;

            // The last raced write over the buffer (#633): still running after an abandon, it keeps the
            // buffer out of the pool.
            private Task _pendingWrite;

            public PooledHeaderWriter(int initialCapacity)
            {
                _buffer = ByteArrayPool.Rent(initialCapacity);
                _written = 0;
                _pendingWrite = null;
            }

            public void Append(string value)
            {
                if (string.IsNullOrEmpty(value))
                    return;

                Reserve(EncodingHelper.GetLatin1ByteCount(value));
                _written += EncodingHelper.GetLatin1Bytes(value, _buffer.AsSpan(_written));
            }

            public void Append(char value)
            {
                if (value > 255)
                    throw new ArgumentException(
                        $"Header character U+{(int)value:X4} is not a valid Latin-1 octet.");
                Reserve(1);
                _buffer[_written++] = (byte)value;
            }

            public void Append(ReadOnlySpan<byte> value)
            {
                if (value.IsEmpty)
                    return;

                Reserve(value.Length);
                value.CopyTo(_buffer.AsSpan(_written));
                _written += value.Length;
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

                Append(digits.Slice(pos));
            }

            public ValueTask WriteToAsync(Stream stream, CancellationToken ct) =>
                Http11RequestWriteRace.WriteAsync(
                    stream, new ReadOnlyMemory<byte>(_buffer, 0, _written), ct, out _pendingWrite);

            /// <summary>Releases the buffer once; a second call does nothing.</summary>
            public void Dispose()
            {
                var buffer = _buffer;
                _buffer = null;
                _written = 0;
                if (buffer != null)
                    Http11RequestWriteRace.ReleaseBuffer(buffer, _pendingWrite);
            }

            private void Reserve(int count)
            {
                if (_buffer.Length - _written >= count)
                    return;

                long required = (long)_written + count;
                if (required > MaxBufferBytes)
                    throw new InvalidOperationException("The request head or trailer section exceeds 64 MiB.");

                // Doubling keeps many small appends linear.
                var grown = ByteArrayPool.Rent((int)Math.Max(required, _buffer.Length * 2L));
                Buffer.BlockCopy(_buffer, 0, grown, 0, _written);
                ByteArrayPool.Return(_buffer);
                _buffer = grown;
            }
        }
    }
}
