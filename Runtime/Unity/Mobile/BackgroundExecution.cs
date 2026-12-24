using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Permission to keep running in the background, held for one request.
    /// <see cref="BackgroundNetworkingInterceptor"/> disposes it when the request ends.
    /// </summary>
    public interface IBackgroundExecutionScope : IAsyncDisposable
    {
        /// <summary>Identifier of the scope, reported with a queued request.</summary>
        string ScopeId { get; }

        /// <summary>When the scope was acquired (UTC).</summary>
        DateTime StartedAtUtc { get; }

        /// <summary>
        /// Background time left; <see cref="TimeSpan.MaxValue"/> when unknown or unlimited, as in the foreground.
        /// Read from thread-pool threads, possibly after the scope was disposed. An exception is treated as an unknown
        /// budget.
        /// </summary>
        TimeSpan RemainingBudget { get; }

        /// <summary>
        /// Canceled when the platform ends background execution for this scope; the interceptor then cancels the
        /// request.
        /// </summary>
        CancellationToken ExpirationToken { get; }
    }

    /// <summary>
    /// Connects <see cref="BackgroundNetworkingInterceptor"/> to a platform's background execution. Implement it
    /// to replace the bundled iOS and Android bridges. One instance serves concurrent requests.
    /// </summary>
    public interface IBackgroundExecutionBridge
    {
        /// <summary>
        /// Acquires a scope before a request is sent. Called on the thread that sends the request.
        /// </summary>
        /// <param name="context">Context of the request.</param>
        /// <param name="cancellationToken">The request's cancellation token.</param>
        /// <returns>
        /// The scope, which the interceptor disposes, or null when none is available. After null or an exception the
        /// request is sent without a scope, as in the foreground.
        /// </returns>
        ValueTask<IBackgroundExecutionScope> AcquireAsync(
            RequestContext context,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Optional extension for bridges that can persist deferred background work
    /// outside the current process (e.g., Android WorkManager).
    /// </summary>
    public interface IDeferredBackgroundWorkBridge
    {
        /// <summary>
        /// Registers deferred work for a request that was just put into the replay queue.
        /// </summary>
        /// <param name="dedupeKey">The request's replay dedupe key, which identifies the work.</param>
        /// <returns>
        /// <see langword="false"/> when nothing was registered, for example because the key is registered already. The
        /// request stays in the replay queue either way.
        /// </returns>
        bool TryEnqueueDeferredWork(string dedupeKey);

        /// <summary>
        /// Ends the deferred work of a request whose replay has a final outcome.
        /// </summary>
        /// <param name="dedupeKey">The key given to <see cref="TryEnqueueDeferredWork"/>.</param>
        /// <returns>Whether work with that key was registered.</returns>
        bool TryMarkReplayComplete(string dedupeKey);
    }
}
