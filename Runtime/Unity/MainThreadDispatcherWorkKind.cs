namespace TurboHTTP.Unity
{
    /// <summary>
    /// Work classification for the dispatcher queue.
    /// </summary>
    public enum MainThreadDispatcherWorkKind
    {
        /// <summary>
        /// Ordinary work, limited by the queue capacity, the backpressure policy and low-memory shedding.
        /// </summary>
        User = 0,

        /// <summary>
        /// Work that is never rejected or dropped for backpressure and runs before queued user work, for example the
        /// finalization of a decoded texture.
        /// </summary>
        Control = 1
    }
}
