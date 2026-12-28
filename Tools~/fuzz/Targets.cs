using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.JSON.Lite;
using TurboHTTP.Middleware;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Unity.Decoders;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tools.Fuzz
{
    /// <summary>
    /// An input the oracle rejects: an exception type the parser must never throw, a hang, or a
    /// broken invariant. Every target lets this (and any exception it does not expect) escape, so
    /// libFuzzer and the mutation loop record the input as a crash.
    /// </summary>
    internal sealed class FuzzFindingException : Exception
    {
        public FuzzFindingException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// The fuzz targets. Each one feeds a peer-controlled byte sequence to one parser and accepts only
    /// the typed failures that parser documents; anything else escapes as a finding.
    /// </summary>
    internal static class Targets
    {
        /// <summary>One async operation inside a target is bounded by this; a longer one is a hang.</summary>
        internal const int HangMilliseconds = 10_000;

        // Bounds for the WebSocket targets: small enough that a hostile length cannot exhaust memory in
        // the fuzzing process, large enough for every seed.
        private const int WsMaxFrameSize = 64 * 1024;
        private const int WsMaxMessageSize = 256 * 1024;
        private const int WsMaxFragments = 64;

        /// <summary>Set by <c>replay --trace</c>: print each expected failure (seed corpus QA).</summary>
        internal static bool Trace;

        private static void Expected(Exception ex)
        {
            if (Trace)
                Console.WriteLine($"  expected {RootCause(ex).GetType().Name}: {RootCause(ex).Message}");
        }

        internal static readonly IReadOnlyDictionary<string, Action<byte[]>> All =
            new SortedDictionary<string, Action<byte[]>>(StringComparer.Ordinal)
            {
                ["h1-response"] = data => Sync.Run(() => H1ResponseAsync(data)),
                ["h1-chunked-body"] = data => Sync.Run(() => H1ChunkedBodyAsync(data)),
                ["hpack"] = Hpack,
                ["h2-frames"] = data => Sync.Run(() => H2FramesAsync(data)),
                ["h2-connection"] = data => Sync.Run(() => H2ConnectionAsync(data)),
                ["ws-frames"] = data => Sync.Run(() => WsFramesAsync(data)),
                ["ws-inflate"] = WsInflate,
                ["json"] = Json,
                ["set-cookie"] = SetCookie,
                ["cache-headers"] = CacheHeaders,
                ["auth-challenge"] = AuthChallenge,
                ["connect-reply"] = data => Sync.Run(() => ConnectReplyAsync(data)),
                ["ws-handshake"] = data => Sync.Run(() => WsHandshakeAsync(data)),
                ["inflate-layer"] = data => Sync.Run(() => InflateLayerAsync(data)),
                ["wav"] = data => Sync.Run(() => PcmDecoderAsync(data, new WavPcmDecoder())),
                ["aiff"] = data => Sync.Run(() => PcmDecoderAsync(data, new AiffPcmDecoder())),
            };

        /// <summary>
        /// The per-read cap a read-size input byte picks (1..64) for the stream-fed targets (#890): the first byte,
        /// or the second after the h1-response method byte. Every read of the rest of the input returns at most
        /// this many bytes, so headers and frames split at every offset.
        /// </summary>
        internal static int ReadSize(byte first) => (first % 64) + 1;

        /// <summary>Input: [read size][bytes]. The bytes after the first, each read capped at <see cref="ReadSize"/>.</summary>
        private static Stream ReadLimited(byte[] data) =>
            new ReadLimitedStream(new MemoryStream(data, 1, data.Length - 1, writable: false), ReadSize(data[0]));

        /// <summary>The request methods the first h1-response input byte selects, in HttpMethod order.</summary>
        private static readonly HttpMethod[] H1Methods =
        {
            HttpMethod.GET, HttpMethod.POST, HttpMethod.PUT, HttpMethod.DELETE, HttpMethod.PATCH, HttpMethod.HEAD, HttpMethod.OPTIONS,
        };

        // --- HTTP/1.1 (RFC 9112) ---

        /// <summary>
        /// The whole response as the transport reads it: ParseHeadAsync (status line, header fields with
        /// obs-fold and bare LF, 1xx interim responses, framing by Content-Length / Transfer-Encoding), then
        /// Http11ResponseBodySource over the same reader (body and chunked trailers), for the request method
        /// the first byte picks (HEAD and 2xx framing differ). Every stream read, and the caller's body
        /// buffer, is capped at the size the second byte picks (<see cref="ReadSize"/>, #890).
        /// Input: [method][read size][raw response bytes].
        /// </summary>
        private static async Task H1ResponseAsync(byte[] data)
        {
            if (data.Length == 0)
                return;

            var method = H1Methods[data[0] % H1Methods.Length];
            int bodyOffset = Math.Min(2, data.Length);
            int readSize = data.Length > 1 ? ReadSize(data[1]) : 1;
            using var stream = new ReadLimitedStream(
                new MemoryStream(data, bodyOffset, data.Length - bodyOffset, writable: false), readSize);
            try
            {
                using var head = await Http11ResponseParser.ParseHeadAsync(stream, method, CancellationToken.None)
                    .ConfigureAwait(false);
                if (head.Headers == null)
                    throw new FuzzFindingException("parsed response without headers");

                await using var source = new Http11ResponseBodySource(
                    head, settleConnection: null, settleState: null, CancellationToken.None, TimeSpan.FromSeconds(30));
                await ReadH1BodyAsync(source, readSize, data.Length).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsH1Failure(ex))
            {
                Expected(ex);
            }
        }

        /// <summary>
        /// The streaming chunked decoder (Http11ResponseBodySource): chunk-size lines, extensions,
        /// CRLF terminators and the trailer section, read through a caller buffer whose size the first
        /// input byte picks (1..64) so chunk boundaries fall at every offset.
        /// Input: [read size][chunked body bytes].
        /// </summary>
        private static async Task H1ChunkedBodyAsync(byte[] data)
        {
            if (data.Length == 0)
                return;

            int readSize = ReadSize(data[0]);
            using var stream = new MemoryStream(data, 1, data.Length - 1, writable: false);
            var reader = new BufferedStreamReader(stream);
            reader.BeginBody();
            using var head = new ParsedResponseHead(reader)
            {
                StatusCode = 200,
                Headers = HttpHeaders.Empty,
                KeepAlive = false,
                BodyKind = Http11ResponseBodyKind.Chunked
            };
            // No connection to settle: the decoder runs over the reader alone (#675).
            await using var source = new Http11ResponseBodySource(
                head, settleConnection: null, settleState: null, CancellationToken.None, TimeSpan.FromSeconds(30));
            try
            {
                await ReadH1BodyAsync(source, readSize, data.Length).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsH1Failure(ex))
            {
                Expected(ex);
            }
        }

        // Reads the body to its end, then the trailers, through a caller buffer of readSize bytes.
        private static async Task ReadH1BodyAsync(Http11ResponseBodySource source, int readSize, int inputLength)
        {
            var buffer = new byte[readSize];
            long total = 0;
            while (true)
            {
                int read = await source.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (read < 0 || read > readSize)
                    throw new FuzzFindingException($"ReadAsync returned {read} for a {readSize}-byte buffer");
                total += read;
                if (total > inputLength)
                    throw new FuzzFindingException($"decoded {total} body bytes from a {inputLength}-byte input");
            }

            var trailers = await source.GetTrailersAsync(CancellationToken.None).ConfigureAwait(false);
            if (trailers == null)
                throw new FuzzFindingException("GetTrailersAsync returned null after a complete body");
        }

        /// <summary>
        /// The failures the HTTP/1.1 parser and body source document: IOException (truncated input,
        /// limits), FormatException (malformed syntax), NotSupportedException (a transfer coding other
        /// than chunked), raw or wrapped in UHttpException the way RawSocketTransport maps them.
        /// </summary>
        private static bool IsH1Failure(Exception ex)
        {
            if (ex is FuzzFindingException)
                return false;
            var root = RootCause(ex);
            return root is IOException || root is FormatException || root is NotSupportedException || root is Http11ResponseException ||
                (root is UHttpException && root.InnerException == null);
        }

        // --- HPACK (RFC 7541) ---

        /// <summary>
        /// A sequence of header blocks decoded on one decoder, so the dynamic table (insertion,
        /// eviction, size updates) carries state between blocks. Input: repeated [u16 BE length][block];
        /// a short tail is one more block. The first COMPRESSION_ERROR ends the connection.
        /// </summary>
        private static void Hpack(byte[] data)
        {
            var decoder = new HpackDecoder();
            var headers = new List<(string Name, string Value)>();
            int pos = 0;
            try
            {
                while (pos < data.Length)
                {
                    int length;
                    if (data.Length - pos < 2)
                    {
                        length = data.Length - pos;
                    }
                    else
                    {
                        length = Math.Min((data[pos] << 8) | data[pos + 1], data.Length - pos - 2);
                        pos += 2;
                    }

                    decoder.Decode(data, pos, length, headers);
                    foreach (var (name, value) in headers)
                    {
                        if (name == null || value == null)
                            throw new FuzzFindingException("decoded a null header name or value");
                    }

                    pos += length;
                }
            }
            catch (HpackDecodingException ex)
            {
                Expected(ex);
            }
        }

        // --- HTTP/2 frames (RFC 9113) ---

        /// <summary>
        /// The frame codec (9-octet header, 24-bit length, reserved bit, SETTINGS_MAX_FRAME_SIZE) and
        /// the SETTINGS payload parser with value validation. Input: [read size][a server frame stream].
        /// </summary>
        private static async Task H2FramesAsync(byte[] data)
        {
            if (data.Length == 0)
                return;

            using var stream = ReadLimited(data);
            // The connection's reader: small frames through its buffer, large payloads read past their end.
            var codec = new Http2FrameCodec(stream, Http2FrameCodec.ConnectionReadBufferBytes);
            var settings = new Http2Settings();
            try
            {
                while (true)
                {
                    Http2FrameReadLease next;
                    while (!codec.TryReadFrame(Http2Constants.DefaultMaxFrameSize, out next))
                        codec.CompleteRead(await codec.ReadMoreAsync(CancellationToken.None).ConfigureAwait(false));

                    using var lease = next;
                    var frame = lease.Frame;
                    if (frame.Length < 0 || frame.Length > Http2Constants.DefaultMaxFrameSize)
                        throw new FuzzFindingException($"frame length {frame.Length} passed the size check");
                    if (frame.StreamId < 0)
                        throw new FuzzFindingException("reserved stream-id bit leaked into StreamId");

                    if (frame.Type == Http2FrameType.Settings && !frame.HasFlag(Http2FrameFlags.Ack))
                    {
                        foreach (var (id, value) in Http2Settings.ParsePayload(frame.Payload, frame.Length))
                            settings.Apply(id, value);
                    }
                }
            }
            catch (IOException ex)
            {
                Expected(ex);
            }
            catch (Http2ProtocolException ex)
            {
                Expected(ex);
            }
            finally
            {
                codec.ReleaseReadBuffer();
            }
        }

        /// <summary>
        /// The whole HTTP/2 read loop: an Http2Connection over an in-memory stream, a GET on stream 1,
        /// then the input as the server's frames (HEADERS/CONTINUATION padding and priority, DATA
        /// padding and flow control, SETTINGS, PING, GOAWAY, RST_STREAM, WINDOW_UPDATE, PUSH_PROMISE).
        /// The input ends in EOF, so every dispatch must finish; one that does not is a hang. A failure
        /// whose root cause is not a protocol, compression or I/O error is a finding.
        /// Input: [read size][the server's frames]; every read the read loop makes is capped at the read size.
        /// </summary>
        private static async Task H2ConnectionAsync(byte[] data)
        {
            if (data.Length == 0)
                return;

            var stream = new H2FuzzStream(data, inputOffset: 1, maxRead: ReadSize(data[0]));
            var options = new Http2Options { PingInterval = TimeSpan.Zero };
            var connection = new Http2Connection(stream, options, new StreamingOptions());
            var handler = new FuzzHttpHandler();
            try
            {
                await Bounded(connection.InitializeAsync(CancellationToken.None), "InitializeAsync").ConfigureAwait(false);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://fuzz.test/"));
                var dispatch = connection.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None);
                try
                {
                    await Bounded(dispatch, "DispatchAsync").ConfigureAwait(false);
                }
                catch (FuzzFindingException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ExpectH2Failure(ex, "DispatchAsync");
                }

                if (handler.BodyTask != null)
                {
                    try
                    {
                        await Bounded(handler.BodyTask, "response body").ConfigureAwait(false);
                    }
                    catch (FuzzFindingException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        ExpectH2Failure(ex, "response body");
                    }
                }

                if (handler.Error != null)
                    ExpectH2Failure(handler.Error, "OnResponseError");
            }
            finally
            {
                connection.Dispose();
                stream.OpenGate();
            }
        }

        private static void ExpectH2Failure(Exception ex, string where)
        {
            var root = RootCause(ex);
            if (root is Http2ProtocolException || root is HpackDecodingException || root is IOException ||
                root is OperationCanceledException || root is UHttpException)
            {
                Expected(ex);
                return;
            }

            throw new FuzzFindingException($"{where} failed with {root.GetType().FullName}: {root.Message}", ex);
        }

        /// <summary>Unwraps UHttpException.HttpError.InnerException and single AggregateExceptions.</summary>
        private static Exception RootCause(Exception ex)
        {
            while (true)
            {
                if (ex is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
                    ex = aggregate.InnerExceptions[0];
                else if (ex is UHttpException http && http.HttpError?.InnerException != null)
                    ex = http.HttpError.InnerException;
                else
                    return ex;
            }
        }

        private static async Task Bounded(Task task, string what)
        {
            using (var timer = new CancellationTokenSource())
            {
                if (await Task.WhenAny(task, Task.Delay(HangMilliseconds, timer.Token)).ConfigureAwait(false) != task)
                    throw new FuzzFindingException($"hang: {what} did not complete within {HangMilliseconds} ms after EOF");
                timer.Cancel();
            }

            await task.ConfigureAwait(false);
        }

        // --- WebSocket (RFC 6455, RFC 7692) ---

        /// <summary>
        /// Server frames through the frame reader (opcodes, RSV bits, masking, 7/16/64-bit lengths,
        /// control-frame rules), the message assembler (fragmentation, interleaved control frames,
        /// UTF-8) and permessage-deflate for RSV1 messages. Input: [read size][a server frame stream].
        /// </summary>
        private static async Task WsFramesAsync(byte[] data)
        {
            if (data.Length == 0)
                return;

            using var stream = ReadLimited(data);
            using var reader = new WebSocketFrameReader(WsMaxFrameSize, allowedRsvMask: 0x40,
                rejectMaskedServerFrames: true, maxMessageSize: WsMaxMessageSize);
            var assembler = new MessageAssembler(WsMaxMessageSize, WsMaxFragments);
            using var deflate = NegotiatedDeflate();
            try
            {
                while (true)
                {
                    var lease = await reader.ReadAsync(stream, assembler, CancellationToken.None).ConfigureAwait(false);
                    if (lease == null)
                        return;

                    var frame = lease.Frame;

                    // The payload of a fragment is in the assembler, so take the size on the wire: a 14-byte header at most.
                    if (lease.FrameByteCount > WsMaxFrameSize + 14)
                        throw new FuzzFindingException($"frame of {lease.FrameByteCount} bytes passed the size check");
                    if (frame.IsControlFrame && (frame.PayloadLength > 125 || !frame.IsFinal))
                        throw new FuzzFindingException("oversized or fragmented control frame accepted");

                    if (!assembler.TryAssemble(lease, out var message))
                        continue;

                    using (message)
                    {
                        if (message.Payload.Length > WsMaxMessageSize)
                            throw new FuzzFindingException($"message of {message.Payload.Length} bytes passed the limit");
                        if (message.IsRsv1Set)
                        {
                            using var inflated = deflate.TransformInbound(message.Payload, message.Opcode, message.RsvBits);
                            CheckInflated(inflated);
                        }
                    }
                }
            }
            catch (WebSocketException ex)
            {
                Expected(ex);
            }
            catch (WebSocketProtocolException ex)
            {
                Expected(ex);
            }
            catch (IOException ex)
            {
                Expected(ex);
            }
        }

        /// <summary>
        /// permessage-deflate inflate alone, several messages on one negotiated extension. Every input runs
        /// twice: each message on a fresh context (server_no_context_takeover, DeflateStream), then all on
        /// one kept window (context takeover, ContextTakeoverInflater). Input: repeated [u16 BE length][payload];
        /// each payload is a compressed message body (RSV1 set, the 00 00 ff ff tail stripped).
        /// </summary>
        private static void WsInflate(byte[] data)
        {
            InflateMessages(data, keepWindow: false);
            InflateMessages(data, keepWindow: true);
        }

        private static void InflateMessages(byte[] data, bool keepWindow)
        {
            using var deflate = NegotiatedDeflate(keepWindow);
            int pos = 0;
            try
            {
                while (pos < data.Length)
                {
                    int length;
                    if (data.Length - pos < 2)
                    {
                        length = data.Length - pos;
                    }
                    else
                    {
                        length = Math.Min((data[pos] << 8) | data[pos + 1], data.Length - pos - 2);
                        pos += 2;
                    }

                    using var inflated = deflate.TransformInbound(
                        new ReadOnlyMemory<byte>(data, pos, length), WebSocketOpcode.Binary, 0x40);
                    CheckInflated(inflated);
                    pos += length;
                }
            }
            catch (WebSocketException ex)
            {
                // TransformInbound wraps whatever the inflater throws. The managed one rejects bad data with
                // InvalidDataException only, so an index, overflow or argument fault inside is a defect.
                if (keepWindow && ex.InnerException != null && ex.InnerException is not InvalidDataException)
                    throw new FuzzFindingException("the kept-window inflater failed with an undocumented exception", ex);

                Expected(ex);
            }
        }

        private static PerMessageDeflateExtension NegotiatedDeflate(bool keepWindow = false)
        {
            // The default options offer server_no_context_takeover and need it in the response. Without it in
            // both, messages may refer back to earlier ones (RFC 7692 Section 7.1.1.1).
            var options = keepWindow ? new PerMessageDeflateOptions(serverNoContextTakeover: false) : null;
            var response = new Dictionary<string, string>();
            if (!keepWindow)
                response["server_no_context_takeover"] = null;

            var deflate = new PerMessageDeflateExtension(options, WsMaxMessageSize);
            if (!deflate.AcceptNegotiation(new WebSocketExtensionParameters("permessage-deflate", response)))
            {
                deflate.Dispose();
                throw new FuzzFindingException("permessage-deflate rejected a valid server response");
            }

            return deflate;
        }

        private static void CheckInflated(System.Buffers.IMemoryOwner<byte> inflated)
        {
            if (inflated != null && inflated.Memory.Length > WsMaxMessageSize)
                throw new FuzzFindingException($"inflated {inflated.Memory.Length} bytes past the {WsMaxMessageSize}-byte limit");
        }

        // --- LiteJson (RFC 8259) ---

        /// <summary>The LiteJson reader: grammar, escapes, numbers, the nesting cap. Input: UTF-8 text.</summary>
        private static void Json(byte[] data)
        {
            try
            {
                new JsonReader(Encoding.UTF8.GetString(data)).Parse();
            }
            catch (JsonParseException ex)
            {
                Expected(ex);
            }
        }

        // --- Cookies (RFC 6265) ---

        private static readonly Uri[] CookieOrigins =
        {
            new Uri("https://www.example.com/a/b/c"),
            new Uri("http://example.com/"),
            new Uri("https://sub.www.example.com/a"),
            new Uri("http://192.0.2.1/x/"),
            new Uri("http://localhost:8080/"),
        };

        // Fixed clock: Expires dates and Max-Age resolve the same way on every run.
        private static readonly DateTime CookieNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// Set-Cookie parsing and storage (CookieJar.StoreFromSetCookieHeaders: attributes, Domain and
        /// Path rules, Expires dates, Max-Age, prefixes, limits) and the Cookie header the jar then builds
        /// (GetCookieHeader: domain and path match, Secure, SameSite). Input: [origin selector] then
        /// Set-Cookie field values separated by LF, ISO-8859-1. The jar ignores a malformed field, so no
        /// exception may escape; a Cookie header with CR, LF or NUL, or any cookie sent to a host the
        /// origins cannot set cookies for, is a finding.
        /// </summary>
        private static void SetCookie(byte[] data)
        {
            if (data.Length == 0)
                return;

            var origin = CookieOrigins[data[0] % CookieOrigins.Length];
            var values = Lines(data, 1);
            var now = CookieNow;
            using var jar = new CookieJar(16, 64, isPublicSuffix: null, useRegisteredPublicSuffixList: true, utcNow: () => now);
            jar.StoreFromSetCookieHeaders(origin, values);

            CheckCookieHeader(jar.GetCookieHeader(origin, HttpMethod.GET, isCrossSiteRequest: false), "same origin");
            CheckCookieHeader(jar.GetCookieHeader(new Uri(origin, "/"), HttpMethod.POST, isCrossSiteRequest: true), "cross-site POST");
            CheckCookieHeader(jar.GetCookieHeader(new Uri("http://www.example.com/a/b/c/d"), HttpMethod.GET, isCrossSiteRequest: false), "cleartext");
            now = CookieNow.AddYears(1);
            CheckCookieHeader(jar.GetCookieHeader(origin, HttpMethod.GET, isCrossSiteRequest: false), "a year later");

            // No origin above domain-matches other.test, so nothing the input stored may reach it (RFC 6265 5.3 step 6).
            now = CookieNow;
            var foreign = jar.GetCookieHeader(new Uri("https://other.test/"), HttpMethod.GET, isCrossSiteRequest: false);
            if (!string.IsNullOrEmpty(foreign))
                throw new FuzzFindingException($"a cookie stored for {origin.Host} was sent to other.test");
        }

        private static void CheckCookieHeader(string header, string where)
        {
            if (header == null)
                return;
            for (int i = 0; i < header.Length; i++)
            {
                char c = header[i];
                if (c == '\r' || c == '\n' || c == '\0')
                    throw new FuzzFindingException($"{where}: Cookie header carries control character 0x{(int)c:x2}");
            }
        }

        // --- Cache header fields (RFC 9111) ---

        private static readonly DateTime CacheNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan MaxDeltaSeconds = TimeSpan.FromSeconds(2147483648d);

        /// <summary>
        /// The response freshness inputs of the private cache: the Cache-Control directive list (quoted
        /// strings, duplicates, delta-seconds saturation, RFC 9111 5.2), Age (5.1), Expires and Date
        /// (5.3, the HTTP-date forms), the expiry arithmetic over them (4.2.1, 4.2.3) and Vary (4.1, see
        /// CheckVary). Input: header
        /// field lines "name: value" separated by LF, ISO-8859-1; a line HttpHeaders refuses is skipped.
        /// The parsers are total: any exception, or a delta past the 2^31 cap, is a finding.
        /// </summary>
        private static void CacheHeaders(byte[] data)
        {
            var headers = new HttpHeaders();
            foreach (var line in Lines(data, 0))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                try
                {
                    headers.Add(line.Substring(0, colon).Trim(), line.Substring(colon + 1).Trim());
                }
                catch (ArgumentException)
                {
                    // Not a field the header reader would have produced: not a cache input.
                }
            }

            var directives = CacheInterceptor.ParseCacheControl(headers.GetValues("Cache-Control"));
            CheckDelta(directives.MaxAge, "max-age");
            CheckDelta(directives.StaleWhileRevalidate, "stale-while-revalidate");
            CheckDelta(directives.MinFresh, "min-fresh");
            if (directives.MaxAgeInvalid && directives.MaxAge.HasValue)
                throw new FuzzFindingException("max-age is both invalid and set");

            int age = CacheInterceptor.ParseAgeSeconds(headers);
            if (age < 0)
                throw new FuzzFindingException($"Age parsed as {age}");

            CacheInterceptor.ResolveExpiry(CacheNow, directives, headers);
            CacheInterceptor.ResolveExpiry(DateTime.MaxValue.AddDays(-1), directives, headers);
            CacheInterceptor.ResolveExpiry(DateTime.MinValue.AddDays(1), directives, headers);

            foreach (var name in new[] { "Date", "Expires", "Last-Modified" })
            {
                if (CacheInterceptor.TryParseHttpDate(headers.Get(name), out var utc) && utc.Kind != DateTimeKind.Utc)
                    throw new FuzzFindingException($"{name} parsed to a {utc.Kind} date");
            }

            CheckVary(headers);
        }

        private static bool IsHex(string text, int length)
        {
            if (text.Length != length)
                return false;
            foreach (char c in text)
            {
                if (!Uri.IsHexDigit(c))
                    return false;
            }

            return true;
        }

        // At most this many distinct names in one Vary (CacheInterceptor.MaxVaryHeaders).
        private const int MaxVaryNames = 32;

        /// <summary>
        /// Vary (RFC 9111 4.1): the nominated names, the variant signature round trip and the vary key built
        /// from the same fields as request headers. A name list that is not distinct, lower-case and ordinal
        /// sorted, a signature that does not round-trip, or a key part that is not "~" or a hash (keys hold
        /// only hashes of request values, #465) is a finding.
        /// </summary>
        private static void CheckVary(HttpHeaders headers)
        {
            if (!CacheInterceptor.TryResolveVary(headers, out var names, out bool wildcard) || wildcard)
                return;
            if (names.Length > MaxVaryNames)
                throw new FuzzFindingException($"Vary resolved to {names.Length} names");
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i].Length == 0 || names[i] != names[i].ToLowerInvariant())
                    throw new FuzzFindingException("Vary name is empty or not lower-case");
                if (i > 0 && string.CompareOrdinal(names[i - 1], names[i]) >= 0)
                    throw new FuzzFindingException("Vary names are not distinct and ordinal sorted");
            }

            var parsed = CacheInterceptor.ParseSignature(CacheInterceptor.BuildSignature(names));
            if (parsed.Length != names.Length)
                throw new FuzzFindingException($"signature of {names.Length} names parsed back as {parsed.Length}");
            for (int i = 0; i < names.Length; i++)
            {
                if (!string.Equals(parsed[i], names[i], StringComparison.Ordinal))
                    throw new FuzzFindingException("signature did not round-trip");
            }

            // The key is "name=part;" per name in order, part "~" (no such request field) or the 32 hex digits of a
            // truncated SHA-256: never a request value verbatim.
            var key = CacheInterceptor.BuildVaryKey(headers, names);
            int at = 0;
            foreach (var name in names)
            {
                if (string.CompareOrdinal(key, at, name + "=", 0, name.Length + 1) != 0)
                    throw new FuzzFindingException("vary key does not list the nominated names in order");
                at += name.Length + 1;
                int end = key.IndexOf(';', at);
                if (end < 0)
                    throw new FuzzFindingException("vary key part is not terminated by ';'");
                string part = key.Substring(at, end - at);
                if (part != "~" && !IsHex(part, 32))
                    throw new FuzzFindingException($"vary key part of {part.Length} chars is neither '~' nor a hash");
                at = end + 1;
            }

            if (at != key.Length)
                throw new FuzzFindingException("vary key has bytes after the last part");
        }

        private static void CheckDelta(TimeSpan? delta, string name)
        {
            if (delta.HasValue && (delta.Value < TimeSpan.Zero || delta.Value > MaxDeltaSeconds))
                throw new FuzzFindingException($"{name} parsed to {delta.Value} (delta-seconds are 0..2^31)");
        }

        // --- Authentication challenges (RFC 9110 11.6.1, 11.7.1) ---

        /// <summary>
        /// AuthChallengeParser.OffersScheme over WWW-Authenticate / Proxy-Authenticate field values
        /// (challenge lists, auth-params, token68, quoted strings with commas and escapes). Input: the
        /// scheme to look for, then the field values, separated by LF, ISO-8859-1. The parser is total:
        /// any exception is a finding, and so is an answer that depends on the scheme's case (RFC 9110
        /// 11.1) or a match on a value that does not contain the scheme at all.
        /// </summary>
        private static void AuthChallenge(byte[] data)
        {
            var lines = Lines(data, 0);
            if (lines.Count == 0)
                return;

            string scheme = lines[0];
            var values = lines.GetRange(1, lines.Count - 1);
            bool offered = AuthChallengeParser.OffersScheme(values, scheme);
            if (offered && !ContainsIgnoreCase(values, scheme))
                throw new FuzzFindingException($"OffersScheme matched a scheme of {scheme.Length} chars no value contains");
            if (IsAscii(scheme) &&
                (AuthChallengeParser.OffersScheme(values, scheme.ToUpperInvariant()) != offered ||
                 AuthChallengeParser.OffersScheme(values, scheme.ToLowerInvariant()) != offered))
                throw new FuzzFindingException("OffersScheme depends on the scheme's case");
        }

        private static bool ContainsIgnoreCase(List<string> values, string text)
        {
            foreach (var value in values)
            {
                if (value.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        private static bool IsAscii(string text)
        {
            foreach (char c in text)
            {
                if (c > 0x7F)
                    return false;
            }

            return true;
        }

        // --- CONNECT replies (RFC 9110 9.3.6) ---

        /// <summary>
        /// ConnectReplyReader.ReadAsync, the proxy's reply to CONNECT: status line, fields, obs-fold,
        /// interim 1xx heads, the per-head limits, and the reply's framing and reuse answers
        /// (Content-Length list rules, Transfer-Encoding, Connection close / keep-alive). Input: the raw
        /// reply bytes. Only UHttpException escapes by contract; an interim status as the final reply,
        /// a negative length or a lost or altered byte after the reply is a finding.
        /// </summary>
        private static async Task ConnectReplyAsync(byte[] data)
        {
            using var connection = new ReadAheadStream(new MemoryStream(data, writable: false));
            ConnectReply reply;
            try
            {
                reply = await ConnectReplyReader.ReadAsync(connection, CancellationToken.None).ConfigureAwait(false);
            }
            catch (UHttpException ex)
            {
                Expected(ex);
                return;
            }

            if (reply.StatusCode < 100 || reply.StatusCode > 999 || (reply.StatusCode < 200 && reply.StatusCode != 101))
                throw new FuzzFindingException($"final CONNECT reply has status {reply.StatusCode}");
            using var rest = new MemoryStream();
            connection.CopyTo(rest);
            if (rest.Length >= data.Length || !data.AsSpan(data.Length - (int)rest.Length).SequenceEqual(rest.ToArray()))
                throw new FuzzFindingException("the bytes after the reply are not the rest of the input");
            if (reply.TryGetContentLength(out long length) && length < 0)
                throw new FuzzFindingException($"Content-Length parsed as {length}");
            _ = reply.IsTunnelEstablished;
            _ = reply.HasTransferCoding;
            _ = reply.HasConnectionClose;
            _ = reply.CanRetryOnSameConnection;
        }

        // --- WebSocket opening handshake (RFC 6455 4.1, 4.2.2) ---

        private const int WsHandshakeHeaderBytes = 8 * 1024;
        private const int WsHandshakeErrorBodyBytes = 1024;
        private static readonly string[] WsSubProtocols = { "chat", "superchat" };

        /// <summary>
        /// WebSocketHandshakeValidator.ValidateAsync, the server's handshake response: the shared head
        /// reader, interim 1xx heads, 101 checks (Upgrade, Connection, Sec-WebSocket-Accept for the RFC
        /// 6455 4.2.2 example key, Sec-WebSocket-Protocol against the offer) and the bounded error body of
        /// a non-101 reply. Input: the raw response bytes. Every failure is a result, so no exception may
        /// escape; a success that is not a 101, a sub-protocol that was not offered or an error body past
        /// its bound is a finding.
        /// </summary>
        private static async Task WsHandshakeAsync(byte[] data)
        {
            using var stream = new MemoryStream(data, writable: false);
            var request = new WebSocketHandshakeRequest(
                new Uri("wss://fuzz.test/chat"), "dGhlIHNhbXBsZSBub25jZQ==", "/chat", "fuzz.test", WsSubProtocols,
                Array.Empty<byte>());
            var result = await WebSocketHandshakeValidator.ValidateAsync(
                stream, request, CancellationToken.None, WsHandshakeHeaderBytes, WsHandshakeErrorBodyBytes).ConfigureAwait(false);

            if (result == null)
                throw new FuzzFindingException("ValidateAsync returned null");
            if (result.Success && result.StatusCode != 101)
                throw new FuzzFindingException($"handshake accepted with status {result.StatusCode}");
            if (result.Success && result.NegotiatedSubProtocol != null && Array.IndexOf(WsSubProtocols, result.NegotiatedSubProtocol) < 0)
                throw new FuzzFindingException("handshake accepted a sub-protocol the client did not offer");
            if (result.ErrorBody != null && result.ErrorBody.Length > WsHandshakeErrorBodyBytes)
                throw new FuzzFindingException($"error body of {result.ErrorBody.Length} bytes past the {WsHandshakeErrorBodyBytes}-byte bound");
            if (result.PrefetchedBytes != null && result.PrefetchedBytes.Length > data.Length)
                throw new FuzzFindingException("prefetched more bytes than the input holds");
        }

        // --- gzip / deflate content coding (RFC 9110 8.4.1, RFC 1950, RFC 1951, RFC 1952) ---

        /// <summary>
        /// InflateLayerStream, one gzip or deflate content-coding layer: gzip member headers (FEXTRA,
        /// FNAME, FCOMMENT, FHCRC), CRC32 + ISIZE trailers, multi-member bodies, zlib headers and the
        /// Adler-32 trailer, raw DEFLATE, the bytes allowed after the end. Input: [mode][body], mode bit 0
        /// gzip, bit 1 the wire layer, bit 2 async reads, bits 3-6 the read size (1..32768 bytes, a power
        /// of two). InvalidDataException and IOException are the documented failures; anything else, or
        /// the wire layer charging more bytes than the input holds, is a finding.
        /// </summary>
        private static async Task InflateLayerAsync(byte[] data)
        {
            if (data.Length == 0)
                return;

            int mode = data[0];
            bool gzip = (mode & 1) != 0;
            bool wire = (mode & 2) != 0;
            bool async = (mode & 4) != 0;
            int readSize = 1 << ((mode >> 3) & 0x0F);
            var budget = new DecompressionBudget(long.MaxValue, long.MaxValue, CancellationToken.None);
            var source = new MemoryStream(data, 1, data.Length - 1, writable: false);
            using var layer = new InflateLayerStream(source, leaveOpen: false, gzip, budget, wire);
            var buffer = new byte[readSize];
            try
            {
                while (true)
                {
                    int read = async
                        ? await layer.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None).ConfigureAwait(false)
                        : layer.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                        break;
                    if (read < 0 || read > readSize)
                        throw new FuzzFindingException($"Read returned {read} for a {readSize}-byte buffer");
                }
            }
            catch (InvalidDataException ex)
            {
                Expected(ex);
            }
            catch (IOException ex)
            {
                Expected(ex);
            }

            if (budget.WireBytes > data.Length - 1)
                throw new FuzzFindingException($"charged {budget.WireBytes} wire bytes for a {data.Length - 1}-byte body");
        }

        /// <summary>
        /// WavPcmDecoder and AiffPcmDecoder (#1560), the managed PCM decoders a downloaded audio body goes
        /// through (RIFF WAVE fmt and data chunks, Apple AIFF 1.3 and AIFF-C COMM and SSND chunks). Input:
        /// the raw file. The documented failure is the decoder's outer InvalidOperationException, which wraps
        /// the decoder's own InvalidOperationException (a bounds check rejected the payload); an inner index,
        /// overflow or argument fault is a finding (PcmDecoderBoundsTests asserts the same). A decoded result
        /// must hold at least one byte of input per sample (the allocation is sized from the bytes present,
        /// never from a header count), whole frames, a positive channel count and sample rate, and every sample
        /// finite and within [-1, 1] (IEEE float WAV maps NaN and infinities to 0 and clamps the rest, #1615).
        /// DecodeAsync never touches AudioClip, so the target needs no Unity runtime.
        /// </summary>
        private static async Task PcmDecoderAsync(byte[] data, IAudioDecoder decoder)
        {
            DecodedAudio audio;
            try
            {
                audio = await decoder.DecodeAsync(data, CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                if (ex.InnerException == null || ex.InnerException.GetType() != typeof(InvalidOperationException))
                    throw new FuzzFindingException("the decoder failed with a fault other than its own bounds check", ex);
                Expected(ex);
                return;
            }

            if (audio.Channels < 1 || audio.SampleRate < 1)
                throw new FuzzFindingException($"decoded {audio.Channels} channels at {audio.SampleRate} Hz");
            if (audio.Samples.Length > data.Length)
                throw new FuzzFindingException($"decoded {audio.Samples.Length} samples from {data.Length} bytes");
            if (audio.Samples.Length % audio.Channels != 0 || audio.SampleFrames != audio.Samples.Length / audio.Channels)
                throw new FuzzFindingException($"{audio.Samples.Length} samples are not whole frames of {audio.Channels} channels");
            for (int i = 0; i < audio.Samples.Length; i++)
            {
                float sample = audio.Samples[i];
                if (float.IsNaN(sample) || float.IsInfinity(sample) || sample < -1f || sample > 1f)
                    throw new FuzzFindingException($"sample {i} is {sample}, outside the finite range [-1, 1]");
            }
        }

        /// <summary>The input after <paramref name="offset"/> as ISO-8859-1 lines split at LF (a CR before it is kept).</summary>
        private static List<string> Lines(byte[] data, int offset)
        {
            var lines = new List<string>();
            int start = offset;
            for (int i = offset; i <= data.Length; i++)
            {
                if (i == data.Length || data[i] == (byte)'\n')
                {
                    if (i > start || i < data.Length)
                        lines.Add(Encoding.Latin1.GetString(data, start, i - start));
                    start = i + 1;
                }
            }

            return lines;
        }
    }

    /// <summary>
    /// Runs an async target to completion on the calling thread. The fuzz drivers call targets
    /// synchronously; this is a tool entry point, not library code.
    /// </summary>
    internal static class Sync
    {
        public static void Run(Func<Task> action) => action().GetAwaiter().GetResult();
    }
}
