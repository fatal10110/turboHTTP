using System;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// The one error of an expired request deadline (<see cref="UHttpRequest.Timeout"/>): HTTP/1.1, HTTP/2
    /// and the mock transport report the same type and message (#632, #730). It lives in Core because the
    /// Testing module may not reference Transport.
    /// </summary>
    internal static class RequestTimeoutError
    {
        /// <summary>
        /// Builds the <see cref="UHttpErrorType.Timeout"/> error for a request whose
        /// <paramref name="timeout"/> expired; <paramref name="inner"/> is the failure it surfaced as, if any.
        /// </summary>
        internal static UHttpException Create(TimeSpan timeout, Exception inner = null) =>
            new UHttpException(new UHttpError(
                UHttpErrorType.Timeout,
                $"Request timed out after {timeout.TotalSeconds}s",
                inner));
    }
}
