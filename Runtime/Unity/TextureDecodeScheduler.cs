#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Unity.Decoders;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Global configuration for <see cref="TextureDecodeScheduler"/>.
    /// </summary>
    public sealed class TextureDecodeSchedulerOptions
    {
        /// <summary>
        /// Maximum number of texture decodes that run at the same time. At least 1; default 2.
        /// </summary>
        public int MaxConcurrentDecodes { get; set; } = 2;

        /// <summary>
        /// Maximum number of decodes waiting for a free worker. A decode scheduled while the queue is full fails
        /// with <see cref="InvalidOperationException"/>. At least 1; default 128.
        /// </summary>
        public int MaxQueuedDecodes { get; set; } = 128;

        /// <summary>Returns an independent copy of these options.</summary>
        public TextureDecodeSchedulerOptions Clone()
        {
            return new TextureDecodeSchedulerOptions
            {
                MaxConcurrentDecodes = MaxConcurrentDecodes,
                MaxQueuedDecodes = MaxQueuedDecodes
            };
        }

        /// <summary>
        /// Checks both values. <see cref="TextureDecodeScheduler.Configure"/> calls it on its own copy.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">A value is less than 1.</exception>
        public void Validate()
        {
            if (MaxConcurrentDecodes < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxConcurrentDecodes));
            if (MaxQueuedDecodes < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxQueuedDecodes));
        }
    }

    /// <summary>
    /// Scheduler metrics for texture decode queues.
    /// </summary>
    public readonly struct TextureDecodeSchedulerMetrics
    {
        /// <summary>
        /// Creates a snapshot from the given values.
        /// </summary>
        /// <param name="queueDepth">Value of <see cref="QueueDepth"/>.</param>
        /// <param name="activeWorkers">Value of <see cref="ActiveWorkers"/>.</param>
        /// <param name="scheduled">Value of <see cref="Scheduled"/>.</param>
        /// <param name="completed">Value of <see cref="Completed"/>.</param>
        /// <param name="dropped">Value of <see cref="Dropped"/>.</param>
        /// <param name="rejected">Value of <see cref="Rejected"/>.</param>
        public TextureDecodeSchedulerMetrics(
            int queueDepth,
            int activeWorkers,
            long scheduled,
            long completed,
            long dropped,
            long rejected)
        {
            QueueDepth = queueDepth;
            ActiveWorkers = activeWorkers;
            Scheduled = scheduled;
            Completed = completed;
            Dropped = dropped;
            Rejected = rejected;
        }

        /// <summary>
        /// Decodes waiting for a worker. A canceled one is counted until a worker takes it off the queue.
        /// </summary>
        public int QueueDepth { get; }

        /// <summary>Decodes running now.</summary>
        public int ActiveWorkers { get; }

        /// <summary>Decodes accepted into the queue since the session started.</summary>
        public long Scheduled { get; }

        /// <summary>
        /// Decodes that left a worker since the session started, successful, failed or canceled.
        /// </summary>
        public long Completed { get; }

        /// <summary>
        /// Queued decodes shed on <c>Application.lowMemory</c> since the session started. Each one fails with
        /// <see cref="MainThreadDispatchRejectedException"/>.
        /// </summary>
        public long Dropped { get; }

        /// <summary>
        /// Decodes refused since the session started because
        /// <see cref="TextureDecodeSchedulerOptions.MaxQueuedDecodes"/> were waiting.
        /// </summary>
        public long Rejected { get; }
    }

    internal readonly struct ScheduledTextureDecodeResult
    {
        public ScheduledTextureDecodeResult(Texture2D texture, TimeSpan queueLatency)
        {
            Texture = texture;
            QueueLatency = queueLatency;
        }

        public Texture2D Texture { get; }
        public TimeSpan QueueLatency { get; }
    }

    /// <summary>
    /// Bounded scheduler for texture decode/finalization work.
    /// </summary>
    public sealed class TextureDecodeScheduler
    {
        private static TextureDecodeScheduler s_shared;

        /// <summary>The scheduler the texture handlers use, created on first access (#965).</summary>
        public static TextureDecodeScheduler Shared => Volatile.Read(ref s_shared) ?? CreateShared();

        private readonly object _gate = new object();
        private readonly Queue<PendingDecode> _pending = new Queue<PendingDecode>();

        private TextureDecodeSchedulerOptions _options = new TextureDecodeSchedulerOptions();
        private int _activeWorkers;

        // Bumped by ResetStaticState under _gate. A decode started before a reset (Enter Play Mode
        // without a domain reload) releases no slot of the new session's count when it ends (#1329).
        private int _epoch;

        // 1 once the Application.lowMemory subscription was made or requested (#965). Interlocked/Volatile.
        private int _lowMemoryHooked;

        private long _scheduled;
        private long _completed;
        private long _dropped;
        private long _rejected;

        // Set while this thread runs PumpWorkers: a decode that finishes synchronously inside the
        // loop leaves its freed slot to that loop instead of pumping again one stack level deeper (#1001).
        [ThreadStatic]
        private static TextureDecodeScheduler t_pumping;

        private static TextureDecodeScheduler CreateShared()
        {
            var created = new TextureDecodeScheduler();
            return Interlocked.CompareExchange(ref s_shared, created, null) ?? created;
        }

        // Resets an existing scheduler and never creates one (#965). Internal for tests (#1329).
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetStaticState()
        {
            var shared = Volatile.Read(ref s_shared);
            if (shared == null)
                return;

            Application.lowMemory -= shared.OnLowMemory;
            Volatile.Write(ref shared._lowMemoryHooked, 0);

            lock (shared._gate)
            {
                // Cancel all pending decodes
                while (shared._pending.Count > 0)
                {
                    var item = shared._pending.Dequeue();
                    item.Registration.Dispose();
                    item.Task.TrySetCanceled();
                }

                shared._options = new TextureDecodeSchedulerOptions();
                shared._activeWorkers = 0;
                shared._epoch++;
                shared._scheduled = 0;
                shared._completed = 0;
                shared._dropped = 0;
                shared._rejected = 0;
            }
        }

        private TextureDecodeScheduler()
        {
        }

        // The first scheduled decode subscribes to Application.lowMemory (#965): directly on the main thread, else
        // through the dispatcher, so a worker thread calls no engine API.
        private void EnsureLowMemoryHook()
        {
            if (Volatile.Read(ref _lowMemoryHooked) != 0 || Interlocked.Exchange(ref _lowMemoryHooked, 1) != 0)
                return;

            if (MainThreadDispatcher.IsMainThread())
                SubscribeLowMemory();
            else
                _ = SubscribeLowMemoryFromWorkerAsync();
        }

        // Never faults: a refused or canceled dispatch (quit, reload) lets the next decode try again.
        private async Task SubscribeLowMemoryFromWorkerAsync()
        {
            try
            {
                await MainThreadDispatcher.ExecuteControlAsync(SubscribeLowMemory).ConfigureAwait(false);
            }
            catch (Exception)
            {
                Volatile.Write(ref _lowMemoryHooked, 0);
            }
        }

        private void SubscribeLowMemory()
        {
            Application.lowMemory -= OnLowMemory;
            Application.lowMemory += OnLowMemory;
        }

        /// <summary>
        /// Returns a copy of the options in use. Changing it has no effect until it is passed to
        /// <see cref="Configure"/>. Callable from any thread.
        /// </summary>
        public TextureDecodeSchedulerOptions GetOptions()
        {
            lock (_gate)
            {
                return _options.Clone();
            }
        }

        /// <summary>
        /// Replaces the options; call it once at startup. Callable from any thread.
        /// </summary>
        /// <remarks>
        /// The options are copied. A higher <see cref="TextureDecodeSchedulerOptions.MaxConcurrentDecodes"/> starts
        /// waiting decodes before this method returns; a lower one lets the running decodes finish. Queued decodes
        /// stay queued when <see cref="TextureDecodeSchedulerOptions.MaxQueuedDecodes"/> is lowered. In the Editor
        /// each Play session starts from the defaults.
        /// </remarks>
        /// <param name="options">The new options.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">A value is less than 1; nothing is changed.</exception>
        public void Configure(TextureDecodeSchedulerOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var clone = options.Clone();
            clone.Validate();

            lock (_gate)
            {
                _options = clone;
            }

            PumpWorkers();
        }

        internal Task<ScheduledTextureDecodeResult> ScheduleAsync(
            Func<CancellationToken, Task<Texture2D>> decodeAsync,
            CancellationToken cancellationToken)
        {
            if (decodeAsync == null) throw new ArgumentNullException(nameof(decodeAsync));

            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<ScheduledTextureDecodeResult>(cancellationToken);

            EnsureLowMemoryHook();

            var tcs = new TaskCompletionSource<ScheduledTextureDecodeResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken))
                : default;

            lock (_gate)
            {
                var config = _options;

                if (_pending.Count >= config.MaxQueuedDecodes)
                {
                    _rejected++;
                    registration.Dispose();
                    return Task.FromException<ScheduledTextureDecodeResult>(
                        new InvalidOperationException(
                            "Texture decode scheduler queue is full."));
                }

                _pending.Enqueue(new PendingDecode(
                    decodeAsync,
                    tcs,
                    registration,
                    cancellationToken,
                    Stopwatch.GetTimestamp()));
                _scheduled++;
            }

            PumpWorkers();
            return tcs.Task;
        }

        /// <summary>
        /// Returns a consistent snapshot of the queue and its counters. Callable from any thread.
        /// </summary>
        public TextureDecodeSchedulerMetrics GetMetrics()
        {
            lock (_gate)
            {
                return new TextureDecodeSchedulerMetrics(
                    queueDepth: _pending.Count,
                    activeWorkers: _activeWorkers,
                    scheduled: _scheduled,
                    completed: _completed,
                    dropped: _dropped,
                    rejected: _rejected);
            }
        }

        /// <summary>
        /// Warms up the registered managed image decoders; the same as
        /// <see cref="DecoderRegistry.WarmupImageDecodersAsync"/>. It does not use the decode queue.
        /// </summary>
        /// <param name="cancellationToken">
        /// Passed to every decoder, and checked before each one. Once it is canceled, the warmup ends as canceled
        /// when the running decoder reports the cancellation, or before the next decoder.
        /// </param>
        public Task WarmupAsync(CancellationToken cancellationToken = default)
        {
            return DecoderRegistry.WarmupImageDecodersAsync(cancellationToken);
        }

        /// <summary>
        /// Starts queued decodes up to the concurrency limit. Called without <see cref="_gate"/>: each
        /// item is taken (and its worker slot counted) under the lock, and its decode delegate starts
        /// only after the lock is released, so no decoder, dispatcher or Unity code runs under it (#1001).
        /// </summary>
        private void PumpWorkers()
        {
            if (ReferenceEquals(t_pumping, this))
                return;

            t_pumping = this;
            try
            {
                while (true)
                {
                    PendingDecode item;
                    int epoch;
                    lock (_gate)
                    {
                        if (_activeWorkers >= _options.MaxConcurrentDecodes || _pending.Count == 0)
                            return;

                        item = _pending.Dequeue();
                        _activeWorkers++;
                        epoch = _epoch;
                    }

                    // Owned by its own finally, which releases the worker slot on every path.
                    _ = RunDecodeAsync(item, epoch);
                }
            }
            finally
            {
                t_pumping = null;
            }
        }

        /// <summary>Whether the calling thread holds the scheduler lock. Internal for tests (#1001).</summary>
        internal bool IsGateHeldByCurrentThread => Monitor.IsEntered(_gate);

        private async Task RunDecodeAsync(PendingDecode item, int epoch)
        {
            try
            {
                if (item.Task.Task.IsCompleted || item.CancellationToken.IsCancellationRequested)
                {
                    item.Registration.Dispose();
                    item.Task.TrySetCanceled(item.CancellationToken);
                    return;
                }

                // From here cancellation reaches the decode through its token only. A registration
                // that completed the task while the decode ran would drop the finished texture,
                // which is never garbage collected (#94); the decode itself releases what it
                // created when it observes the token.
                item.Registration.Dispose();
                if (item.Task.Task.IsCompleted)
                    return;

                var queueLatencyTicks = Stopwatch.GetTimestamp() - item.EnqueueTimestamp;
                // Tick precise: TimeSpan.FromSeconds(double) rounds to whole milliseconds on Unity's Mono
                // runtime (#1557), which would report most queue latencies as zero.
                var queueLatency = queueLatencyTicks <= 0
                    ? TimeSpan.Zero
                    : TimeSpan.FromTicks((long)(queueLatencyTicks * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));

                var texture = await item.DecodeAsync(item.CancellationToken).ConfigureAwait(false);
                item.Task.TrySetResult(new ScheduledTextureDecodeResult(texture, queueLatency));
            }
            catch (OperationCanceledException)
            {
                item.Task.TrySetCanceled(item.CancellationToken);
            }
            catch (Exception ex)
            {
                item.Task.TrySetException(ex);
            }
            finally
            {
                item.Registration.Dispose();

                lock (_gate)
                {
                    // A reset since this decode started zeroed the count it took its slot from.
                    if (epoch == _epoch)
                    {
                        _completed++;
                        _activeWorkers = Math.Max(0, _activeWorkers - 1);
                    }
                }

                PumpWorkers();
            }
        }

        /// <summary>
        /// The <c>Application.lowMemory</c> handler: sheds half of the queued (not yet started) decodes.
        /// They fault with <see cref="MainThreadDispatchRejectedException"/>
        /// (<see cref="MainThreadDispatchRejectionReason.LowMemory"/>), not a cancellation, so a shed is
        /// distinguishable from the caller's own cancellation (#972). Internal for tests.
        /// </summary>
        internal void OnLowMemory()
        {
            List<PendingDecode> dropped = null;

            lock (_gate)
            {
                if (_pending.Count == 0)
                    return;

                var toDrop = Math.Max(1, _pending.Count / 2);
                dropped = new List<PendingDecode>(toDrop);
                for (var i = 0; i < toDrop && _pending.Count > 0; i++)
                {
                    dropped.Add(_pending.Dequeue());
                    _dropped++;
                }
            }

            var shed = new MainThreadDispatchRejectedException(
                MainThreadDispatchRejectionReason.LowMemory,
                "Texture decode queue item dropped due to low-memory pressure.");
            for (var i = 0; i < dropped.Count; i++)
            {
                dropped[i].Registration.Dispose();
                dropped[i].Task.TrySetException(shed);
            }

            Debug.LogWarning(
                "[TurboHTTP] Texture decode scheduler dropped " +
                dropped.Count +
                " queued decode item(s) due to low-memory pressure.");
        }

        private readonly struct PendingDecode
        {
            public PendingDecode(
                Func<CancellationToken, Task<Texture2D>> decodeAsync,
                TaskCompletionSource<ScheduledTextureDecodeResult> task,
                CancellationTokenRegistration registration,
                CancellationToken cancellationToken,
                long enqueueTimestamp)
            {
                DecodeAsync = decodeAsync;
                Task = task;
                Registration = registration;
                CancellationToken = cancellationToken;
                EnqueueTimestamp = enqueueTimestamp;
            }

            public Func<CancellationToken, Task<Texture2D>> DecodeAsync { get; }
            public TaskCompletionSource<ScheduledTextureDecodeResult> Task { get; }
            public CancellationTokenRegistration Registration { get; }
            public CancellationToken CancellationToken { get; }
            public long EnqueueTimestamp { get; }
        }
    }
}
