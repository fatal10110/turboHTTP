using System;
using TurboHTTP.Core;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// The failure mappings HTTP/1.1 and HTTP/2 share, so equal failures surface as equal errors whichever
    /// protocol carried the request (#730). HTTP/1.1 message faults are mapped by
    /// <see cref="Http11Failure"/>, an expired deadline by
    /// <see cref="TurboHTTP.Core.Internal.RequestTimeoutError"/>.
    /// </summary>
    internal static class TransportFailure
    {
        /// <summary>
        /// Maps a connection or stream failure: an error already mapped is returned as is, a request body
        /// source or trailer provider fault (<see cref="Http11RequestException"/>, shared by both protocols)
        /// is the caller's non-retryable <see cref="UHttpErrorType.InvalidRequest"/> (#1345), and anything
        /// else, a library-internal cancellation included (#409), is a
        /// <see cref="UHttpErrorType.NetworkError"/>. Caller cancellation and the request deadline are
        /// decided before this by each caller, which knows its own tokens.
        /// </summary>
        internal static UHttpException Map(Exception ex) =>
            ex as UHttpException ??
            (ex is Http11RequestException ? Http11Failure.TryMap(ex) : null) ??
            NetworkError(ex);

        /// <summary>Wraps <paramref name="ex"/> as a network error that keeps its message.</summary>
        internal static UHttpException NetworkError(Exception ex) =>
            new UHttpException(new UHttpError(UHttpErrorType.NetworkError, ex.Message, ex));

        /// <summary>
        /// The error of a request that the transport's Dispose ended: a network error, never a timeout,
        /// before the response (#858) and while its body is read (#1338).
        /// </summary>
        internal static UHttpException TransportDisposed(Exception inner) =>
            new UHttpException(new UHttpError(
                UHttpErrorType.NetworkError,
                "The transport was disposed while the request was in flight.",
                inner));
    }
}
