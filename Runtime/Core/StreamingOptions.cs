using System;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Runtime-configurable thresholds for buffered and streaming request/response paths. Members read
    /// by only one protocol say so (HTTP/1.1 only, HTTP/2 only).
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

        // Set by every setter, even when it assigns the default value (#184, #521), so IsDefault()
        // means "never configured", not "equal to the defaults".
        private bool _explicitlySet;

        /// <summary>HTTP/1.1 only: largest buffered request body sent together with its headers in one write. Default 32 KiB. Must be positive.</summary>
        public int SmallBufferedRequestThresholdBytes
        {
            get => _smallBufferedRequestThresholdBytes;
            set
            {
                _smallBufferedRequestThresholdBytes = ValidatePositive(value, nameof(SmallBufferedRequestThresholdBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>HTTP/1.1 and HTTP/2: chunk size for sending a streamed request body. Default 32 KiB. Must be positive.</summary>
        public int DefaultStreamingSendBufferBytes
        {
            get => _defaultStreamingSendBufferBytes;
            set
            {
                _defaultStreamingSendBufferBytes = ValidatePositive(value, nameof(DefaultStreamingSendBufferBytes));
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// HTTP/1.1 only: size, in bytes, of the drain buffer an HTTP/1.1 response body uses to read and
        /// discard body bytes nobody will consume, so the connection can be reused. A drain the caller
        /// asks for reads in chunks of this size; the drain of a body disposed unread reads at most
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
        /// <see cref="MaxConnectionBufferedBytes"/>). A stream that overflows it is reset. Default 256 KiB.
        /// Must be positive.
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
        /// connection-level receive window (see <see cref="Http2Options.InitialWindowSize"/>). Default
        /// 8 MiB. Must be positive.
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
        /// fails the whole connection with a network error. Default 60.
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
                _explicitlySet = _explicitlySet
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
