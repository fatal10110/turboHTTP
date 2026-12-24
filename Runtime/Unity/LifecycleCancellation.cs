#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Source of lifecycle cancellation for coroutine-bound operations.
    /// </summary>
    public enum LifecycleCancellationReason
    {
        /// <summary>Not canceled.</summary>
        None = 0,

        /// <summary>The caller's cancellation token was canceled.</summary>
        ExplicitToken = 1,

        /// <summary>
        /// The owner object was destroyed, was already destroyed when the binding was made, or belonged to a Play
        /// session that ended.
        /// </summary>
        OwnerDestroyed = 2,

        /// <summary>
        /// The owner became inactive and the binding was made with <c>cancelOnOwnerInactive</c>.
        /// </summary>
        OwnerInactive = 3
    }

    /// <summary>
    /// Represents a bound lifecycle cancellation token.
    /// </summary>
    public sealed class LifecycleCancellationBinding : IDisposable
    {
        private readonly Action<LifecycleCancellationBinding> _onDispose;
        private readonly CancellationTokenSource _cts;
        private readonly CancellationTokenRegistration _externalRegistration;
        private int _reason;
        private int _disposed;

        internal LifecycleCancellationBinding(
            UnityEngine.Object owner,
            bool cancelOnOwnerInactive,
            CancellationToken externalToken,
            Action<LifecycleCancellationBinding> onDispose)
        {
            Owner = owner;
            CancelOnOwnerInactive = cancelOnOwnerInactive;
            _onDispose = onDispose;
            _cts = new CancellationTokenSource();

            if (externalToken.CanBeCanceled)
            {
                _externalRegistration = externalToken.Register(() =>
                {
                    Cancel(LifecycleCancellationReason.ExplicitToken);
                });
            }

            if (externalToken.IsCancellationRequested)
            {
                Cancel(LifecycleCancellationReason.ExplicitToken);
            }
        }

        internal UnityEngine.Object Owner { get; }
        internal bool CancelOnOwnerInactive { get; }

        /// <summary>
        /// Canceled when the owner's lifetime ends or the caller's token is canceled. Disposing the binding does
        /// not cancel it.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The binding is disposed; read the token before.</exception>
        public CancellationToken Token => _cts.Token;

        /// <summary>
        /// What canceled the binding first; <see cref="LifecycleCancellationReason.None"/> until then.
        /// </summary>
        public LifecycleCancellationReason Reason =>
            (LifecycleCancellationReason)Volatile.Read(ref _reason);

        /// <summary>
        /// Whether <see cref="Token"/> is canceled. Readable after <see cref="Dispose"/> too.
        /// </summary>
        public bool IsCancellationRequested => _cts.IsCancellationRequested;

        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal void Cancel(LifecycleCancellationReason reason)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (reason == LifecycleCancellationReason.None)
                reason = LifecycleCancellationReason.ExplicitToken;

            if (Interlocked.CompareExchange(ref _reason, (int)reason, 0) != 0)
                return;

            try
            {
                if (Volatile.Read(ref _disposed) == 0)
                    _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Dispose race — cancellation lost because binding is already disposed.
            }
        }

        /// <summary>
        /// Stops watching the owner and the caller's token without canceling <see cref="Token"/>. Safe to call
        /// more than once.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            _onDispose?.Invoke(this);
            _externalRegistration.Dispose();
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Creates and monitors lifecycle cancellation bindings for coroutine wrappers.
    /// </summary>
    public static class LifecycleCancellation
    {
        private static readonly object Gate = new object();
        private static readonly List<LifecycleCancellationBinding> ActiveBindings =
            new List<LifecycleCancellationBinding>();
        private static readonly List<PendingCancellation> PendingCancellations =
            new List<PendingCancellation>();

        private static LifecycleCancellationDriver _driver;
        private static int _driverEnsureQueued;

        // Session reset (SubsystemRegistration; with Enter Play Mode without a domain reload the statics
        // survive the previous session). Every binding still tracked belongs to the Play session that
        // ended: Unity destroyed its owners and its driver no longer polls, so each one is cancelled
        // (OwnerDestroyed) instead of dropped uncancelled, and that session's driver object is destroyed
        // (#963). Internal for tests.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetStaticState()
        {
            LifecycleCancellationBinding[] stale;
            lock (Gate)
            {
                stale = ActiveBindings.ToArray();
                ActiveBindings.Clear();
                PendingCancellations.Clear();
            }

            var driver = _driver;
            _driver = null;
            Interlocked.Exchange(ref _driverEnsureQueued, 0);

            if (driver != null)
                UnityEngine.Object.DestroyImmediate(driver.gameObject);

            for (var i = 0; i < stale.Length; i++)
            {
                try
                {
                    stale[i].Cancel(LifecycleCancellationReason.OwnerDestroyed);
                }
                catch (Exception ex)
                {
                    // A cancellation callback threw; the remaining bindings are still cancelled.
                    Debug.LogException(ex);
                }
            }
        }

        /// <summary>
        /// Creates a cancellation token that follows the lifetime of a Unity object and, optionally, another
        /// token.
        /// </summary>
        /// <remarks>
        /// The owner is checked once per frame on the main thread, so its cancellation, and the callbacks
        /// registered on the token, run there up to a frame after it was destroyed or deactivated. An owner that is
        /// already destroyed cancels the binding before this method returns.
        /// </remarks>
        /// <param name="owner">
        /// The object to follow. A null reference binds to <paramref name="externalToken"/> only.
        /// </param>
        /// <param name="externalToken">A token whose cancellation also cancels the binding.</param>
        /// <param name="cancelOnOwnerInactive">
        /// Also cancel when the owner is inactive; by default only its destruction cancels.
        /// </param>
        /// <returns>The binding. The caller owns it and disposes it when the operation ends.</returns>
        public static LifecycleCancellationBinding Bind(
            UnityEngine.Object owner,
            CancellationToken externalToken = default,
            bool cancelOnOwnerInactive = false)
        {
            var binding = new LifecycleCancellationBinding(
                owner,
                cancelOnOwnerInactive,
                externalToken,
                RemoveBinding);

            if (ReferenceEquals(owner, null))
            {
                return binding;
            }

            // A destroyed owner compares equal to null: it is not "no owner", its lifetime already
            // ended, so the binding is cancelled at once instead of left untracked (#957).
            if (owner == null)
            {
                binding.Cancel(LifecycleCancellationReason.OwnerDestroyed);
                return binding;
            }

            RequestDriverEnsure();

            lock (Gate)
            {
                ActiveBindings.Add(binding);
            }

            return binding;
        }

        internal static void Poll()
        {
            lock (Gate)
            {
                PendingCancellations.Clear();

                for (var i = ActiveBindings.Count - 1; i >= 0; i--)
                {
                    var binding = ActiveBindings[i];
                    if (binding == null || binding.IsDisposed)
                    {
                        ActiveBindings.RemoveAt(i);
                        continue;
                    }

                    if (binding.IsCancellationRequested)
                    {
                        ActiveBindings.RemoveAt(i);
                        continue;
                    }

                    var owner = binding.Owner;
                    if (owner == null)
                    {
                        ActiveBindings.RemoveAt(i);
                        PendingCancellations.Add(new PendingCancellation(
                            binding,
                            LifecycleCancellationReason.OwnerDestroyed));
                        continue;
                    }

                    if (binding.CancelOnOwnerInactive && IsOwnerInactive(owner))
                    {
                        ActiveBindings.RemoveAt(i);
                        PendingCancellations.Add(new PendingCancellation(
                            binding,
                            LifecycleCancellationReason.OwnerInactive));
                    }
                }
            }

            for (var i = 0; i < PendingCancellations.Count; i++)
            {
                var cancellation = PendingCancellations[i];
                cancellation.Binding.Cancel(cancellation.Reason);
            }
        }

        private static void RequestDriverEnsure()
        {
            if (_driver != null)
                return;

            if (MainThreadDispatcher.IsMainThread())
            {
                EnsureDriver();
                return;
            }

            if (Interlocked.CompareExchange(ref _driverEnsureQueued, 1, 0) != 0)
                return;

            // ExecuteAsync reports every dispatch failure through its task (#968); a failed dispatch
            // clears the flag so a later Bind queues the driver creation again.
            var queued = MainThreadDispatcher.ExecuteAsync(EnsureDriverFromQueue);
            if (queued.IsCompleted)
            {
                ClearDriverEnsureOnFailure(queued);
                return;
            }

            _ = queued.ContinueWith(
                ClearDriverEnsureOnFailureAction,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static readonly Action<Task> ClearDriverEnsureOnFailureAction = ClearDriverEnsureOnFailure;

        private static void EnsureDriverFromQueue()
        {
            Interlocked.Exchange(ref _driverEnsureQueued, 0);
            try
            {
                EnsureDriver();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

        private static void ClearDriverEnsureOnFailure(Task queued)
        {
            if (queued.Status == TaskStatus.RanToCompletion)
                return;

            // Observe the fault (not initialized yet, quit, reload, queue full) so it is not unobserved.
            _ = queued.Exception;
            Interlocked.Exchange(ref _driverEnsureQueued, 0);
        }

        private static void EnsureDriver()
        {
            if (_driver != null)
                return;

            var go = new GameObject("[TurboHTTP LifecycleCancellation]");
            // HideInHierarchy, not HideAndDontSave: DontSave objects outlive Play Mode exit in the Editor,
            // so the driver would survive into edit mode and the next session (#963).
            go.hideFlags = HideFlags.HideInHierarchy;
            UnityEngine.Object.DontDestroyOnLoad(go);
            _driver = go.AddComponent<LifecycleCancellationDriver>();
        }

        private static bool IsOwnerInactive(UnityEngine.Object owner)
        {
            if (owner == null)
                return true;

            if (owner is GameObject go)
                return !go.activeInHierarchy;

            if (owner is Behaviour behaviour)
                return behaviour.gameObject == null || !behaviour.gameObject.activeInHierarchy;

            if (owner is Component component)
                return component.gameObject == null || !component.gameObject.activeInHierarchy;

            return false;
        }

        private static void RemoveBinding(LifecycleCancellationBinding binding)
        {
            if (binding == null)
                return;

            lock (Gate)
            {
                for (var i = ActiveBindings.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(ActiveBindings[i], binding))
                    {
                        ActiveBindings.RemoveAt(i);
                        break;
                    }
                }
            }
        }

        private sealed class LifecycleCancellationDriver : MonoBehaviour
        {
            private void Update()
            {
                LifecycleCancellation.Poll();
            }

            private void OnDestroy()
            {
                if (ReferenceEquals(_driver, this))
                {
                    _driver = null;
                }
            }
        }

        private readonly struct PendingCancellation
        {
            public PendingCancellation(
                LifecycleCancellationBinding binding,
                LifecycleCancellationReason reason)
            {
                Binding = binding;
                Reason = reason;
            }

            public LifecycleCancellationBinding Binding { get; }
            public LifecycleCancellationReason Reason { get; }
        }
    }
}
