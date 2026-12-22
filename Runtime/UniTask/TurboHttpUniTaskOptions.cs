#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
#if TURBOHTTP_UNITASK
using System.Threading;
using Cysharp.Threading.Tasks;

namespace TurboHTTP.UniTask
{
    /// <summary>
    /// Global configuration for TurboHTTP UniTask adapters.
    /// </summary>
    public static class TurboHttpUniTaskOptions
    {
        private static int _defaultPlayerLoopTiming = (int)PlayerLoopTiming.Update;

        /// <summary>
        /// Player-loop timing the adapters return a response in when the call passes none. Every value
        /// returns it on the main thread, from any calling thread. The default, <see cref="PlayerLoopTiming.Update"/>,
        /// adds no yield when the response await already resumed on the main thread (a call started there);
        /// from a worker thread it yields to Update like any other timing.
        /// </summary>
        /// <remarks>
        /// A worker thread that awaits after the response was returned stays on the worker, for every value: see
        /// the remarks on <see cref="UHttpClientUniTaskExtensions.AsUniTask(UHttpRequest, System.Threading.CancellationToken, PlayerLoopTiming?)"/>.
        /// </remarks>
        public static PlayerLoopTiming DefaultPlayerLoopTiming
        {
            get => (PlayerLoopTiming)Volatile.Read(ref _defaultPlayerLoopTiming);
            set => Interlocked.Exchange(ref _defaultPlayerLoopTiming, (int)value);
        }
    }
}
#endif
