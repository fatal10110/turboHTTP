using System;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Runtime configuration for the dispatcher and its bounded work queue.
    /// </summary>
    public sealed class MainThreadDispatcherSettings
    {
        /// <summary>
        /// Maximum queued user work items.
        /// </summary>
        public int UserQueueCapacity { get; set; } = 512;

        /// <summary>
        /// Backpressure policy when the queue is full.
        /// </summary>
        public MainThreadBackpressurePolicy BackpressurePolicy { get; set; } =
            MainThreadBackpressurePolicy.Reject;

        /// <summary>
        /// Wait timeout for <see cref="MainThreadBackpressurePolicy.Wait"/>.
        /// </summary>
        public TimeSpan WaitTimeout { get; set; } = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// Upper bound for pending queue waiters to avoid unbounded waiter growth.
        /// </summary>
        public int MaxPendingWaiters { get; set; } = 2048;

        /// <summary>
        /// Maximum work items executed per frame.
        /// </summary>
        public int MaxItemsPerFrame { get; set; } = 128;

        /// <summary>
        /// Maximum dispatch time budget per frame.
        /// </summary>
        public double MaxWorkTimeMs { get; set; } = 2.0;

        /// <summary>
        /// Number of user items to shed on low-memory callback.
        /// </summary>
        public int LowMemoryDropCount { get; set; } = 128;

        /// <summary>
        /// Enable direct inline execution when already on the main thread.
        /// </summary>
        public bool AllowInlineExecutionOnMainThread { get; set; } = true;

        /// <summary>Returns an independent copy of these settings.</summary>
        public MainThreadDispatcherSettings Clone()
        {
            return new MainThreadDispatcherSettings
            {
                UserQueueCapacity = UserQueueCapacity,
                BackpressurePolicy = BackpressurePolicy,
                WaitTimeout = WaitTimeout,
                MaxPendingWaiters = MaxPendingWaiters,
                MaxItemsPerFrame = MaxItemsPerFrame,
                MaxWorkTimeMs = MaxWorkTimeMs,
                LowMemoryDropCount = LowMemoryDropCount,
                AllowInlineExecutionOnMainThread = AllowInlineExecutionOnMainThread
            };
        }

        /// <summary>
        /// Checks the numeric limits; <see cref="WaitTimeout"/> and <see cref="BackpressurePolicy"/> are not
        /// checked. <see cref="MainThreadDispatcher.Configure"/> calls it on its own copy.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <see cref="UserQueueCapacity"/>, <see cref="MaxPendingWaiters"/>, <see cref="MaxItemsPerFrame"/> or
        /// <see cref="LowMemoryDropCount"/> is less than 1, or <see cref="MaxWorkTimeMs"/> is not greater than 0.
        /// </exception>
        public void Validate()
        {
            if (UserQueueCapacity < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(UserQueueCapacity),
                    UserQueueCapacity,
                    "UserQueueCapacity must be at least 1.");
            }

            if (MaxPendingWaiters < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaxPendingWaiters),
                    MaxPendingWaiters,
                    "MaxPendingWaiters must be at least 1.");
            }

            if (MaxItemsPerFrame < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaxItemsPerFrame),
                    MaxItemsPerFrame,
                    "MaxItemsPerFrame must be at least 1.");
            }

            if (MaxWorkTimeMs <= 0d)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaxWorkTimeMs),
                    MaxWorkTimeMs,
                    "MaxWorkTimeMs must be greater than 0.");
            }

            if (LowMemoryDropCount < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(LowMemoryDropCount),
                    LowMemoryDropCount,
                    "LowMemoryDropCount must be at least 1.");
            }
        }
    }
}
