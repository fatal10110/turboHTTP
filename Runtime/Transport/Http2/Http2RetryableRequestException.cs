using TurboHTTP.Core;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// A request failure that <see cref="RawSocketTransport"/> may replay on another HTTP/2 connection.
    /// Raised only before the response started and never for a handler fault, so a replay can never
    /// deliver a second <see cref="IHttpHandler.OnResponseStartAsync"/>. When not replayed it surfaces as the
    /// <see cref="UHttpException"/> it is, with the same <see cref="UHttpError"/>.
    /// </summary>
    internal sealed class Http2RetryableRequestException : UHttpException
    {
        internal Http2RetryableRequestException(
            UHttpError error,
            bool requestNotProcessed,
            bool http11Required = false,
            bool requestBodyUnused = false)
            : base(error)
        {
            RequestNotProcessed = requestNotProcessed;
            Http11Required = http11Required;
            RequestBodyUnused = requestBodyUnused;
        }

        /// <summary>
        /// True when the peer ended the request, or the connection before the request was sent, with
        /// HTTP_1_1_REQUIRED (RFC 9113 Section 7): a replay goes over HTTP/1.1 (#707).
        /// </summary>
        internal bool Http11Required { get; }

        /// <summary>
        /// True when the peer cannot have processed the request: a stream above a GOAWAY last-stream-id,
        /// RST_STREAM(REFUSED_STREAM), or a stream that was never opened because the connection stopped
        /// accepting new streams (RFC 9113 Section 8.7). Safe to replay for any method. False when the
        /// connection failed before the response started; only idempotent requests may be replayed.
        /// </summary>
        internal bool RequestNotProcessed { get; }

        /// <summary>
        /// True when the connection refused the request before anything opened its body: even a body that can be
        /// sent only once is still whole, so the replay does not need a replayable one (#717).
        /// </summary>
        internal bool RequestBodyUnused { get; }
    }
}
