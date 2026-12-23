using System;
using System.Buffers;
using System.Net;
using System.Text;
using System.Threading;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Represents an HTTP response.
    /// </summary>
    public class UHttpResponse : IDisposable
    {
        /// <summary> Gets the HTTP status code of the response. </summary>
        public HttpStatusCode StatusCode { get; }
        /// <summary> Gets the headers returned in the response. </summary>
        public HttpHeaders Headers { get; }

        /// <summary>
        /// Trailer headers received after the response body.
        /// </summary>
        public HttpHeaders Trailers { get; }

        /// <summary>
        /// Response body sequence. This is the primary body representation.
        /// </summary>
        /// <remarks>
        /// The returned <see cref="ReadOnlySequence{T}"/> is valid only for the lifetime of
        /// this <see cref="UHttpResponse"/>. Disposing this response returns the underlying
        /// pooled buffers to <see cref="System.Buffers.ArrayPool{T}.Shared"/>. Any segment
        /// references held past <see cref="Dispose()"/> point to memory that may be reused for
        /// unrelated purposes — this is use-after-pool-return and will cause data corruption.
        /// Always consume the body before or within a <c>using</c> block. A response that is never
        /// disposed does not return its buffers: its finalizer leaves them to the garbage collector,
        /// so a sequence still held after the response itself became unreachable stays intact.
        /// </remarks>
        public ReadOnlySequence<byte> Body
        {
            get
            {
                ThrowIfDisposed();
                return _body;
            }
        }

        /// <summary> Gets the elapsed time taken to complete the request and receive the response. </summary>
        public TimeSpan ElapsedTime { get; }

        /// <summary>
        /// The original request that generated this response.
        /// </summary>
        /// <remarks>
        /// Requests are not pooled or re-leased: a request object is never handed to another caller
        /// after its send completes. The property is only usable while the response is alive: once
        /// <see cref="Dispose()"/> has been called the getter throws <see cref="ObjectDisposedException"/>.
        /// A request created via <see cref="UHttpClient.CreateRequest"/> is itself disposed when its
        /// send completes (see <see cref="UHttpRequest"/>), so treat the returned reference as read-only
        /// context for the response and do not mutate or re-send it.
        /// <para>After a followed redirect this is the request of the last hop, and its
        /// <see cref="UHttpRequest.Content"/> is the body that hop sent. When an interceptor gave the hop that body
        /// (<see cref="UHttpRequest.WithLeasedBody(System.Buffers.IMemoryOwner{byte}, int)"/>,
        /// <see cref="UHttpRequest.WithStreamBody"/>), it was released when the dispatch of the hop ended:
        /// <c>Content</c> still returns it, and its <see cref="UHttpRequestBody.IsEmpty"/> and
        /// <see cref="UHttpRequestBody.Length"/> stay valid, but its data is gone
        /// (<see cref="UHttpRequest.TryGetBufferedContent"/> throws <see cref="ObjectDisposedException"/> for a
        /// leased body, and a stream is closed unless it was passed with <c>leaveOpen</c>). A body the hop shares
        /// with the request that was sent is released with that request, not with the hop.</para>
        /// </remarks>
        public UHttpRequest Request
        {
            get
            {
                ThrowIfDisposed();
                return _request;
            }
        }

        private readonly UHttpRequest _request;

        /// <summary>
        /// Error that occurred during the request, if any.
        /// Null if the request succeeded.
        /// </summary>
        public UHttpError Error { get; }

        private ReadOnlySequence<byte> _body;
        private IDisposable _segmentedBodyOwner;
        private readonly object _disposeCallbackGate = new object();
        private Action _onDispose;
        private int _disposed;
        // null until TryGetCharsetEncoding first runs, then the resolved Encoding or UnsupportedCharset.
        private object _charsetResolution;

        private static readonly object UnsupportedCharset = new object();

        /// <summary>
        /// Creates a buffered response over <paramref name="body"/>. The memory stays the caller's: it is not
        /// copied and never returned to a pool, so it must not change while the response is in use.
        /// </summary>
        /// <param name="statusCode">The HTTP status code.</param>
        /// <param name="headers">The response headers, or null for none.</param>
        /// <param name="body">The response body.</param>
        /// <param name="elapsedTime">The time the request took.</param>
        /// <param name="request">The request this response answers.</param>
        /// <param name="error">The error that occurred during the request, if any.</param>
        /// <param name="bodyFromPool">Obsolete and ignored: <paramref name="body"/> is never returned to a pool,
        /// whatever the value. Do not pass it; it is kept for compatibility and will be removed in v1.2.</param>
        /// <param name="trailers">The trailer headers, or null for none.</param>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        public UHttpResponse(
            HttpStatusCode statusCode,
            HttpHeaders headers,
            ReadOnlyMemory<byte> body,
            TimeSpan elapsedTime,
            UHttpRequest request,
            UHttpError error = null,
            bool bodyFromPool = false,
            HttpHeaders trailers = null)
        {
            StatusCode = statusCode;
            Headers = headers ?? new HttpHeaders();
            Trailers = trailers ?? HttpHeaders.Empty;
            _body = body.IsEmpty
                ? ReadOnlySequence<byte>.Empty
                : new ReadOnlySequence<byte>(body);
            ElapsedTime = elapsedTime;
            _request = request ?? throw new ArgumentNullException(nameof(request));
            Error = error;
        }

        /// <summary>
        /// Creates a response that owns its body: <paramref name="segmentedBodyOwner"/> is disposed with the
        /// response. A pooled array goes in through an <see cref="ArrayPoolMemoryOwner{T}"/>.
        /// </summary>
        internal UHttpResponse(
            HttpStatusCode statusCode,
            HttpHeaders headers,
            ReadOnlySequence<byte> body,
            IDisposable segmentedBodyOwner,
            TimeSpan elapsedTime,
            UHttpRequest request,
            UHttpError error = null,
            HttpHeaders trailers = null)
        {
            StatusCode = statusCode;
            Headers = headers ?? new HttpHeaders();
            Trailers = trailers ?? HttpHeaders.Empty;
            _body = body;
            _segmentedBodyOwner = segmentedBodyOwner;
            ElapsedTime = elapsedTime;
            _request = request ?? throw new ArgumentNullException(nameof(request));
            Error = error;
        }

        /// <summary>
        /// Returns true if the status code is in the 2xx range.
        /// </summary>
        public bool IsSuccessStatusCode =>
            (int)StatusCode >= 200 && (int)StatusCode < 300;

        /// <summary>
        /// Returns true if an error occurred during the request.
        /// </summary>
        public bool IsError => Error != null;

        /// <summary>
        /// Get the response body as a UTF-8 string.
        /// Returns null if body is empty.
        /// </summary>
        public string GetBodyAsString()
        {
            var body = Body;
            if (body.IsEmpty)
                return null;

            string text;
            if (body.IsSingleSegment)
            {
                text = Encoding.UTF8.GetString(body.FirstSpan);
            }
            else
            {
                text = DecodeSegments(Encoding.UTF8, body);
            }

            // Keeps this response, and so its pooled body buffers, alive until decoding is done (#582).
            GC.KeepAlive(this);
            return text;
        }

        /// <summary>
        /// Get the response body as a string using the specified encoding.
        /// Returns null if body is empty.
        /// </summary>
        public string GetBodyAsString(Encoding encoding)
        {
            if (encoding == null) throw new ArgumentNullException(nameof(encoding));

            var body = Body;
            if (body.IsEmpty)
                return null;

            string text;
            if (body.IsSingleSegment)
            {
                text = encoding.GetString(body.FirstSpan);
            }
            else
            {
                text = DecodeSegments(encoding, body);
            }

            // Keeps this response, and so its pooled body buffers, alive until decoding is done (#582).
            GC.KeepAlive(this);
            return text;
        }

        // Decodes a multi-segment body into the text encoding.GetString gives for the same bytes in one piece, without
        // building that piece where the encoding allows it (#578).
        private static string DecodeSegments(Encoding encoding, ReadOnlySequence<byte> body)
        {
            if (encoding is SingleByteCharsetEncoding singleByte)
            {
                return string.Create(checked((int)body.Length), (singleByte, body), static (chars, state) =>
                {
                    foreach (var segment in state.body)
                    {
                        state.singleByte.Decode(segment.Span, chars);
                        chars = chars.Slice(segment.Length);
                    }
                });
            }

            if (!DecodesAlikeInPieces(encoding))
                return DecodeFlattened(encoding, body);

            // Two passes, as GetString makes: the length first, then the characters straight into the string.
            var decoder = encoding.GetDecoder();
            var length = CountChars(decoder, body);
            decoder.Reset();
            return string.Create(length, (decoder, body), static (chars, state) =>
            {
                foreach (var segment in state.body)
                    chars = chars.Slice(state.decoder.GetChars(segment.Span, chars, flush: false));
                state.decoder.GetChars(ReadOnlySpan<byte>.Empty, chars, flush: true);
            });
        }

        // The runtime's own encodings carry a split character from one call to the next. A caller's Encoding may not: the
        // base GetDecoder keeps no state. A fallback other than a plain replacement can see where a piece starts
        // (DecoderFallbackException.Index), and a longer replacement would outgrow the buffer in CountChars.
        private static bool DecodesAlikeInPieces(Encoding encoding)
        {
            return encoding.GetType().Assembly == typeof(Encoding).Assembly
                && encoding.DecoderFallback is DecoderReplacementFallback replacement
                && replacement.MaxCharCount <= 1;
        }

        private static int CountChars(Decoder decoder, ReadOnlySequence<byte> body)
        {
            // A byte gives at most one character here; the margin is for a character begun in the previous piece.
            const int margin = 8;
            Span<char> scratch = stackalloc char[1024];
            long count = 0;
            foreach (var segment in body)
            {
                var bytes = segment.Span;
                while (!bytes.IsEmpty)
                {
                    var piece = bytes.Slice(0, Math.Min(bytes.Length, scratch.Length - margin));
                    count += decoder.GetChars(piece, scratch, flush: false);
                    bytes = bytes.Slice(piece.Length);
                }
            }

            count += decoder.GetChars(ReadOnlySpan<byte>.Empty, scratch, flush: true);
            return checked((int)count);
        }

        private static string DecodeFlattened(Encoding encoding, ReadOnlySequence<byte> body)
        {
            var length = checked((int)body.Length);
            var bytes = ByteArrayPool.Rent(length);
            try
            {
                body.CopyTo(bytes);
                return encoding.GetString(bytes, 0, length);
            }
            finally
            {
                ByteArrayPool.Return(bytes);
            }
        }

        /// <summary>
        /// Resolves the character encoding named by the Content-Type header's charset parameter.
        /// </summary>
        /// <param name="encoding">
        /// The encoding to decode the body with: UTF-8 when the Content-Type names no charset (or there is no
        /// Content-Type), the named encoding when this runtime can decode it, or <c>null</c> when it cannot.
        /// </param>
        /// <returns>
        /// <c>false</c> when a charset is named but this runtime has no encoding for it (an unknown name, or a code
        /// page missing from the player, such as shift_jis without the I18N assemblies); <c>true</c> otherwise.
        /// </returns>
        /// <remarks>
        /// The media type parameters are parsed (RFC 9110 Section 8.3.1): they are split on ';' outside
        /// quoted strings, the parameter name is matched to "charset" case-insensitively, and a
        /// quoted-string value is unquoted (Section 5.6.4). The first charset parameter wins; a parameter
        /// such as x-charset, or "charset=" inside another parameter's quoted value, is ignored.
        /// ISO-8859-1 (and its registered aliases such as latin1) and windows-1252 are decoded by TurboHTTP itself,
        /// so they resolve in every player. The result is resolved on the first call and cached for the
        /// lifetime of the response; a later change to <see cref="Headers"/> is not seen. An unsupported charset
        /// is reported once per process through the TurboHTTP diagnostics sink (<see cref="UHttpDiagnostics"/>).
        /// </remarks>
        public bool TryGetCharsetEncoding(out Encoding encoding)
        {
            var resolution = Volatile.Read(ref _charsetResolution);
            if (resolution == null)
            {
                // Racing first calls resolve the same header to the same answer; the first published one is kept.
                resolution = ResolveCharsetEncoding(Headers.Get("Content-Type"));
                resolution = Interlocked.CompareExchange(ref _charsetResolution, resolution, null) ?? resolution;
            }

            encoding = resolution as Encoding;
            return encoding != null;
        }

        /// <summary>
        /// Returns the character encoding named by the Content-Type header's charset parameter: UTF-8 when no
        /// charset is named, or <c>null</c> when a charset is named that this runtime cannot decode.
        /// See <see cref="TryGetCharsetEncoding"/> for the parsing and caching rules.
        /// </summary>
        /// <remarks>
        /// Check the result for <c>null</c> before passing it to <see cref="GetBodyAsString(Encoding)"/>, which
        /// throws <see cref="ArgumentNullException"/> for a null encoding.
        /// </remarks>
        public Encoding GetCharsetEncoding()
        {
            return TryGetCharsetEncoding(out var encoding) ? encoding : null;
        }

        /// <summary>
        /// Detect the character encoding from the Content-Type header's charset parameter.
        /// Falls back to UTF-8 if no charset is specified or the charset is not recognized.
        /// </summary>
        /// <remarks>
        /// Kept for compatibility: the name reads as the HTTP Content-Encoding (gzip, br), and a charset this runtime
        /// cannot decode silently becomes UTF-8 here. Use <see cref="GetCharsetEncoding"/> or
        /// <see cref="TryGetCharsetEncoding"/>, which report it. An unsupported charset is still written once to the
        /// diagnostics sink.
        /// </remarks>
        [Obsolete("Use GetCharsetEncoding or TryGetCharsetEncoding, which tell an unsupported charset from UTF-8.")]
        public Encoding GetContentEncoding()
        {
            return TryGetCharsetEncoding(out var encoding) ? encoding : Encoding.UTF8;
        }

        private static object ResolveCharsetEncoding(string contentType)
        {
            if (string.IsNullOrEmpty(contentType))
                return Encoding.UTF8;

            var charset = FindCharsetParameter(contentType);
            if (string.IsNullOrEmpty(charset))
                return Encoding.UTF8;

            var builtIn = SingleByteCharsetEncoding.FromName(charset);
            if (builtIn != null)
                return builtIn;

            try
            {
                return Encoding.GetEncoding(charset);
            }
            catch (Exception ex)
            {
                // Unity players link only the built-in encodings unless the project adds the I18N assemblies (#580).
                // The charset name is peer-controlled header text, so it stays out of the message.
                TurboDiagnostics.LogOnce(
                    TurboDiagnostics.OnceUnsupportedCharset,
                    "TurboHTTP: a response named a charset this runtime cannot decode (" + TurboDiagnostics.Describe(ex)
                    + "); GetCharsetEncoding returns null for it. Code pages such as shift_jis need the I18N assemblies "
                    + "in Unity players. Reported once.");
                return UnsupportedCharset;
            }
        }

        /// <summary>
        /// Returns the unquoted value of the first charset parameter of a Content-Type field value, or null
        /// (#579). Whitespace around a parameter name or before its value is tolerated, as before; an
        /// unterminated quoted string ends the parse.
        /// </summary>
        private static string FindCharsetParameter(string contentType)
        {
            // The media type (type "/" subtype) is made of tokens, so the first ';' ends it.
            var i = contentType.IndexOf(';');
            if (i < 0)
                return null;

            var length = contentType.Length;
            i++;
            while (i < length)
            {
                while (i < length && IsOws(contentType[i]))
                    i++;

                var nameStart = i;
                while (i < length && contentType[i] != '=' && contentType[i] != ';')
                    i++;

                var nameEnd = i;
                while (nameEnd > nameStart && IsOws(contentType[nameEnd - 1]))
                    nameEnd--;

                if (i >= length || contentType[i] == ';')
                {
                    // A parameter without '=' carries no value.
                    i++;
                    continue;
                }

                i++; // '='
                while (i < length && IsOws(contentType[i]))
                    i++;

                var isCharset = nameEnd - nameStart == 7
                    && string.Compare(contentType, nameStart, "charset", 0, 7, StringComparison.OrdinalIgnoreCase) == 0;

                string value = null;
                if (i < length && contentType[i] == '"')
                {
                    // quoted-string = DQUOTE *( qdtext / quoted-pair ) DQUOTE (RFC 9110 Section 5.6.4).
                    i++;
                    StringBuilder unquoted = isCharset ? new StringBuilder() : null;
                    var closed = false;
                    while (i < length)
                    {
                        var c = contentType[i];
                        if (c == '"')
                        {
                            closed = true;
                            i++;
                            break;
                        }

                        if (c == '\\' && i + 1 < length)
                        {
                            i++;
                            c = contentType[i];
                        }

                        unquoted?.Append(c);
                        i++;
                    }

                    if (!closed)
                        return null;

                    value = unquoted?.ToString();
                }
                else
                {
                    var valueStart = i;
                    while (i < length && contentType[i] != ';')
                        i++;

                    var valueEnd = i;
                    while (valueEnd > valueStart && IsOws(contentType[valueEnd - 1]))
                        valueEnd--;

                    if (isCharset)
                        value = contentType.Substring(valueStart, valueEnd - valueStart);
                }

                if (isCharset)
                    return value;

                // Skip anything after a quoted value up to the next parameter.
                while (i < length && contentType[i] != ';')
                    i++;
                i++;
            }

            return null;
        }

        private static bool IsOws(char c) => c == ' ' || c == '\t';

        /// <summary>
        /// Throws an exception if the response is not successful or has an error.
        /// </summary>
        public void EnsureSuccessStatusCode()
        {
            if (IsError)
            {
                throw new UHttpException(Error);
            }

            if (!IsSuccessStatusCode)
            {
                var errorMsg = $"HTTP request failed with status {(int)StatusCode} {StatusCode}";
                var error = new UHttpError(
                    UHttpErrorType.HttpError,
                    errorMsg,
                    statusCode: StatusCode
                );
                throw new UHttpException(error);
            }
        }

        /// <inheritdoc/>
        public override string ToString()
        {
            return $"{(int)StatusCode} {StatusCode} ({ElapsedTime.TotalMilliseconds:F0}ms)";
        }

        internal void AttachRequestRelease(Action releaseAction)
        {
            if (releaseAction == null)
                return;

            var releaseImmediately = false;
            lock (_disposeCallbackGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    releaseImmediately = true;
                }
                else
                {
                    _onDispose = (Action)Delegate.Combine(_onDispose, releaseAction);
                }
            }

            if (releaseImmediately)
                releaseAction();
        }

        /// <summary>Finalizer: pooled buffers of a response that was not disposed are left to the garbage collector.</summary>
        ~UHttpResponse()
        {
            Dispose(false);
        }

        /// <summary>Releases the body and returns pooled buffers. Idempotent. The body must not be used afterwards.</summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (!disposing)
            {
                // Finalizer path (#582): nothing is returned to the pool. Body is a ReadOnlySequence
                // that does not keep this response alive, so a caller may still read these buffers;
                // returning them would let another rent overwrite the bytes under it. Pooled arrays
                // are counted with ByteArrayPool.Abandon so the #292 leak counter stays exact, then
                // left to the GC. An owner that cannot abandon is dropped, never disposed here.
                var abandoned = Interlocked.Exchange(ref _segmentedBodyOwner, null);
                (abandoned as IAbandonableBufferOwner)?.AbandonToGc();
                return;
            }

            // Release the detached body owner (for example SegmentedBuffer or an
            // ArrayPool-backed response-body owner).
            // A throwing owner (a custom DetachedBufferedBody owner) must not skip the request release
            // below (#537), so the callback runs in finally and the owner's exception still surfaces.
            var owner = Interlocked.Exchange(ref _segmentedBodyOwner, null);
            try
            {
                owner?.Dispose();
            }
            finally
            {
                _body = ReadOnlySequence<byte>.Empty;
                InvokeDisposeCallback();
            }
        }

        private void InvokeDisposeCallback()
        {
            // IMPORTANT: Only invoke managed callbacks on the explicit-Dispose path.
            // The _onDispose callback triggers ReleaseResponseHold -> TryCompleteLease,
            // which disposes the request's owned body content (possibly returning pooled
            // buffers under a lock). Invoking this from the finalizer thread risks deadlock
            // (finalizer blocked on a lock held by a GC-waiting thread) and accessing
            // partially-finalized objects. If the user forgets Dispose(), the request's
            // lease never completes and its owned body content is not disposed eagerly.
            // (The finalizer path returned above.)
            Action callback;
            lock (_disposeCallbackGate)
            {
                callback = _onDispose;
                _onDispose = null;
            }

            callback?.Invoke();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(UHttpResponse));
        }

        /// <summary>
        /// ISO-8859-1 and windows-1252 decoded without <see cref="Encoding.GetEncoding(string)"/>, which can miss them
        /// in a stripped player (#580). A character with no byte in the code page encodes as '?' (0x3F).
        /// </summary>
        private sealed class SingleByteCharsetEncoding : Encoding
        {
            // windows-1252 bytes 0x80-0x9F (the WHATWG and Windows table; the five unassigned bytes keep their C1 code
            // point). Every other byte is the ISO-8859-1 code point of the same value. Numeric values, not a string:
            // a Win64 IL2CPP player lost the high byte of these code points (#1645). Declared before the instances that
            // use it, because static fields initialize in textual order.
            private static readonly ushort[] Windows1252High =
            {
                0x20AC, 0x0081, 0x201A, 0x0192, 0x201E, 0x2026, 0x2020, 0x2021,
                0x02C6, 0x2030, 0x0160, 0x2039, 0x0152, 0x008D, 0x017D, 0x008F,
                0x0090, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2013, 0x2014,
                0x02DC, 0x2122, 0x0161, 0x203A, 0x0153, 0x009D, 0x017E, 0x0178
            };

            private static readonly SingleByteCharsetEncoding Latin1 =
                new SingleByteCharsetEncoding(28591, "iso-8859-1", "Western European (ISO)", null);

            private static readonly SingleByteCharsetEncoding Windows1252 =
                new SingleByteCharsetEncoding(1252, "windows-1252", "Western European (Windows)", Windows1252High);

            private readonly string _webName;
            private readonly string _encodingName;
            private readonly ushort[] _high;

            private SingleByteCharsetEncoding(int codePage, string webName, string encodingName, ushort[] high)
                : base(codePage)
            {
                _webName = webName;
                _encodingName = encodingName;
                _high = high;
            }

            /// <summary>
            /// The encoding for an ISO-8859-1 alias registered with IANA, or a windows-1252 label; otherwise null.
            /// </summary>
            internal static Encoding FromName(string charset)
            {
                switch (charset.ToLowerInvariant())
                {
                    case "iso-8859-1":
                    case "iso_8859-1":
                    case "iso_8859-1:1987":
                    case "iso-ir-100":
                    case "latin1":
                    case "l1":
                    case "ibm819":
                    case "cp819":
                    case "csisolatin1":
                        return Latin1;
                    case "windows-1252":
                    case "cswindows1252":
                    case "cp1252":
                    case "x-cp1252":
                        return Windows1252;
                    default:
                        return null;
                }
            }

            public override string WebName => _webName;
            public override string BodyName => _webName;
            public override string HeaderName => _webName;
            public override string EncodingName => _encodingName;
            public override bool IsSingleByte => true;

            public override int GetByteCount(char[] chars, int index, int count)
            {
                CheckRange(chars, index, count, nameof(chars));
                return count;
            }

            public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
            {
                CheckRange(chars, charIndex, charCount, nameof(chars));
                CheckOutput(bytes, byteIndex, charCount, nameof(bytes));
                for (var i = 0; i < charCount; i++)
                    bytes[byteIndex + i] = ToByte(chars[charIndex + i]);
                return charCount;
            }

            public override int GetCharCount(byte[] bytes, int index, int count)
            {
                CheckRange(bytes, index, count, nameof(bytes));
                return count;
            }

            public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
            {
                CheckRange(bytes, byteIndex, byteCount, nameof(bytes));
                CheckOutput(chars, charIndex, byteCount, nameof(chars));
                Decode(bytes.AsSpan(byteIndex, byteCount), chars.AsSpan(charIndex));
                return byteCount;
            }

            /// <summary>Decodes every byte into the start of <paramref name="chars"/>, which must be as long.</summary>
            internal void Decode(ReadOnlySpan<byte> bytes, Span<char> chars)
            {
                for (var i = 0; i < bytes.Length; i++)
                {
                    // An int local and an if, not `cond ? high[...] : (char)b`: that merges a 16-bit and an 8-bit value on
                    // the IL stack, the other suspect for the high byte an IL2CPP player lost (#1645).
                    int value = bytes[i];
                    if (_high != null && value >= 0x80 && value < 0xA0)
                        value = _high[value - 0x80];
                    chars[i] = (char)value;
                }
            }

            public override int GetMaxByteCount(int charCount)
            {
                if (charCount < 0)
                    throw new ArgumentOutOfRangeException(nameof(charCount));
                return charCount;
            }

            public override int GetMaxCharCount(int byteCount)
            {
                if (byteCount < 0)
                    throw new ArgumentOutOfRangeException(nameof(byteCount));
                return byteCount;
            }

            private byte ToByte(char c)
            {
                int value = c;
                if (value <= 0xFF && (_high == null || value < 0x80 || value >= 0xA0))
                    return (byte)value;

                if (_high != null)
                {
                    for (var i = 0; i < _high.Length; i++)
                    {
                        if (_high[i] == value)
                            return (byte)(0x80 + i);
                    }
                }

                return (byte)'?';
            }

            private static void CheckRange<T>(T[] array, int index, int count, string name)
            {
                if (array == null)
                    throw new ArgumentNullException(name);
                if (index < 0 || count < 0 || index > array.Length - count)
                    throw new ArgumentOutOfRangeException(name);
            }

            private static void CheckOutput<T>(T[] array, int index, int count, string name)
            {
                if (array == null)
                    throw new ArgumentNullException(name);
                if (index < 0 || index > array.Length)
                    throw new ArgumentOutOfRangeException(name);
                if (array.Length - index < count)
                    throw new ArgumentException("The output buffer is too small.", name);
            }
        }
    }
}
