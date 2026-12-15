using System;
using System.Threading;
using TurboHTTP.Core;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// The HTTP/1.1 stale-connection retry decisions (#675), one policy for direct and proxied
    /// requests (#830): when a reused connection is armed with the first-byte watchdog (#47), when a
    /// failed attempt is sent once more on a newly connected socket (RFC 9112 Section 9.3.1,
    /// RFC 9110 Section 9.2.2), and how a committed non-replayable body failure surfaces. It knows
    /// no pool or socket: the caller passes whether the connection was reused.
    /// </summary>
    internal sealed class Http11StaleRetryPolicy
    {
        /// <param name="reusedConnectionFirstByteTimeout">
        /// The pool's first-byte watchdog for reused connections; <see cref="Timeout.InfiniteTimeSpan"/>
        /// disables it.
        /// </param>
        internal Http11StaleRetryPolicy(TimeSpan reusedConnectionFirstByteTimeout)
        {
            ReusedConnectionFirstByteTimeout = reusedConnectionFirstByteTimeout;
        }

        internal TimeSpan ReusedConnectionFirstByteTimeout { get; }

        /// <summary>
        /// The first-byte watchdog for an HTTP/1.1 attempt (#47): armed on a reused connection for an
        /// idempotent, replayable request, where a silent connection is retried once on a newly
        /// connected one, directly or through the proxy (#830). The retry connection is not armed:
        /// like any other fresh connection it waits for the request timeout, so a slow response is not
        /// failed or sent a third time (#821). <see cref="Timeout.InfiniteTimeSpan"/> = not armed.
        /// </summary>
        internal TimeSpan GetFirstByteTimeout(bool connectionIsReused, UHttpRequest request)
        {
            if (!connectionIsReused ||
                !request.Method.IsIdempotent() ||
                request.Content.Replayability == RequestBodyReplayability.NonReplayable)
            {
                return Timeout.InfiniteTimeSpan;
            }

            return ReusedConnectionFirstByteTimeout;
        }

        /// <summary>
        /// True when an attempt on a reused connection failed the way a connection the server closed
        /// while idle does and the request may be sent once more on a new connection.
        /// </summary>
        internal bool ShouldRetryOnNewConnection(
            Exception ex,
            bool connectionIsReused,
            UHttpRequest request,
            Http11RequestWriteState writeState)
        {
            return connectionIsReused &&
                IsStaleConnectionFailure(ex) &&
                CanReplay(request, writeState);
        }

        /// <summary>
        /// RFC 9112 sec 9.3.1: a persistent connection the server closed while idle shows up as a
        /// write/read fault or as EOF before the first status-line byte; a request fault (the caller's
        /// body source or request shape) never does (#666, #669).
        /// </summary>
        internal static bool IsStaleConnectionFailure(Exception ex)
        {
            return Http11Failure.IsConnectionFailure(ex);
        }

        /// <summary>
        /// Whether a request may be sent again after a transport failure. A non-replayable body never
        /// is; an idempotent request always is; a non-idempotent one only while the server cannot have
        /// received it completely (RFC 9110 sec 9.2.2): no body byte committed and, for a bodiless
        /// request, the head not fully written.
        /// </summary>
        internal static bool CanReplay(UHttpRequest request, Http11RequestWriteState writeState)
        {
            if (request.Content.Replayability == RequestBodyReplayability.NonReplayable)
                return false;

            if (request.Method.IsIdempotent())
                return true;

            return writeState != null &&
                !writeState.HasCommittedBodyBytes &&
                !writeState.HasWrittenCompleteMessage;
        }

        /// <summary>
        /// True when a connection failure hit a non-replayable body after its bytes started going
        /// out: it surfaces as <see cref="CreateCommittedNonReplayableBodyFailure"/>, not as a retry.
        /// </summary>
        internal static bool ShouldSurfaceCommittedNonReplayableBodyFailure(
            UHttpRequest request,
            Http11RequestWriteState writeState,
            CancellationToken transportToken,
            Exception ex)
        {
            return !transportToken.IsCancellationRequested &&
                request.Content.Replayability == RequestBodyReplayability.NonReplayable &&
                writeState != null &&
                writeState.HasCommittedBodyBytes &&
                Http11Failure.IsConnectionFailure(ex);
        }

        /// <summary>
        /// The one classification of a failed attempt for the single filtered catch clause of the stale
        /// retry (#320, #826): a retry on a new connection (<see cref="ShouldRetryOnNewConnection"/>), a
        /// committed non-replayable body failure to surface
        /// (<see cref="ShouldSurfaceCommittedNonReplayableBodyFailure"/>), or neither. The two exclude
        /// each other (a retry needs a replayable body, the surfaced failure a non-replayable one), and
        /// the retry is checked first, as the former clause order did.
        /// </summary>
        internal Http11AttemptFailure ClassifyAttemptFailure(
            Exception ex,
            bool connectionIsReused,
            UHttpRequest request,
            Http11RequestWriteState writeState,
            CancellationToken transportToken)
        {
            if (ShouldRetryOnNewConnection(ex, connectionIsReused, request, writeState))
                return Http11AttemptFailure.RetryOnNewConnection;

            return ShouldSurfaceCommittedNonReplayableBodyFailure(request, writeState, transportToken, ex)
                ? Http11AttemptFailure.CommittedNonReplayableBody
                : Http11AttemptFailure.Rethrow;
        }

        internal static UHttpException CreateCommittedNonReplayableBodyFailure(Exception ex)
        {
            return new UHttpException(new UHttpError(
                UHttpErrorType.NetworkError,
                "Connection failed after a non-replayable request body started sending. The request cannot be retried.",
                ex));
        }
    }

    /// <summary>What the stale-retry dispatch does with a failed attempt (<see cref="Http11StaleRetryPolicy.ClassifyAttemptFailure"/>).</summary>
    internal enum Http11AttemptFailure
    {
        /// <summary>The failure propagates unchanged.</summary>
        Rethrow,

        /// <summary>The request is sent once more on a new connection.</summary>
        RetryOnNewConnection,

        /// <summary>A non-replayable body was committed: surfaces as a network error that says so.</summary>
        CommittedNonReplayableBody
    }
}
