using System;
using System.Net;
using System.Security.Authentication;
using TurboHTTP.Core;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Exception for WebSocket lifecycle and protocol failures.
    /// </summary>
    public class WebSocketException : UHttpException
    {
        /// <summary>Creates a <see cref="WebSocketError.ConnectionClosed"/> exception.</summary>
        public WebSocketException(string message)
            : this(WebSocketError.ConnectionClosed, message)
        {
        }

        /// <summary>Creates a <see cref="WebSocketError.ConnectionClosed"/> exception with an inner exception.</summary>
        public WebSocketException(string message, Exception innerException)
            : this(WebSocketError.ConnectionClosed, message, innerException)
        {
        }

        /// <summary>Creates a <see cref="WebSocketError.ConnectionClosed"/> exception for a close with <paramref name="closeCode"/> and <paramref name="closeReason"/>.</summary>
        public WebSocketException(WebSocketCloseCode closeCode, string closeReason)
            : this(
                WebSocketError.ConnectionClosed,
                "WebSocket closed with code " + (int)closeCode + ".",
                null,
                closeCode,
                closeReason)
        {
        }

        /// <summary>Creates an exception for <paramref name="error"/> with an optional inner exception and close status.</summary>
        public WebSocketException(
            WebSocketError error,
            string message,
            Exception innerException = null,
            WebSocketCloseCode? closeCode = null,
            string closeReason = null)
            : this(error, message, innerException, closeCode, closeReason, null)
        {
        }

        /// <summary>
        /// A failed opening handshake: <paramref name="handshakeStatusCode"/> is also the
        /// <see cref="UHttpError.StatusCode"/>, and a 4xx/5xx status makes the error type
        /// <see cref="UHttpErrorType.HttpError"/> (#1139).
        /// </summary>
        internal WebSocketException(
            WebSocketError error,
            string message,
            Exception innerException,
            int? handshakeStatusCode)
            : this(error, message, innerException, null, null, handshakeStatusCode, null, null)
        {
        }

        private WebSocketException(
            WebSocketError error,
            string message,
            Exception innerException,
            WebSocketCloseCode? closeCode,
            string closeReason,
            int? handshakeStatusCode)
            : this(error, message, innerException, closeCode, closeReason, handshakeStatusCode, null, null)
        {
        }

        private WebSocketException(
            WebSocketError error,
            string message,
            Exception innerException,
            WebSocketCloseCode? closeCode,
            string closeReason,
            int? handshakeStatusCode,
            int? proxyStatusCode,
            HttpHeaders proxyResponseHeaders)
            : base(new UHttpError(
                MapErrorType(error, innerException, handshakeStatusCode, proxyStatusCode),
                message,
                innerException,
                ToStatusCode(handshakeStatusCode ?? proxyStatusCode),
                proxyResponseHeaders))
        {
            Error = error;
            CloseCode = closeCode;
            CloseReason = closeReason;
            HandshakeStatusCode = handshakeStatusCode;
            ProxyStatusCode = proxyStatusCode;
        }

        /// <summary>
        /// A proxy that answered CONNECT with a final non-2xx reply (RFC 9110 section 9.3.6): the status
        /// is the <see cref="UHttpError.StatusCode"/> and <paramref name="redactedHeaders"/> (a copy with
        /// credential-bearing values already redacted) the <see cref="UHttpError.ResponseHeaders"/>, as
        /// the HTTP transport reports a failed tunnel (#622, #670). For
        /// <see cref="WebSocketError.ProxyTunnelFailed"/> the status makes the error type
        /// <see cref="UHttpErrorType.HttpError"/>: only 500, 502, 503 and 504 are retryable.
        /// </summary>
        internal static WebSocketException ForProxyReply(
            WebSocketError error,
            string message,
            int proxyStatusCode,
            HttpHeaders redactedHeaders)
        {
            return new WebSocketException(error, message, null, null, null, null, proxyStatusCode, redactedHeaders);
        }

        private static HttpStatusCode? ToStatusCode(int? status) =>
            status.HasValue ? (HttpStatusCode)status.Value : (HttpStatusCode?)null;

        /// <summary>
        /// The status of the proxy's final non-2xx CONNECT reply when the proxy tunnel failed on one
        /// (also <see cref="UHttpError.StatusCode"/>), or null.
        /// </summary>
        internal int? ProxyStatusCode { get; }

        /// <summary> Gets the specific WebSocket error categorization. </summary>
        public WebSocketError Error { get; }

        /// <summary> Gets the closure code provided by the remote endpoint, if applicable. </summary>
        public WebSocketCloseCode? CloseCode { get; }

        /// <summary> Gets the closure reason provided by the remote endpoint, if applicable. </summary>
        public string CloseReason { get; }

        /// <summary>
        /// Gets the HTTP status code of the server's response when the opening handshake failed after a
        /// status line was received (for example 401 or 403; RFC 6455 section 4.1: any status other than
        /// 101 fails the handshake), or <c>null</c> when no response status is involved.
        /// </summary>
        public int? HandshakeStatusCode { get; }

        /// <summary>
        /// Gets the <c>Location</c> header of the server's response when the opening handshake failed with a
        /// response that carried one, typically a 3xx redirect (RFC 9110 section 10.2.2), or <c>null</c>.
        /// The value is the server's URI reference as received: the client does not follow redirects during the
        /// handshake (RFC 6455 section 4.1), so a caller that trusts the new location connects to it itself.
        /// </summary>
        public string HandshakeLocation =>
            (InnerException as WebSocketHandshakeException)?.Result.ResponseHeaders.Get("Location");

        /// <summary>
        /// Determines if the error represents a potentially transient state that can be retried, by the
        /// same rule as <see cref="UHttpError.IsRetryable"/>: dropped connections, network and proxy
        /// failures, DNS failures and timeouts are retryable; certificate failures, invalid requests and
        /// protocol violations are not. A rejected opening handshake is retryable only for 500, 502, 503 and
        /// 504, the default retryable status set of <see cref="UHttpError.IsRetryable"/> for
        /// <see cref="UHttpErrorType.HttpError"/> (RFC 9110 section 15.6: 501 and 505 do not change on a
        /// retry; RFC 6585 section 6: 511), and so is a proxy tunnel that failed on the proxy's non-2xx
        /// CONNECT reply (<see cref="UHttpError.StatusCode"/> set). A CONNECT reply over a client limit
        /// (<see cref="UHttpErrorType.LimitExceeded"/>) is not retryable. A 408, 429, 501, 505, 511 or other
        /// 5xx rejection is not retryable here but is not permanent either (see
        /// <see cref="IsPermanentConnectFailure"/>), so the resilient client still reconnects after one,
        /// with its backoff and attempt limit.
        /// </summary>
        public bool IsRetryable()
        {
            switch (Error)
            {
                case WebSocketError.ConnectionClosed:
                case WebSocketError.PongTimeout:
                case WebSocketError.SendFailed:
                case WebSocketError.ReceiveFailed:
                case WebSocketError.ProxyConnectionFailed:
                case WebSocketError.Timeout:
                case WebSocketError.DnsResolutionFailed:
                    return true;

                case WebSocketError.ProxyTunnelFailed:
                    // The proxy's CONNECT status, when it sent one, decides as for the HTTP transport
                    // (UHttpError.IsRetryable for HttpError): only the default retryable set may pass
                    // (#622, #512, #1610). Without a status, only a reply over a client limit is not
                    // retryable: the next one meets the same limit (#1729).
                    return ProxyStatusCode.HasValue
                        ? UHttpError.IsDefaultRetryableStatus(ProxyStatusCode.Value)
                        : HttpError.Type != UHttpErrorType.LimitExceeded;

                case WebSocketError.HandshakeFailed:
                    return HandshakeStatusCode.HasValue &&
                        UHttpError.IsDefaultRetryableStatus(HandshakeStatusCode.Value);

                case WebSocketError.InvalidFrame:
                case WebSocketError.FrameTooLarge:
                case WebSocketError.InvalidCloseCode:
                case WebSocketError.InvalidUtf8:
                case WebSocketError.MaskedServerFrame:
                case WebSocketError.UnexpectedContinuation:
                case WebSocketError.ReservedOpcode:
                case WebSocketError.ProtocolViolation:
                case WebSocketError.PayloadLengthOverflow:
                case WebSocketError.SerializationFailed:
                case WebSocketError.ProxyAuthenticationRequired:
                case WebSocketError.ExtensionNegotiationFailed:
                case WebSocketError.MessageTooLarge:
                case WebSocketError.CompressionFailed:
                case WebSocketError.DecompressionFailed:
                case WebSocketError.DecompressedMessageTooLarge:
                case WebSocketError.CleartextNotPermitted:
                case WebSocketError.CertificateError:
                case WebSocketError.InvalidRequest:
                default:
                    return false;
            }
        }

        /// <summary>
        /// True when a connect attempt that failed with this error fails the same way on every attempt,
        /// so the resilient client stops reconnecting: a certificate failure, an invalid request, a
        /// cleartext policy refusal, a 407 from the proxy, a 3xx answer to the opening handshake (redirects
        /// are not followed, RFC 6455 section 4.1, so the same URI gets the same answer, #1107), a 4xx
        /// rejection other than 408 and 429 (RFC 9110 section 15.5.9, RFC 6585 section 4: the server may
        /// accept a later attempt), the same 4xx answer from the proxy to CONNECT, and a TLS handshake that
        /// failed for a reason other than the certificate (<see cref="UHttpErrorType.TlsError"/>: no shared
        /// protocol version or cipher suite, an unrecognized server name, no usable platform TLS; RFC 8446
        /// section 6.2, #1349). Everything
        /// <see cref="IsRetryable"/> calls transient is not permanent.
        /// </summary>
        internal bool IsPermanentConnectFailure()
        {
            switch (Error)
            {
                case WebSocketError.CertificateError:
                case WebSocketError.InvalidRequest:
                case WebSocketError.CleartextNotPermitted:
                case WebSocketError.ProxyAuthenticationRequired:
                    return true;

                case WebSocketError.HandshakeFailed:
                    // No status: the opening handshake got no response, or TLS failed to negotiate
                    // (the same handshake gets the same answer, #1349).
                    if (!HandshakeStatusCode.HasValue)
                        return IsTlsFailure(InnerException);

                    int status = HandshakeStatusCode.Value;
                    if (status >= 300 && status < 400)
                        return true;

                    return status >= 400 && status < 500 && !IsTransientHandshakeStatus(status);

                case WebSocketError.ProxyTunnelFailed:
                    // The proxy's 4xx answer to CONNECT (other than 408 and 429) repeats on every
                    // attempt, as a 4xx handshake rejection does (#622).
                    return ProxyStatusCode.HasValue &&
                        ProxyStatusCode.Value >= 400 && ProxyStatusCode.Value < 500 &&
                        !IsTransientHandshakeStatus(ProxyStatusCode.Value);

                default:
                    return false;
            }
        }

        private static bool IsTransientHandshakeStatus(int status) =>
            status == 408 || status == 429 || (status >= 500 && status < 600);

        // The cause of a statusless HandshakeFailed that is a TLS failure: the provider's
        // AuthenticationException, or a TlsError a custom IWebSocketTransport reported (#1351).
        private static bool IsTlsFailure(Exception cause) =>
            cause is AuthenticationException ||
            (cause is UHttpException http && http.HttpError?.Type == UHttpErrorType.TlsError);

        private static UHttpErrorType MapErrorType(WebSocketError error, Exception innerException, int? handshakeStatusCode, int? proxyStatusCode)
        {
            switch (error)
            {
                case WebSocketError.ProxyTunnelFailed when proxyStatusCode.HasValue:
                    // The HTTP transport's mapping of a failed CONNECT reply (ProxyConnector, #670).
                    return UHttpErrorType.HttpError;

                case WebSocketError.ProxyTunnelFailed
                    when innerException is UHttpException http && http.HttpError?.Type == UHttpErrorType.LimitExceeded:
                    // A CONNECT reply over a client limit, as the HTTP transport reports it (#1729).
                    return UHttpErrorType.LimitExceeded;

                case WebSocketError.HandshakeFailed when !handshakeStatusCode.HasValue && IsTlsFailure(innerException):
                    // TLS failed before the opening handshake was sent, as the HTTP transport reports it (#1351).
                    return UHttpErrorType.TlsError;

                case WebSocketError.HandshakeFailed:
                    return handshakeStatusCode >= 400 && handshakeStatusCode < 600
                        ? UHttpErrorType.HttpError
                        : UHttpErrorType.InvalidRequest;

                case WebSocketError.ExtensionNegotiationFailed:
                case WebSocketError.InvalidFrame:
                case WebSocketError.FrameTooLarge:
                case WebSocketError.InvalidCloseCode:
                case WebSocketError.InvalidUtf8:
                case WebSocketError.MaskedServerFrame:
                case WebSocketError.UnexpectedContinuation:
                case WebSocketError.ReservedOpcode:
                case WebSocketError.ProtocolViolation:
                case WebSocketError.PayloadLengthOverflow:
                case WebSocketError.SerializationFailed:
                case WebSocketError.ProxyAuthenticationRequired:
                case WebSocketError.MessageTooLarge:
                case WebSocketError.CompressionFailed:
                case WebSocketError.DecompressionFailed:
                case WebSocketError.DecompressedMessageTooLarge:
                case WebSocketError.CleartextNotPermitted:
                case WebSocketError.InvalidRequest:
                    return UHttpErrorType.InvalidRequest;

                case WebSocketError.ConnectionClosed:
                case WebSocketError.PongTimeout:
                case WebSocketError.SendFailed:
                case WebSocketError.ReceiveFailed:
                case WebSocketError.ProxyConnectionFailed:
                case WebSocketError.ProxyTunnelFailed:
                case WebSocketError.DnsResolutionFailed:
                    return UHttpErrorType.NetworkError;

                case WebSocketError.Timeout:
                    return UHttpErrorType.Timeout;

                case WebSocketError.CertificateError:
                    return UHttpErrorType.CertificateError;

                default:
                    return UHttpErrorType.Unknown;
            }
        }
    }
}
