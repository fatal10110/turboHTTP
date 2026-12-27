using System;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Runtime-configurable thresholds for buffered and streaming request/response paths, and the limits
    /// on HTTP/1.1 response heads and trailers. Members read by only one protocol say so (HTTP/1.1 only,
    /// HTTP/2 only).
    /// Assigning any property, even to its default value, counts as configuring these options: a client
    /// built from them then creates its own transport instead of sharing the default one.
    /// </summary>
    public sealed class StreamingOptions
    {
        private const int DefaultSmallBufferedRequestThresholdBytesValue = 32 * 1024;
        private const int DefaultStreamingSendBufferBytesValue = 32 * 1024;
        private const int DefaultStreamingReceiveBufferBytesValue = 64 * 1024;
        private const int DefaultHttp2PerStreamReceiveBufferBytesValue = 256 * 1024;
        private const int DefaultBufferedDrainReuseThresholdBytesValue = 64 * 1024;
        private const int DefaultMaxConnectionBufferedBytesValue = 8 * 1024 * 1024;
        private const int DefaultHttp2StallTimeoutSecondsValue = 60;
        private const int DefaultExpectContinueTimeoutMsValue = 1000;

        // The HTTP/1.1 response limits (#644). The field line and the trailer section default to
        // Http2Options.MaxHeaderListSize; the head's 100 KiB already holds the bytes of any such list.
        internal const int DefaultMaxHttp11FieldLineBytes = Http2Options.DefaultMaxHeaderListSize;
        internal const int DefaultMaxHttp11HeaderBytes = 100 * 1024;
        internal const int DefaultMaxHttp11TrailerBytes = Http2Options.DefaultMaxHeaderListSize;
        internal const int DefaultMaxHttp11InterimResponses = 10;

        // Largest accepted values: a limit can be raised, never removed. 4 MiB is also the HTTP/2
        // transport's header block ceiling (Http2Connection.MaxHeaderBlockBytesCeiling).
        internal const int MaxHttp11LimitBytes = 4 * 1024 * 1024;
        internal const int MaxHttp11InterimResponsesLimit = 100;

        private int _smallBufferedRequestThresholdBytes = DefaultSmallBufferedRequestThresholdBytesValue;
        private int _defaultStreamingSendBufferBytes = DefaultStreamingSendBufferBytesValue;
        private int _defaultStreamingReceiveBufferBytes = DefaultStreamingReceiveBufferBytesValue;
        private int _defaultHttp2PerStreamReceiveBufferBytes = DefaultHttp2PerStreamReceiveBufferBytesValue;
        private int _bufferedDrainReuseThresholdBytes = DefaultBufferedDrainReuseThresholdBytesValue;
        private int _maxConnectionBufferedBytes = DefaultMaxConnectionBufferedBytesValue;
        private int _http2StallTimeoutSeconds = DefaultHttp2StallTimeoutSecondsValue;
        private int _expectContinueTimeoutMs = DefaultExpectContinueTimeoutMsValue;
        private long? _autoExpectContinueThresholdBytes;
        private int _streamingResponseIdleTimeoutMs;
        private int _maxHttp11FieldLineBytes = DefaultMaxHttp11FieldLineBytes;
        private int _maxHttp11HeaderBytes = DefaultMaxHttp11HeaderBytes;
        private int _maxHttp11TrailerBytes = DefaultMaxHttp11TrailerBytes;
        private int _maxHttp11InterimResponses = DefaultMaxHttp11InterimResponses;

        // Set by every setter, even when it assigns the default value (#184, #521), so IsDefault()
        // means "never configured", not "equal to the defaults".
        private bool _explicitlySet;
        private bool _streamingSendBufferBytesSet;

        /// <summary>HTTP/1.1 only: largest buffered request body, or first read of a streamed one that is ready without waiting, sent together with its headers in one write. Default 32 KiB. Must be positive.</summary>
        public int SmallBufferedRequestThresholdBytes
        {
            get => _smallBufferedRequestThresholdBytes;
            set
            {
                _smallBufferedRequestThresholdBytes = ValidatePositive(value, nameof(SmallBufferedRequestThresholdBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/1.1 and HTTP/2: most bytes of a streamed request body read and sent at a time. HTTP/1.1 also
        /// sends a large buffered body in pieces of this size, so it can stop between two of them when the
        /// server already answered with an error. Default 32 KiB for HTTP/2. While this option is not
        /// assigned, HTTP/1.1 writes up to 256 KiB at a time instead (32 KiB over <c>SslStream</c>), because
        /// each socket write has a fixed cost on Mono and IL2CPP; assigning any value, 32 KiB included, sets
        /// the size for both protocols. A source that returns less per read is sent as it arrives. Must be
        /// positive.
        /// </summary>
        public int DefaultStreamingSendBufferBytes
        {
            get => _defaultStreamingSendBufferBytes;
            set
            {
                _defaultStreamingSendBufferBytes = ValidatePositive(value, nameof(DefaultStreamingSendBufferBytes));
                _streamingSendBufferBytesSet = true;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// True once <see cref="DefaultStreamingSendBufferBytes"/> was assigned, even to its default value.
        /// Until then HTTP/1.1 uses its own, larger write size (#1266).
        /// </summary>
        internal bool IsStreamingSendBufferBytesSet => _streamingSendBufferBytesSet;

        /// <summary>
        /// HTTP/1.1 only: most bytes an HTTP/1.1 response body discards in one read while it drains body
        /// bytes nobody will consume, so the connection can be reused. It allocates no buffer. A drain the
        /// caller asks for reads at most this many bytes at a time; the drain of a body disposed unread at most
        /// min(this value, <see cref="BufferedDrainReuseThresholdBytes"/>) at a time. Despite its name it
        /// does not size the socket receive buffers: the HTTP/1.1 response reader keeps its own fixed
        /// buffers, whatever this value is. HTTP/2 does not read it (its per-stream buffer is
        /// <see cref="DefaultHttp2PerStreamReceiveBufferBytes"/>). Default 64 KiB. Must be positive.
        /// </summary>
        public int DefaultStreamingReceiveBufferBytes
        {
            get => _defaultStreamingReceiveBufferBytes;
            set
            {
                _defaultStreamingReceiveBufferBytes = ValidatePositive(value, nameof(DefaultStreamingReceiveBufferBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/2 only: preferred capacity, in bytes, of the unread response body one HTTP/2 stream may
        /// buffer. The connection raises it to at least <see cref="Http2Options.InitialWindowSize"/> and
        /// <see cref="Http2Options.MaxFrameSize"/>, so a peer that respects the stream window never
        /// overflows it, and caps it at the most one stream can ever buffer:
        /// <see cref="MaxConnectionBufferedBytes"/> plus one connection window plus one frame (the
        /// connection stops granting window while it buffers more than
        /// <see cref="MaxConnectionBufferedBytes"/>). A stream that overflows it is reset. Default 256 KiB,
        /// which the default 1 MiB stream window raises to 1 MiB. Must be positive.
        /// </summary>
        public int DefaultHttp2PerStreamReceiveBufferBytes
        {
            get => _defaultHttp2PerStreamReceiveBufferBytes;
            set
            {
                _defaultHttp2PerStreamReceiveBufferBytes = ValidatePositive(value, nameof(DefaultHttp2PerStreamReceiveBufferBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>HTTP/1.1 only: most bytes of an unread body that are drained to keep the connection reusable; a larger body closes the connection instead. Default 64 KiB. Must be positive.</summary>
        public int BufferedDrainReuseThresholdBytes
        {
            get => _bufferedDrainReuseThresholdBytes;
            set
            {
                _bufferedDrainReuseThresholdBytes = ValidatePositive(value, nameof(BufferedDrainReuseThresholdBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/2 only: upper bound on received response data buffered unread for one connection across
        /// all its streams. While more is buffered, the connection sends no connection-level
        /// WINDOW_UPDATE, so the peer stops sending (RFC 9113 Section 6.9). It also caps the
        /// connection-level receive window (see <see cref="Http2Options.InitialWindowSize"/>), and one such
        /// window may already be on its way when the bound is reached: the connection holds at most this
        /// value plus one window. While it is exceeded, every other response of the connection waits; the
        /// remarks of <see cref="Http2Options.InitialWindowSize"/> say when that happens and how it ends.
        /// Default 8 MiB. Must be positive.
        /// </summary>
        public int MaxConnectionBufferedBytes
        {
            get => _maxConnectionBufferedBytes;
            set
            {
                _maxConnectionBufferedBytes = ValidatePositive(value, nameof(MaxConnectionBufferedBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/2 only: seconds an HTTP/2 connection waits without progress before it gives up: a buffered response
        /// body the consumer stopped reading is aborted, and a frame write the peer stopped accepting
        /// fails the whole connection with a network error. A body that already ended, because it was
        /// received completely or because the server reset it, is aborted only when the unread data of the
        /// connection exceeds <see cref="MaxConnectionBufferedBytes"/> and so holds back other responses.
        /// Default 60.
        /// </summary>
        public int Http2StallTimeoutSeconds
        {
            get => _http2StallTimeoutSeconds;
            set
            {
                _http2StallTimeoutSeconds = ValidatePositive(value, nameof(Http2StallTimeoutSeconds));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/1.1 and HTTP/2: timeout in milliseconds to wait for a 100 Continue response before
        /// proceeding with request body transmission.
        /// </summary>
        public int ExpectContinueTimeoutMs
        {
            get => _expectContinueTimeoutMs;
            set
            {
                _expectContinueTimeoutMs = ValidatePositive(value, nameof(ExpectContinueTimeoutMs));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Optional known-length threshold for automatically injecting Expect: 100-continue.
        /// A null value disables the automatic path. A value of 0 injects the header for all
        /// known-length non-empty bodies.
        /// </summary>
        public long? AutoExpectContinueThresholdBytes
        {
            get => _autoExpectContinueThresholdBytes;
            set
            {
                _autoExpectContinueThresholdBytes = ValidateNonNegativeNullable(
                    value,
                    nameof(AutoExpectContinueThresholdBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Milliseconds one read of a streamed response body (<see cref="UHttpClient.SendStreamingAsync"/>)
        /// may wait with no body byte arriving before the body fails with a <see cref="UHttpException"/>
        /// of type <see cref="UHttpErrorType.Timeout"/>. The transport cancels the read and closes what
        /// carried the body: the HTTP/1.1 connection, or the HTTP/2 stream (RST_STREAM CANCEL). The clock
        /// runs only while a read waits, so time the consumer spends between reads does not count; use
        /// <see cref="Http2StallTimeoutSeconds"/> for a consumer that stops reading. 0 (the default)
        /// disables it: a stalled body read then waits until the caller's token, the peer or the
        /// operating system ends it. Buffered responses are unaffected (the request timeout covers them).
        /// Must be greater than or equal to 0.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
        public int StreamingResponseIdleTimeoutMs
        {
            get => _streamingResponseIdleTimeoutMs;
            set
            {
                _streamingResponseIdleTimeoutMs = ValidateNonNegative(value, nameof(StreamingResponseIdleTimeoutMs));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/1.1 only: largest line, in bytes without its line terminator, accepted in a response head
        /// or trailer section: the status line, or one field line (name, colon and value). A longer line
        /// fails the request with a non-retryable <see cref="UHttpErrorType.LimitExceeded"/>, or the body
        /// read when it is a trailer line. The line also counts against
        /// <see cref="MaxHttp11HeaderBytes"/> or <see cref="MaxHttp11TrailerBytes"/>. Default 64 KiB, so a
        /// field <see cref="Http2Options.MaxHeaderListSize"/> accepts by default is accepted over HTTP/1.1
        /// too. Must be between 1 and 4194304 (4 MiB). Replies to a proxy CONNECT request keep their own
        /// fixed limits.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is not between 1 and 4194304.</exception>
        public int MaxHttp11FieldLineBytes
        {
            get => _maxHttp11FieldLineBytes;
            set
            {
                _maxHttp11FieldLineBytes = ValidateHttp11Bytes(value, nameof(MaxHttp11FieldLineBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/1.1 only: largest response head in bytes: the status line and every field line, each with
        /// two bytes for its line terminator. Each interim 1xx head has its own budget of this size. A
        /// larger head fails the request with a non-retryable <see cref="UHttpErrorType.LimitExceeded"/>.
        /// <see cref="Http2Options.MaxHeaderListSize"/> is the HTTP/2 counterpart; it counts name + value +
        /// 32 bytes per field. Default 100 KiB, more bytes than any field section HTTP/2 accepts by default
        /// takes. Must be between 1 and 4194304 (4 MiB). Whatever this value is, a head carries at most 512
        /// field lines. Replies to a proxy CONNECT request keep their own fixed limits.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is not between 1 and 4194304.</exception>
        public int MaxHttp11HeaderBytes
        {
            get => _maxHttp11HeaderBytes;
            set
            {
                _maxHttp11HeaderBytes = ValidateHttp11Bytes(value, nameof(MaxHttp11HeaderBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/1.1 only: largest trailer section of a chunked response in bytes, each line counted with two
        /// bytes for its line terminator. A larger section fails the response body with a non-retryable
        /// <see cref="UHttpErrorType.LimitExceeded"/>. Default 64 KiB, like
        /// <see cref="Http2Options.MaxHeaderListSize"/>, which bounds HTTP/2 trailers. Must be between 1 and
        /// 4194304 (4 MiB). Whatever this value is, a trailer section carries at most 512 field lines.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is not between 1 and 4194304.</exception>
        public int MaxHttp11TrailerBytes
        {
            get => _maxHttp11TrailerBytes;
            set
            {
                _maxHttp11TrailerBytes = ValidateHttp11Bytes(value, nameof(MaxHttp11TrailerBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/1.1 only: most interim 1xx responses (100 Continue and 103 Early Hints included, 101 not)
        /// read before the final response of one request. One more fails the request with a non-retryable
        /// <see cref="UHttpErrorType.LimitExceeded"/>. Default 10. Must be between 1 and 100: a client has to
        /// accept at least one (RFC 9110 Section 15.2). HTTP/2 and replies to a proxy CONNECT request keep
        /// a fixed limit of 10.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is not between 1 and 100.</exception>
        public int MaxHttp11InterimResponses
        {
            get => _maxHttp11InterimResponses;
            set
            {
                _maxHttp11InterimResponses = ValidateRange(
                    value, MaxHttp11InterimResponsesLimit, nameof(MaxHttp11InterimResponses));
                _explicitlySet = true;
            }
        }

        /// <summary>Returns a copy of these options, including whether any option was configured.</summary>
        public StreamingOptions Clone()
        {
            return new StreamingOptions
            {
                _smallBufferedRequestThresholdBytes = _smallBufferedRequestThresholdBytes,
                _defaultStreamingSendBufferBytes = _defaultStreamingSendBufferBytes,
                _defaultStreamingReceiveBufferBytes = _defaultStreamingReceiveBufferBytes,
                _defaultHttp2PerStreamReceiveBufferBytes = _defaultHttp2PerStreamReceiveBufferBytes,
                _bufferedDrainReuseThresholdBytes = _bufferedDrainReuseThresholdBytes,
                _maxConnectionBufferedBytes = _maxConnectionBufferedBytes,
                _http2StallTimeoutSeconds = _http2StallTimeoutSeconds,
                _expectContinueTimeoutMs = _expectContinueTimeoutMs,
                _autoExpectContinueThresholdBytes = _autoExpectContinueThresholdBytes,
                _streamingResponseIdleTimeoutMs = _streamingResponseIdleTimeoutMs,
                _maxHttp11FieldLineBytes = _maxHttp11FieldLineBytes,
                _maxHttp11HeaderBytes = _maxHttp11HeaderBytes,
                _maxHttp11TrailerBytes = _maxHttp11TrailerBytes,
                _maxHttp11InterimResponses = _maxHttp11InterimResponses,
                _explicitlySet = _explicitlySet,
                _streamingSendBufferBytesSet = _streamingSendBufferBytesSet
            };
        }

        /// <summary>
        /// True when no option was ever assigned. Assigning a value equal to its default still counts as
        /// configured (#521, the same rule as <see cref="ConnectionPoolOptions"/>, #184), so the client then
        /// builds a dedicated transport from these options.
        /// </summary>
        internal bool IsDefault()
        {
            return !_explicitlySet;
        }

        private static int ValidatePositive(int value, string paramName)
        {
            if (value <= 0)
                throw new ArgumentOutOfRangeException(paramName, "Must be greater than 0.");

            return value;
        }

        private static int ValidateHttp11Bytes(int value, string paramName) =>
            ValidateRange(value, MaxHttp11LimitBytes, paramName);

        private static int ValidateRange(int value, int max, string paramName)
        {
            if (value <= 0 || value > max)
                throw new ArgumentOutOfRangeException(paramName, "Must be between 1 and " + max + ".");

            return value;
        }

        private static int ValidateNonNegative(int value, string paramName)
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(paramName, "Must be greater than or equal to 0.");

            return value;
        }

        private static long? ValidateNonNegativeNullable(long? value, string paramName)
        {
            if (value.HasValue && value.Value < 0)
                throw new ArgumentOutOfRangeException(paramName, "Must be greater than or equal to 0.");

            return value;
        }
    }
}
