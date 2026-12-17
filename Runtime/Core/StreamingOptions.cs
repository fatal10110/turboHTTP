using System;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Runtime-configurable thresholds for buffered and streaming request/response paths.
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

        /// <summary>Largest buffered request body sent together with its headers in one write. Default 32 KiB. Must be positive.</summary>
        public int SmallBufferedRequestThresholdBytes
        {
            get => _smallBufferedRequestThresholdBytes;
            set => _smallBufferedRequestThresholdBytes = ValidatePositive(value, nameof(SmallBufferedRequestThresholdBytes));
        }

        /// <summary>Chunk size for sending a streamed request body. Default 32 KiB. Must be positive.</summary>
        public int DefaultStreamingSendBufferBytes
        {
            get => _defaultStreamingSendBufferBytes;
            set => _defaultStreamingSendBufferBytes = ValidatePositive(value, nameof(DefaultStreamingSendBufferBytes));
        }

        /// <summary>Buffer size for reading a streamed HTTP/1.1 response body. Default 64 KiB. Must be positive.</summary>
        public int DefaultStreamingReceiveBufferBytes
        {
            get => _defaultStreamingReceiveBufferBytes;
            set => _defaultStreamingReceiveBufferBytes = ValidatePositive(value, nameof(DefaultStreamingReceiveBufferBytes));
        }

        /// <summary>
        /// Preferred buffered receive capacity per HTTP/2 stream.
        /// The effective transport buffer may be raised to satisfy the negotiated
        /// flow-control window or max frame size required by the connection.
        /// </summary>
        public int DefaultHttp2PerStreamReceiveBufferBytes
        {
            get => _defaultHttp2PerStreamReceiveBufferBytes;
            set => _defaultHttp2PerStreamReceiveBufferBytes = ValidatePositive(value, nameof(DefaultHttp2PerStreamReceiveBufferBytes));
        }

        /// <summary>Most bytes of an unread body that are drained to keep the connection reusable; a larger body closes the connection instead. Default 64 KiB. Must be positive.</summary>
        public int BufferedDrainReuseThresholdBytes
        {
            get => _bufferedDrainReuseThresholdBytes;
            set => _bufferedDrainReuseThresholdBytes = ValidatePositive(value, nameof(BufferedDrainReuseThresholdBytes));
        }

        /// <summary>Upper bound on received HTTP/2 data buffered for one connection across all its streams. Default 8 MiB. Must be positive.</summary>
        public int MaxConnectionBufferedBytes
        {
            get => _maxConnectionBufferedBytes;
            set => _maxConnectionBufferedBytes = ValidatePositive(value, nameof(MaxConnectionBufferedBytes));
        }

        /// <summary>
        /// Seconds an HTTP/2 connection waits without progress before it gives up: a buffered response
        /// body the consumer stopped reading is aborted, and a frame write the peer stopped accepting
        /// fails the whole connection with a network error. Default 60.
        /// </summary>
        public int Http2StallTimeoutSeconds
        {
            get => _http2StallTimeoutSeconds;
            set => _http2StallTimeoutSeconds = ValidatePositive(value, nameof(Http2StallTimeoutSeconds));
        }

        /// <summary>
        /// Timeout in milliseconds to wait for a 100 Continue response before proceeding
        /// with request body transmission.
        /// </summary>
        public int ExpectContinueTimeoutMs
        {
            get => _expectContinueTimeoutMs;
            set => _expectContinueTimeoutMs = ValidatePositive(value, nameof(ExpectContinueTimeoutMs));
        }

        /// <summary>
        /// Optional known-length threshold for automatically injecting Expect: 100-continue.
        /// A null value disables the automatic path. A value of 0 injects the header for all
        /// known-length non-empty bodies.
        /// </summary>
        public long? AutoExpectContinueThresholdBytes
        {
            get => _autoExpectContinueThresholdBytes;
            set => _autoExpectContinueThresholdBytes = ValidateNonNegativeNullable(
                value,
                nameof(AutoExpectContinueThresholdBytes));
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
            set => _streamingResponseIdleTimeoutMs = ValidateNonNegative(value, nameof(StreamingResponseIdleTimeoutMs));
        }

        /// <summary>Returns a copy of these options.</summary>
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
                _streamingResponseIdleTimeoutMs = _streamingResponseIdleTimeoutMs
            };
        }

        internal bool IsDefault()
        {
            return _smallBufferedRequestThresholdBytes == DefaultSmallBufferedRequestThresholdBytesValue &&
                   _defaultStreamingSendBufferBytes == DefaultStreamingSendBufferBytesValue &&
                   _defaultStreamingReceiveBufferBytes == DefaultStreamingReceiveBufferBytesValue &&
                   _defaultHttp2PerStreamReceiveBufferBytes == DefaultHttp2PerStreamReceiveBufferBytesValue &&
                   _bufferedDrainReuseThresholdBytes == DefaultBufferedDrainReuseThresholdBytesValue &&
                   _maxConnectionBufferedBytes == DefaultMaxConnectionBufferedBytesValue &&
                   _http2StallTimeoutSeconds == DefaultHttp2StallTimeoutSecondsValue &&
                   _expectContinueTimeoutMs == DefaultExpectContinueTimeoutMsValue &&
                   !_autoExpectContinueThresholdBytes.HasValue &&
                   _streamingResponseIdleTimeoutMs == 0;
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
