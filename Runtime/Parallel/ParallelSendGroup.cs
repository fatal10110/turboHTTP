using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Parallel
{
    /// <summary>
    /// The sends of one <c>RaceAsync</c> or <c>AllOrNoneAsync</c> call, which stop as soon as one of them decides
    /// the call: the first response of a race, the first failure of all-or-none.
    /// </summary>
    /// <remarks>
    /// Each send writes only its own slot of <see cref="Responses"/> and <see cref="Errors"/>, and
    /// <see cref="_decidedBy"/> is claimed once with a CAS. Everything is read after <see cref="RunAsync"/>, which
    /// ends when every started send has ended, so the linked source is disposed after its last use.
    /// </remarks>
    internal sealed class ParallelSendGroup : IDisposable
    {
        private readonly UHttpClient _client;
        private readonly UHttpRequest[] _requests;
        private readonly bool _firstResponseWins;
        private readonly CancellationTokenSource _cancellation;
        private int _decidedBy = -1;

        internal ParallelSendGroup(
            UHttpClient client,
            UHttpRequest[] requests,
            bool firstResponseWins,
            CancellationToken cancellationToken)
        {
            _client = client;
            _requests = requests;
            _firstResponseWins = firstResponseWins;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Responses = new UHttpResponse[requests.Length];
            Errors = new Exception[requests.Length];
        }

        internal UHttpResponse[] Responses { get; }

        internal Exception[] Errors { get; }

        /// <summary>The index of the send that decided the call, or -1.</summary>
        internal int DecidedBy => Volatile.Read(ref _decidedBy);

        internal bool HasEveryResponse => Array.TrueForAll(Responses, r => r != null);

        /// <summary>Starts the sends and waits until all of them have ended. Does not throw what a send throws.</summary>
        internal async Task RunAsync()
        {
            var sends = new List<Task>(_requests.Length);
            for (int i = 0; i < _requests.Length; i++)
            {
                // A send can end before the next one starts; a decided or cancelled call starts nothing more.
                if (_cancellation.IsCancellationRequested)
                    break;

                sends.Add(SendAsync(i));
            }

            await Task.WhenAll(sends).ConfigureAwait(false);
        }

        /// <summary>
        /// The failure that decided the call, then the other failures in input order. A plain cancellation of
        /// another send only reports that this group cancelled it, so it is left out.
        /// </summary>
        internal List<Exception> CollectFailures()
        {
            int first = DecidedBy;
            var failures = new List<Exception> { Errors[first] };
            for (int i = 0; i < Errors.Length; i++)
            {
                if (i != first && Errors[i] != null && !IsPlainCancellation(Errors[i]))
                    failures.Add(Errors[i]);
            }

            return failures;
        }

        // A subtype carries information the caller can act on (a request queued for replay), so it is a failure.
        private static bool IsPlainCancellation(Exception error)
        {
            var type = error.GetType();
            return type == typeof(OperationCanceledException) || type == typeof(TaskCanceledException);
        }

        /// <summary>Disposes every response. A throwing body owner does not keep the others from being disposed.</summary>
        internal static void DisposeAll(UHttpResponse[] responses)
        {
            foreach (var response in responses)
                DisposeUnreturned(response);
        }

        public void Dispose()
        {
            _cancellation.Dispose();
        }

        // Never faults: Task.WhenAll must wait for all sends and lose none of their responses.
        private async Task SendAsync(int index)
        {
            UHttpResponse response;
            try
            {
                response = await _client.SendBufferedAsync(_requests[index], _cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Errors[index] = ex;
                if (!_firstResponseWins)
                    TryDecide(index);
                return;
            }

            if (_firstResponseWins && !TryDecide(index))
            {
                DisposeUnreturned(response);
                return;
            }

            Responses[index] = response;
        }

        private bool TryDecide(int index)
        {
            if (Interlocked.CompareExchange(ref _decidedBy, index, -1) != -1)
                return false;

            try
            {
                _cancellation.Cancel();
            }
            catch
            {
                // Best effort: a callback registered on the token threw. All callbacks have run, and the outcome
                // of this send must not be lost.
            }

            return true;
        }

        private static void DisposeUnreturned(UHttpResponse response)
        {
            try
            {
                response?.Dispose();
            }
            catch
            {
                // Best effort: a custom body owner threw. The response has released its request, and the caller
                // needs the result of the call, not the cleanup of a response it never sees.
            }
        }
    }
}
