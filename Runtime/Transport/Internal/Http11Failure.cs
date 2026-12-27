using System;
using System.IO;
using System.Net.Sockets;
using TurboHTTP.Core;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>What went wrong with an HTTP/1.1 response the peer sent (#669).</summary>
    internal enum Http11FailureKind
    {
        /// <summary>
        /// The peer closed the connection before the first status-line byte. On a reused persistent
        /// connection this is the idle-close race of RFC 9112 Section 9.3.1, a stale-connection case.
        /// </summary>
        ClosedBeforeStatusLine,

        /// <summary>The response violates the HTTP/1.1 message syntax (RFC 9112).</summary>
        MalformedResponse,

        /// <summary>
        /// The response uses message framing this client does not decode, such as a final transfer
        /// coding other than chunked (RFC 9112 Section 6).
        /// </summary>
        UnsupportedFraming,

        /// <summary>
        /// The response head or trailer section is over a limit of this client (#644): a line, a section's
        /// bytes or field count, or the number of interim responses. The same request meets it again, so
        /// it is never retried.
        /// </summary>
        LimitExceeded,
    }

    /// <summary>
    /// A fault in the response the peer sent, thrown by the HTTP/1.1 parser, the body decoder and the
    /// CONNECT reply reader. <see cref="Http11Failure.TryMap"/> turns it into a
    /// <see cref="UHttpException"/>; its <see cref="Kind"/>, never its message, drives the mapping
    /// and the stale-connection decision.
    /// </summary>
    internal sealed class Http11ResponseException : Exception
    {
        internal Http11ResponseException(Http11FailureKind kind, string message, Exception innerException = null)
            : base(message, innerException)
        {
            Kind = kind;
        }

        internal Http11FailureKind Kind { get; }

        internal static Http11ResponseException Malformed(string message) =>
            new Http11ResponseException(Http11FailureKind.MalformedResponse, message);

        internal static Http11ResponseException UnsupportedFraming(string message) =>
            new Http11ResponseException(Http11FailureKind.UnsupportedFraming, message);

        internal static Http11ResponseException LimitExceeded(string message) =>
            new Http11ResponseException(Http11FailureKind.LimitExceeded, message);
    }

    /// <summary>
    /// A fault of the request the caller built, not of the connection or the peer: a request shape
    /// HTTP/1.1 cannot send (trailers on a known-length body), or a request body source that failed or
    /// produced fewer bytes than its declared length. Reported as a non-retryable
    /// <see cref="UHttpErrorType.InvalidRequest"/> and never treated as a stale connection, so the body
    /// source is not read a second time (#666, #669). The source's own exception is the inner exception.
    /// </summary>
    internal sealed class Http11RequestException : Exception
    {
        internal Http11RequestException(string message, Exception innerException = null)
            : base(message, innerException)
        {
        }

        /// <summary>
        /// Wraps a failure thrown while opening or reading the request body source. Cancellation and
        /// already-mapped errors pass through unchanged; so does a failure already wrapped.
        /// </summary>
        internal static Exception FromBodySource(Exception ex)
        {
            if (ex is OperationCanceledException ||
                ex is UHttpException ||
                ex is Http11RequestException)
            {
                return ex;
            }

            return new Http11RequestException("The request body source failed: " + ex.Message, ex);
        }

        /// <summary>
        /// Wraps a failure thrown by the request trailer provider, on HTTP/1.1 and HTTP/2 alike: the
        /// caller's code, like the body source, so a non-retryable request fault (#1397). Cancellation
        /// and already-mapped errors pass through unchanged; so does a failure already wrapped.
        /// </summary>
        internal static Exception FromTrailerProvider(Exception ex)
        {
            if (ex is OperationCanceledException ||
                ex is UHttpException ||
                ex is Http11RequestException)
            {
                return ex;
            }

            return new Http11RequestException("The request trailer provider failed: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// The one mapping of HTTP/1.1 failures to the error model, shared by the dispatch path
    /// (<see cref="DispatchFailureMapper.MapDispatchAttemptFailure"/>), the response body source and the
    /// CONNECT reply reader (#669). Timeout and caller-cancellation decisions stay with each caller,
    /// which knows its own tokens.
    /// </summary>
    internal static class Http11Failure
    {
        /// <summary>
        /// Returns the <see cref="UHttpException"/> for an HTTP/1.1 failure: a request fault is
        /// <see cref="UHttpErrorType.InvalidRequest"/>; a response over a limit is the non-retryable
        /// <see cref="UHttpErrorType.LimitExceeded"/>; any other response fault and a socket or stream I/O
        /// failure are <see cref="UHttpErrorType.NetworkError"/>. Returns null for any other exception,
        /// which the caller maps itself.
        /// </summary>
        internal static UHttpException TryMap(Exception ex)
        {
            switch (ex)
            {
                case Http11RequestException request:
                    return new UHttpException(new UHttpError(UHttpErrorType.InvalidRequest, request.Message, request));
                case Http11ResponseException response:
                    return new UHttpException(new UHttpError(
                        response.Kind == Http11FailureKind.LimitExceeded
                            ? UHttpErrorType.LimitExceeded
                            : UHttpErrorType.NetworkError,
                        DescribeResponseFailure(response),
                        response));
                case IOException _:
                case SocketException _:
                    return TransportFailure.NetworkError(ex);
                default:
                    return null;
            }
        }

        /// <summary>Builds and maps a response fault in one step (the CONNECT reply reader's failures).</summary>
        internal static UHttpException ResponseFailure(Http11FailureKind kind, string message, Exception innerException = null) =>
            TryMap(new Http11ResponseException(kind, message, innerException));

        /// <summary>
        /// True for a failure a persistent connection closed by the server while idle produces (RFC 9112
        /// Section 9.3.1): a socket or stream I/O fault, or EOF before the first status-line byte. A
        /// request fault is never one.
        /// </summary>
        internal static bool IsConnectionFailure(Exception ex)
        {
            return ex is IOException ||
                ex is SocketException ||
                (ex is Http11ResponseException response && response.Kind == Http11FailureKind.ClosedBeforeStatusLine);
        }

        private static string DescribeResponseFailure(Http11ResponseException response)
        {
            switch (response.Kind)
            {
                case Http11FailureKind.UnsupportedFraming:
                    return "Unsupported HTTP response: " + response.Message;
                case Http11FailureKind.LimitExceeded:
                    return "HTTP response exceeds a client limit: " + response.Message;
                case Http11FailureKind.ClosedBeforeStatusLine:
                    return response.Message;
                default:
                    return "Malformed HTTP response: " + response.Message;
            }
        }
    }
}
