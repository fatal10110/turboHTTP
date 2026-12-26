using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Parallel
{
    /// <summary>
    /// Sends several requests at once through one <see cref="UHttpClient"/>: all results
    /// (<c>BatchAsync</c>), the first response (<c>RaceAsync</c>), or every response or none
    /// (<c>AllOrNoneAsync</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every request goes through the client's full pipeline (interceptors, limits, timeouts) as
    /// <see cref="UHttpClient.SendBufferedAsync"/> sends it. An HTTP 4xx or 5xx response is a response, not a
    /// failure; a request fails when its send throws.
    /// </para>
    /// <para>
    /// The collection is enumerated once. It must hold at least one request, no null, and no request object
    /// twice. The requests stay the caller's: the helpers do not dispose them, as
    /// <see cref="UHttpClient.SendBufferedAsync"/> does not.
    /// </para>
    /// <para>
    /// The returned task ends only after every request the call started has ended, so nothing is still in flight
    /// afterwards. Every response that is not returned is disposed. Cancellation is cooperative: a custom
    /// interceptor or transport that ignores its token delays the end of the call until its request ends or
    /// times out.
    /// </para>
    /// </remarks>
    public static class ParallelRequestExtensions
    {
        /// <summary>
        /// Sends all requests at once, waits for every one of them, and returns one result per request in input
        /// order. A failed request does not stop the others.
        /// </summary>
        /// <param name="client">The client that sends the requests.</param>
        /// <param name="requests">The requests; see the remarks of <see cref="ParallelRequestExtensions"/>.</param>
        /// <param name="cancellationToken">
        /// Cancels the whole call. When it ends a request early, every response already received is disposed and
        /// the call throws <see cref="OperationCanceledException"/>.
        /// </param>
        /// <returns>The results in input order. The caller must dispose each <see cref="ParallelRequestResult.Response"/>.</returns>
        /// <exception cref="ArgumentException">
        /// <paramref name="requests"/> is null or empty, or holds a null or the same request object twice.
        /// </exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public static Task<ParallelRequestResult[]> BatchAsync(
            this UHttpClient client,
            IEnumerable<UHttpRequest> requests,
            CancellationToken cancellationToken = default)
        {
            return BatchCoreAsync(client, Materialize(client, requests), int.MaxValue, cancellationToken);
        }

        /// <summary>
        /// Like <see cref="BatchAsync(UHttpClient, IEnumerable{UHttpRequest}, CancellationToken)"/>, with at most
        /// <paramref name="maxConcurrency"/> requests of this call in flight at a time. They start in input order.
        /// The limit is local to the call and applies in addition to the client's own limits. A request's timeout
        /// starts when the request is sent, not while it waits for its turn.
        /// </summary>
        /// <param name="client">The client that sends the requests.</param>
        /// <param name="requests">The requests; see the remarks of <see cref="ParallelRequestExtensions"/>.</param>
        /// <param name="maxConcurrency">The most requests in flight at a time; at least 1.</param>
        /// <param name="cancellationToken">
        /// Cancels the whole call: waiting requests are not sent. When it ends a request early, every response
        /// already received is disposed and the call throws <see cref="OperationCanceledException"/>.
        /// </param>
        /// <returns>The results in input order. The caller must dispose each <see cref="ParallelRequestResult.Response"/>.</returns>
        /// <exception cref="ArgumentException">
        /// <paramref name="requests"/> is null or empty, or holds a null or the same request object twice.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConcurrency"/> is less than 1.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public static Task<ParallelRequestResult[]> BatchAsync(
            this UHttpClient client,
            IEnumerable<UHttpRequest> requests,
            int maxConcurrency,
            CancellationToken cancellationToken = default)
        {
            if (maxConcurrency < 1)
                throw new ArgumentOutOfRangeException(nameof(maxConcurrency), maxConcurrency, "Must be at least 1.");

            return BatchCoreAsync(client, Materialize(client, requests), maxConcurrency, cancellationToken);
        }

        /// <summary>
        /// Sends all requests at once and returns the first response, whatever its status code. The other requests
        /// are cancelled and their responses disposed; the call returns once they have ended.
        /// </summary>
        /// <remarks>
        /// A cancelled request may already have reached its server, so race only requests that are safe to send
        /// more than once.
        /// </remarks>
        /// <param name="client">The client that sends the requests.</param>
        /// <param name="requests">The requests; see the remarks of <see cref="ParallelRequestExtensions"/>.</param>
        /// <param name="cancellationToken">
        /// Cancels the whole call. A cancel that arrives after the first response does not discard that response.
        /// </param>
        /// <returns>The first response. The caller must dispose it.</returns>
        /// <exception cref="ArgumentException">
        /// <paramref name="requests"/> is null or empty, or holds a null or the same request object twice.
        /// </exception>
        /// <exception cref="AggregateException">Every request failed; holds each request's exception in input order.</exception>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="cancellationToken"/> was cancelled and no request got a response.
        /// </exception>
        public static Task<UHttpResponse> RaceAsync(
            this UHttpClient client,
            IEnumerable<UHttpRequest> requests,
            CancellationToken cancellationToken = default)
        {
            return RaceCoreAsync(client, Materialize(client, requests), cancellationToken);
        }

        /// <summary>
        /// Sends all requests at once and returns every response in input order, or none: the first failure cancels
        /// the other requests, disposes the responses already received and fails the call.
        /// </summary>
        /// <remarks>"None" is about the responses: a server may already have processed a request that is cancelled.</remarks>
        /// <param name="client">The client that sends the requests.</param>
        /// <param name="requests">The requests; see the remarks of <see cref="ParallelRequestExtensions"/>.</param>
        /// <param name="cancellationToken">Cancels the whole call.</param>
        /// <returns>The responses in input order. The caller must dispose each one.</returns>
        /// <exception cref="ArgumentException">
        /// <paramref name="requests"/> is null or empty, or holds a null or the same request object twice.
        /// </exception>
        /// <exception cref="AggregateException">
        /// A request failed. The first inner exception is the failure that stopped the call; the failures of other
        /// requests follow in input order. Requests that ended with a plain <see cref="OperationCanceledException"/>
        /// or <see cref="TaskCanceledException"/>, as those the call cancelled do, are left out.
        /// </exception>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="cancellationToken"/> was cancelled and not every request got a response.
        /// </exception>
        public static Task<UHttpResponse[]> AllOrNoneAsync(
            this UHttpClient client,
            IEnumerable<UHttpRequest> requests,
            CancellationToken cancellationToken = default)
        {
            return AllOrNoneCoreAsync(client, Materialize(client, requests), cancellationToken);
        }

        // Enumerates once: the sequence may create its requests while it is enumerated. The same object twice is
        // refused here because the client only guards the requests it created itself against a second send.
        private static UHttpRequest[] Materialize(UHttpClient client, IEnumerable<UHttpRequest> requests)
        {
            if (client == null)
                throw new ArgumentNullException(nameof(client));
            if (requests == null)
                throw new ArgumentNullException(nameof(requests));

            var list = new List<UHttpRequest>(requests);
            if (list.Count == 0)
                throw new ArgumentException("At least one request is required.", nameof(requests));

            var seen = new HashSet<UHttpRequest>();
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] == null)
                    throw new ArgumentException("The request at index " + i + " is null.", nameof(requests));
                if (!seen.Add(list[i]))
                {
                    throw new ArgumentException(
                        "The request at index " + i + " is already in the collection. Create one request per send.",
                        nameof(requests));
                }
            }

            return list.ToArray();
        }

        private static async Task<ParallelRequestResult[]> BatchCoreAsync(
            UHttpClient client,
            UHttpRequest[] requests,
            int maxConcurrency,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var responses = new UHttpResponse[requests.Length];
            var errors = new Exception[requests.Length];
            var gate = maxConcurrency < requests.Length ? new SemaphoreSlim(maxConcurrency, maxConcurrency) : null;
            try
            {
                var sends = new Task[requests.Length];
                for (int i = 0; i < sends.Length; i++)
                    sends[i] = SendBatchedAsync(client, requests[i], i, gate, responses, errors, cancellationToken);

                await Task.WhenAll(sends).ConfigureAwait(false);
            }
            finally
            {
                gate?.Dispose();
            }

            // A cancel that came after the last result changes nothing: every request has its outcome.
            if (cancellationToken.IsCancellationRequested && Array.Exists(errors, e => e is OperationCanceledException))
            {
                ParallelSendGroup.DisposeAll(responses);
                throw new OperationCanceledException(cancellationToken);
            }

            var results = new ParallelRequestResult[requests.Length];
            for (int i = 0; i < results.Length; i++)
                results[i] = new ParallelRequestResult(i, requests[i], responses[i], ToHttpException(errors[i]));

            return results;
        }

        // Never faults: the outcome goes to this request's own slot, which is read after Task.WhenAll.
        private static async Task SendBatchedAsync(
            UHttpClient client,
            UHttpRequest request,
            int index,
            SemaphoreSlim gate,
            UHttpResponse[] responses,
            Exception[] errors,
            CancellationToken cancellationToken)
        {
            bool entered = false;
            try
            {
                if (gate != null)
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    entered = true;
                }

                // A slot freed by a cancelled request can be granted before the wait sees the cancel.
                cancellationToken.ThrowIfCancellationRequested();
                responses[index] = await client.SendBufferedAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors[index] = ex;
            }
            finally
            {
                if (entered)
                    gate.Release();
            }
        }

        private static async Task<UHttpResponse> RaceCoreAsync(
            UHttpClient client,
            UHttpRequest[] requests,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (var group = new ParallelSendGroup(client, requests, firstResponseWins: true, cancellationToken))
            {
                await group.RunAsync().ConfigureAwait(false);

                if (group.DecidedBy >= 0)
                    return group.Responses[group.DecidedBy];

                // The caller's cancel is a cancel, also when some requests failed before it.
                cancellationToken.ThrowIfCancellationRequested();
                throw new AggregateException("Every request of the race failed.", group.Errors);
            }
        }

        private static async Task<UHttpResponse[]> AllOrNoneCoreAsync(
            UHttpClient client,
            UHttpRequest[] requests,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (var group = new ParallelSendGroup(client, requests, firstResponseWins: false, cancellationToken))
            {
                await group.RunAsync().ConfigureAwait(false);

                if (group.HasEveryResponse)
                    return group.Responses;

                ParallelSendGroup.DisposeAll(group.Responses);
                cancellationToken.ThrowIfCancellationRequested();
                throw new AggregateException("A request failed, so the others were cancelled.", group.CollectFailures());
            }
        }

        private static UHttpException ToHttpException(Exception error)
        {
            if (error == null)
                return null;
            if (error is UHttpException httpException)
                return httpException;

            var type = error is OperationCanceledException ? UHttpErrorType.Cancelled : UHttpErrorType.Unknown;
            return new UHttpException(new UHttpError(type, error.Message, error));
        }
    }
}
