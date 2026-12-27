using System;
using System.Threading;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// Decides whether a request that failed on an HTTP/2 connection may be sent again (RFC 9113 Section 8.7,
    /// RFC 9110 Section 9.2.2). Stateless.
    /// </summary>
    internal static class Http2ReplayPolicy
    {
        // Replays of one request after HTTP/2 failures that RFC 9113 Section 8.7 marks as unprocessed
        // (REFUSED_STREAM, above a GOAWAY last-stream-id). Bounded so a peer that refuses every stream
        // cannot loop a request forever.
        internal const int MaxH2UnprocessedRetries = 3;

        /// <summary>
        /// A not-processed failure is replayed for any method (RFC 9113 Section 8.7); a connection
        /// failure before the response started only for idempotent methods (RFC 9110 Section 9.2.2) and
        /// once. A failure with HTTP_1_1_REQUIRED (#707) follows the same method rule whatever
        /// <paramref name="attempt"/> is: its replay goes over HTTP/1.1, so it cannot fail that way again.
        /// All need a body that can be sent again, or one the refused attempt never opened (a request that met a
        /// connection closing after its idle timeout is never lost, #717).
        /// </summary>
        internal static bool ShouldRetryH2Request(
            Http2RetryableRequestException failure,
            UHttpRequest request,
            int attempt,
            CancellationToken ct)
        {
            if (failure == null ||
                ct.IsCancellationRequested ||
                (!failure.RequestBodyUnused &&
                 request.Content.Replayability == RequestBodyReplayability.NonReplayable))
            {
                return false;
            }

            if (failure.Http11Required)
                return failure.RequestNotProcessed || request.Method.IsIdempotent();

            return failure.RequestNotProcessed
                ? attempt < MaxH2UnprocessedRetries
                : attempt == 0 && request.Method.IsIdempotent();
        }

        // Wrappers are shallow; the bound only stops a pathological InnerException chain.
        private const int MaxRetryableUnwrapDepth = 8;

        /// <summary>
        /// The <see cref="Http2RetryableRequestException"/> that <paramref name="failure"/> is or wraps
        /// (through <see cref="UHttpException"/> or single-inner <see cref="AggregateException"/> wrappers),
        /// else null. A wrapped marker still means the request was not answered: the IL2CPP catch ladder
        /// once wrapped it as <see cref="UHttpErrorType.Unknown"/> and the replay was lost (#320). The HTTP/2
        /// layer never marks a request whose response started, so unwrapping cannot replay one.
        /// </summary>
        internal static Http2RetryableRequestException FindH2Retryable(Exception failure)
        {
            var current = failure;
            for (int depth = 0; current != null && depth < MaxRetryableUnwrapDepth; depth++)
            {
                if (current is Http2RetryableRequestException retryable)
                    return retryable;

                if (current is AggregateException aggregate)
                {
                    if (aggregate.InnerExceptions.Count != 1)
                        return null;

                    current = aggregate.InnerExceptions[0];
                }
                else if (current is UHttpException)
                {
                    current = current.InnerException;
                }
                else
                {
                    return null;
                }
            }

            return null;
        }
    }
}
