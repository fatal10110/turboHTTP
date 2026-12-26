using System;
using TurboHTTP.Core;

namespace TurboHTTP.Parallel
{
    /// <summary>
    /// The outcome of one request of a
    /// <see cref="ParallelRequestExtensions.BatchAsync(UHttpClient, System.Collections.Generic.IEnumerable{UHttpRequest}, System.Threading.CancellationToken)"/>
    /// call: a <see cref="Response"/> or an <see cref="Error"/>, never both. The caller owns the response and
    /// must dispose it.
    /// </summary>
    public sealed class ParallelRequestResult
    {
        internal ParallelRequestResult(int index, UHttpRequest request, UHttpResponse response, UHttpException error)
        {
            Index = index;
            Request = request;
            Response = response;
            Error = error;
        }

        /// <summary>The position of the request in the collection given to the call, from 0.</summary>
        public int Index { get; }

        /// <summary>The request object given to the call. The call does not dispose it.</summary>
        public UHttpRequest Request { get; }

        /// <summary>
        /// The buffered response, or null when the request failed. An HTTP 4xx or 5xx response is a response, not
        /// a failure. The caller must dispose it.
        /// </summary>
        public UHttpResponse Response { get; }

        /// <summary>
        /// Why the request got no response, or null when it got one. An exception other than
        /// <see cref="UHttpException"/> (for example an <see cref="ObjectDisposedException"/> of a disposed client)
        /// is the <see cref="Exception.InnerException"/> of an error of type <see cref="UHttpErrorType.Unknown"/>,
        /// or of type <see cref="UHttpErrorType.Cancelled"/> for an <see cref="OperationCanceledException"/> that
        /// the caller's token did not cause.
        /// </summary>
        public UHttpException Error { get; }

        /// <summary>
        /// True when the request got a response, whatever its status code. For a 2xx check read
        /// <see cref="UHttpResponse.IsSuccessStatusCode"/> of <see cref="Response"/>.
        /// </summary>
        public bool IsSuccess => Error == null;
    }
}
