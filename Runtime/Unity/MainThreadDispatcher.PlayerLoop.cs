using System;
using System.Threading;
using UnityEngine;
using UnityEngine.LowLevel;

namespace TurboHTTP.Unity
{
    public sealed partial class MainThreadDispatcher
    {
        private sealed class PlayerLoopDispatchMarker
        {
        }

        private static void TryInstallPlayerLoop()
        {
            if (Interlocked.CompareExchange(ref _playerLoopInstalled, 1, 0) != 0)
                return;

            try
            {
                var loop = PlayerLoop.GetCurrentPlayerLoop();
                if (ContainsPlayerLoopType(loop, typeof(PlayerLoopDispatchMarker)))
                {
                    Volatile.Write(ref _lastPlayerLoopFrame, Time.frameCount);
                    return;
                }

                var subsystems = loop.subSystemList ?? Array.Empty<PlayerLoopSystem>();
                var updated = new PlayerLoopSystem[subsystems.Length + 1];
                Array.Copy(subsystems, updated, subsystems.Length);

                updated[subsystems.Length] = new PlayerLoopSystem
                {
                    type = typeof(PlayerLoopDispatchMarker),
                    updateDelegate = PlayerLoopDispatch
                };

                loop.subSystemList = updated;
                PlayerLoop.SetPlayerLoop(loop);

                // Counts as a run, so Update gives the new hook a frame before falling back again.
                Volatile.Write(ref _lastPlayerLoopFrame, Time.frameCount);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _playerLoopInstalled, 0);
                Debug.LogWarning(
                    "[TurboHTTP] MainThreadDispatcher failed to install PlayerLoop hook; " +
                    "falling back to MonoBehaviour.Update. Error: " + ex.Message);
            }
        }

        private static void TryUninstallPlayerLoop()
        {
            try
            {
                var loop = PlayerLoop.GetCurrentPlayerLoop();
                if (!ContainsPlayerLoopType(loop, typeof(PlayerLoopDispatchMarker)))
                    return;

                var subsystems = loop.subSystemList;
                if (subsystems == null || subsystems.Length == 0)
                    return;

                var filtered = new System.Collections.Generic.List<PlayerLoopSystem>(subsystems.Length);
                for (var i = 0; i < subsystems.Length; i++)
                {
                    if (subsystems[i].type != typeof(PlayerLoopDispatchMarker))
                        filtered.Add(subsystems[i]);
                }

                loop.subSystemList = filtered.ToArray();
                PlayerLoop.SetPlayerLoop(loop);
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    "[TurboHTTP] Failed to uninstall PlayerLoop hook: " + ex.Message);
            }
        }

        private static bool ContainsPlayerLoopType(PlayerLoopSystem root, Type type)
        {
            if (root.type == type)
                return true;

            var subsystems = root.subSystemList;
            if (subsystems == null || subsystems.Length == 0)
                return false;

            for (var i = 0; i < subsystems.Length; i++)
            {
                if (ContainsPlayerLoopType(subsystems[i], type))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Called from Update once the PlayerLoop hook has not run for more than a frame (#966): a
        /// PlayerLoop.SetPlayerLoop call replaced the loop without the marker, so install it again.
        /// Throttled because PlayerLoop.GetCurrentPlayerLoop() allocates the whole loop tree; Update
        /// drains the queue itself every frame until the hook runs again.
        /// </summary>
        private static void ReinstallPlayerLoopHookIfMissing(int frame)
        {
            if (frame < _nextPlayerLoopCheckFrame)
                return;

            _nextPlayerLoopCheckFrame = frame + PlayerLoopCheckIntervalFrames;

            bool present;
            try
            {
                present = ContainsPlayerLoopType(PlayerLoop.GetCurrentPlayerLoop(), typeof(PlayerLoopDispatchMarker));
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    "[TurboHTTP] MainThreadDispatcher could not inspect the PlayerLoop: " + ex.Message);
                return;
            }

            if (present)
                return;

            // TryInstallPlayerLoop only installs when the flag is 0; on failure it leaves it at 0 and
            // Update stays the dispatch path.
            Interlocked.Exchange(ref _playerLoopInstalled, 0);
            TryInstallPlayerLoop();
        }

        private static void PlayerLoopDispatch()
        {
            Volatile.Write(ref _lastPlayerLoopFrame, Time.frameCount);
            RecoverAfterUnexpectedDestroy();
            DispatchQueuedWorkOncePerFrame();
        }

        /// <summary>
        /// Recreates the dispatcher after an unexpected destroy (#967) without waiting for a main-thread
        /// access (#1356). The destroy leaves the state <see cref="MainThreadDispatcherLifecycleState.Uninitialized"/>
        /// and the queue closed, so worker-thread dispatch would fail until main-thread code touched the
        /// dispatcher; the PlayerLoop hook outlives the object and runs on the main thread every frame, so it
        /// recreates it here. Only in Play Mode, only once the main thread was captured, and never from a
        /// terminal state: application quit, Play Mode exit and domain reload stay final.
        /// </summary>
        private static void RecoverAfterUnexpectedDestroy()
        {
            if (State != MainThreadDispatcherLifecycleState.Uninitialized)
                return;

            if (Volatile.Read(ref _mainThreadManagedId) <= 0)
                return;

            if (!IsMainThread() || !Application.isPlaying)
                return;

            try
            {
                EnsureInstanceReady();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }
    }
}
