using System;
using System.Net;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Categorizes types of HTTP errors for better error handling.
    /// </summary>
    public enum UHttpErrorType
    {
        /// <summary>
        /// Network connectivity issue (no internet, DNS failure, connection refused, reset). A response over
        /// a client size limit is <see cref="LimitExceeded"/> instead; when it is an HTTP/2 header block so
        /// large that it ends the whole connection, the other requests on that connection fail with this type.
        /// Also malformed response content: a compressed body that is truncated or corrupt fails with this
        /// type, like a truncated uncompressed one. Retryable.
        /// </summary>
        NetworkError,

        /// <summary>Request timeout</summary>
        Timeout,

        /// <summary>HTTP error status code (4xx, 5xx)</summary>
        HttpError,

        /// <summary>
        /// TLS certificate rejection: the platform or the certificate verifier rejected the server's
        /// chain or name, or the server rejected the client's certificate. Not retryable. Other TLS
        /// handshake failures are <see cref="TlsError"/>; a TLS backend missing from the build is
        /// <see cref="InvalidRequest"/>.
        /// </summary>
        CertificateError,

        /// <summary>
        /// Not retryable. Raised only when background networking's expiry (not the caller's token)
        /// ended a request that was not queued for replay; the <see cref="OperationCanceledException"/>
        /// is the inner exception. Cancelling through your own
        /// <see cref="System.Threading.CancellationToken"/> still throws <see cref="OperationCanceledException"/>.
        /// </summary>
        Cancelled,

        /// <summary>
        /// Not retryable. Invalid request configuration, or a redirect the redirect interceptor of the
        /// Middleware module refused to follow. Only a redirect refusal sets
        /// <see cref="UHttpError.RedirectRefusal"/>, which says why.
        /// </summary>
        InvalidRequest,

        /// <summary>Unexpected exception</summary>
        Unknown,

        /// <summary>
        /// Not retryable. A size limit configured on the client was exceeded, for example a buffered
        /// response body larger than <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/> or a
        /// compressed body over a size limit of the Middleware module's decompression interceptor, or an
        /// HTTP/1.1 response head or trailer section over a limit of <see cref="StreamingOptions"/>, an HTTP/2
        /// one over <see cref="Http2Options.MaxHeaderListSize"/> or
        /// <see cref="Http2Options.MaxDecodedHeaderBytes"/>, too many interim (1xx) responses, or a
        /// proxy's CONNECT reply over the transport's fixed limits. The
        /// same request would exceed it again, so retrying only repeats the download; raise the limit or
        /// use a streaming API instead.
        /// </summary>
        LimitExceeded,

        /// <summary>
        /// Not retryable. The TLS handshake failed for a reason other than a certificate
        /// (<see cref="CertificateError"/>): client and server share no protocol version (TLS 1.2 is the
        /// minimum, RFC 8996) or cipher suite, a fatal alert such as handshake_failure ended the handshake
        /// (RFC 8446 section 6.2), or the platform lacks a TLS capability the handshake needs. The same
        /// handshake gets the same answer; the message carries the provider detail. A handshake cut off by
        /// a transient fault (a reset connection) is a <see cref="NetworkError"/>.
        /// </summary>
        TlsError
    }

    /// <summary>
    /// Why a redirect response was not followed (<see cref="UHttpError.RedirectRefusal"/>). New reasons may
    /// be added, so handle an unknown value like any other refusal.
    /// </summary>
    public enum RedirectRefusalReason
    {
        /// <summary>The chain already followed the configured maximum number of redirects.</summary>
        HopLimitExceeded,

        /// <summary>The chain came back to a target it had already followed with the same method.</summary>
        LoopDetected,

        /// <summary>The redirect leads from <c>https</c> to <c>http</c> and downgrades are not allowed.</summary>
        HttpsDowngrade,

        /// <summary>The redirect must resend the request body, and the body can be sent only once.</summary>
        NonReplayableBody,

        /// <summary>The <c>Location</c> header of the redirect is not a valid URI reference.</summary>
        InvalidLocation
    }

    /// <summary>
    /// Structured error information for failed HTTP requests.
    /// </summary>
    public class UHttpError
    {
        /// <summary> Gets the category of the network or HTTP error. </summary>
        public UHttpErrorType Type { get; }
        /// <summary> Gets the error message. </summary>
        public string Message { get; }
        /// <summary> Gets the underlying exception that caused this error, if any. </summary>
        public Exception InnerException { get; }
        /// <summary> Gets the HTTP status code associated with this error, if applicable. </summary>
        public HttpStatusCode? StatusCode { get; }

        /// <summary>
        /// Header fields of the peer reply that caused this error, or null when the error carries
        /// none. Set for a failed proxy CONNECT (the proxy's final non-2xx reply, RFC 9110 section
        /// 9.3.6), for example <c>Proxy-Authenticate</c> or <c>Retry-After</c>. The collection is a
        /// copy owned by this error; the values of credential-bearing fields (the default sensitive
        /// header names, including <c>Proxy-Authenticate</c> and <c>Set-Cookie</c>) are replaced by
        /// <c>[REDACTED]</c>.
        /// </summary>
        public HttpHeaders ResponseHeaders { get; }

        /// <summary>
        /// A bounded, redacted text copy of the body of the non-2xx response that caused this error, or
        /// null when the error carries none. Set by the TurboHTTP.JSON helpers (<c>GetJsonAsync</c>,
        /// <c>PostJsonAsync</c>, <c>PutJsonAsync</c>, <c>PatchJsonAsync</c>, <c>DeleteJsonAsync</c>), which
        /// dispose the response before they throw. Redaction is always on: the values of credential-bearing
        /// JSON and form fields (for example <c>access_token</c>, <c>password</c>, <c>client_secret</c>)
        /// become <c>[REDACTED]</c>, URL query values in text become <c>[REDACTED]</c>, and a body that
        /// cannot be redacted safely (not UTF-8, a declared JSON or form body that does not parse, a
        /// media type that is neither JSON, form nor text, or one too large to redact) is replaced by
        /// <c>[REDACTED]</c> as a whole. The copy is cut to at most a few thousand characters (the cut
        /// is marked with <c>...[truncated]</c>). It is diagnostic text, not the payload: read the
        /// response yourself (<c>SendBufferedAsync</c>) when you need the exact body.
        /// </summary>
        public string ResponseBody { get; }

        /// <summary>
        /// Why the redirect interceptor of the Middleware module refused to follow a redirect, or null
        /// when this error is not such a refusal. When set, <see cref="Type"/> is
        /// <see cref="UHttpErrorType.InvalidRequest"/>. A redirect chain that runs out of time is a
        /// <see cref="UHttpErrorType.Timeout"/>, and an error of a hop that was followed (for example a
        /// target scheme the transport does not support) is that hop's own error; both leave this null.
        /// </summary>
        public RedirectRefusalReason? RedirectRefusal { get; }

        /// <summary>
        /// Initializes a new instance of the <see cref="UHttpError"/> class.
        /// </summary>
        public UHttpError(
            UHttpErrorType type,
            string message,
            Exception innerException = null,
            HttpStatusCode? statusCode = null)
        {
            Type = type;
            Message = message ?? "Unknown error";
            InnerException = innerException;
            StatusCode = statusCode;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="UHttpError"/> class carrying the header
        /// fields of the peer reply that caused it (<see cref="ResponseHeaders"/>). The caller passes
        /// a copy it no longer uses, with credential-bearing values already redacted.
        /// </summary>
        public UHttpError(
            UHttpErrorType type,
            string message,
            Exception innerException,
            HttpStatusCode? statusCode,
            HttpHeaders responseHeaders)
            : this(type, message, innerException, statusCode)
        {
            ResponseHeaders = responseHeaders;
        }

        /// <summary>
        /// An error carrying a response body copy (<see cref="ResponseBody"/>) the caller already bounded
        /// and redacted.
        /// </summary>
        internal UHttpError(
            UHttpErrorType type,
            string message,
            HttpStatusCode? statusCode,
            string responseBody)
            : this(type, message, null, statusCode)
        {
            ResponseBody = responseBody;
        }

        /// <summary>
        /// A refused redirect (<see cref="RedirectRefusal"/>). The message carries no user-info, query or
        /// raw <c>Location</c> value.
        /// </summary>
        internal UHttpError(RedirectRefusalReason redirectRefusal, string message, Exception innerException)
            : this(UHttpErrorType.InvalidRequest, message, innerException)
        {
            RedirectRefusal = redirectRefusal;
        }

        // RFC 9110 section 15.6: 500, 502, 503 and 504 describe conditions that can pass; 501, 505
        // and 511 (RFC 6585) do not change on a retry (#513, #512). Core's definition of the default
        // retryable status set, read by IsRetryable. The Retry module's RetryPolicy has its own copy; a
        // test keeps the two equal (#76). Never mutated after initialization.
        internal static readonly int[] DefaultRetryableStatusCodes = { 500, 502, 503, 504 };

        /// <summary>True when <paramref name="statusCode"/> is in the default retryable status set.</summary>
        internal static bool IsDefaultRetryableStatus(int statusCode)
        {
            var codes = DefaultRetryableStatusCodes;
            for (int i = 0; i < codes.Length; i++)
            {
                if (codes[i] == statusCode)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Returns true if this error is retryable.
        /// Network errors and timeouts are retryable. An <see cref="UHttpErrorType.HttpError"/> is
        /// retryable only for 500, 502, 503 and 504, the default retryable status set of the Retry
        /// module's <c>RetryPolicy.RetryableStatusCodes</c>: 501, 505 and 511 do not change on a retry
        /// (RFC 9110 section 15.6), and 4xx client errors, 408 and 429 included, are not retryable here
        /// (a retry policy may opt in to 408 and 429). Every other error type is not retryable.
        /// </summary>
        public bool IsRetryable()
        {
            switch (Type)
            {
                case UHttpErrorType.NetworkError:
                case UHttpErrorType.Timeout:
                    return true;

                case UHttpErrorType.HttpError:
                    // The default retryable status set (#512); without a status nothing is known.
                    return StatusCode.HasValue && IsDefaultRetryableStatus((int)StatusCode.Value);

                case UHttpErrorType.Cancelled:
                case UHttpErrorType.CertificateError:
                case UHttpErrorType.InvalidRequest:
                case UHttpErrorType.Unknown:
                case UHttpErrorType.LimitExceeded:
                case UHttpErrorType.TlsError:
                default:
                    return false;
            }
        }

        /// <inheritdoc/>
        public override string ToString()
        {
            var statusPart = StatusCode.HasValue ? $" (HTTP {(int)StatusCode.Value})" : "";
            return $"[{Type}]{statusPart} {Message}";
        }
    }

    /// <summary>
    /// Exception thrown by TurboHTTP when a request fails.
    /// </summary>
    public class UHttpException : Exception
    {
        /// <summary> Gets the detailed <see cref="UHttpError"/> associated with this exception. </summary>
        public UHttpError HttpError { get; }

        /// <summary>
        /// Initializes a new instance of the <see cref="UHttpException"/> class.
        /// </summary>
        public UHttpException(UHttpError error)
            : base((error ?? throw new ArgumentNullException(nameof(error))).Message, error.InnerException)
        {
            HttpError = error;
        }

        /// <summary>
        /// Returns the structured error line (<c>UHttpException: [Type] (HTTP n) Message</c>) followed
        /// by <see cref="Exception.ToString"/>: the exception type and message, the inner exception
        /// chain and the stack trace. The text holds the same <see cref="Exception.Message"/> as
        /// before; inner exceptions are the ones exposed by <see cref="Exception.InnerException"/>
        /// (callers pass already-redacted messages, see <see cref="UHttpError"/>).
        /// </summary>
        public override string ToString()
        {
            return "UHttpException: " + HttpError + Environment.NewLine + base.ToString();
        }
    }

    /// <summary>
    /// Thrown when downloaded bytes do not match an expected checksum. The Unity download helpers throw this
    /// type, and the <c>ChecksumMismatchException</c> of the <c>TurboHTTP.Files</c> module derives from it, so
    /// one catch block handles both. <see cref="UHttpException.HttpError"/> has the type
    /// <see cref="UHttpErrorType.Unknown"/> (not retryable); the destination file is untouched.
    /// </summary>
    public class UHttpChecksumException : UHttpException
    {
        /// <summary>The hash algorithm that failed: <c>"MD5"</c> or <c>"SHA256"</c>.</summary>
        public string Algorithm { get; }

        /// <summary>The expected hex digest from the download's options.</summary>
        public string Expected { get; }

        /// <summary>The hex digest of the downloaded bytes; compare it ignoring case.</summary>
        public string Actual { get; }

        // Internal: only the TurboHTTP modules that verify a download create or derive from it.
        internal UHttpChecksumException(string algorithm, string expected, string actual)
            : base(new UHttpError(
                UHttpErrorType.Unknown,
                $"{algorithm} checksum mismatch. Expected: {expected}, Actual: {actual}"))
        {
            Algorithm = algorithm;
            Expected = expected;
            Actual = actual;
        }
    }
}
