namespace TurboHTTP.Unity
{
    /// <summary>
    /// Dispatcher runtime lifecycle state.
    /// </summary>
    public enum MainThreadDispatcherLifecycleState
    {
        /// <summary>
        /// No dispatcher object exists: before the first use, or after it was destroyed. The next use on the main
        /// thread creates it.
        /// </summary>
        Uninitialized = 0,

        /// <summary>The dispatcher object is being created on the main thread.</summary>
        Initializing = 1,

        /// <summary>The dispatcher runs queued work once per frame.</summary>
        Ready = 2,

        /// <summary>The application is quitting: queued work was canceled and new work is rejected.</summary>
        Disposing = 3,

        /// <summary>
        /// Editor only: Play Mode is exiting or the domain is reloading. Queued work was canceled and new work is
        /// rejected until the next Play session.
        /// </summary>
        Reloading = 4
    }
}
