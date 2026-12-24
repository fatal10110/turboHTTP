namespace TurboHTTP.Unity
{
    /// <summary>
    /// Backpressure behavior when the main-thread user-work queue reaches capacity.
    /// </summary>
    public enum MainThreadBackpressurePolicy
    {
        /// <summary>
        /// Reject newly enqueued user work immediately.
        /// </summary>
        Reject = 0,

        /// <summary>
        /// Wait for queue capacity until cancellation/timeout. Waiting work enters the queue in the order it was
        /// offered.
        /// </summary>
        Wait = 1,

        /// <summary>
        /// Drop the oldest queued user work and accept the new one. The dropped item's task faults
        /// with <see cref="MainThreadDispatchRejectedException"/>
        /// (<see cref="MainThreadDispatchRejectionReason.DroppedOldest"/>).
        /// Control-plane work is never dropped.
        /// </summary>
        DropOldest = 2
    }
}
