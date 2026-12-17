using System;
using System.Collections;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Unity;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// <see cref="Texture2DHandler.GetSpriteAsync"/> creates the sprite inside the texture's decode
    /// scheduler slot, on the control lane: with the user lane full (Reject policy) the download still
    /// completes, and queued texture and sprite finalizations together stay within the scheduler's
    /// MaxConcurrentDecodes (#1422).
    /// The dispatcher drains one item per frame, control lane first, and the test keeps one of its own
    /// no-op control items queued whenever the control lane is empty, so the user lane is never drained
    /// during the test: the filler stays queued and the lane stays full without any timing assumption.
    /// </summary>
    public class SpriteFinalizationLaneTests
    {
        private const int Downloads = 3;
        private const float WaitBoundSeconds = 10f;

        private int _pendingKeepers;

        [UnityTest]
        public IEnumerator GetSpriteAsync_UserLaneFull_CompletesAndFinalizationsStayBounded()
        {
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var png = CreatePngBytes(2, 2);
            var dispatcherDefaults = MainThreadDispatcher.GetSettings();
            var scheduler = TextureDecodeScheduler.Shared;
            var schedulerDefaults = scheduler.GetOptions();
            var tasks = new Task<Sprite>[Downloads];
            var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(request => CreateResponse(request, png)),
                DisposeTransport = true
            });

            MainThreadDispatcher.Configure(new MainThreadDispatcherSettings
            {
                UserQueueCapacity = 1,
                BackpressurePolicy = MainThreadBackpressurePolicy.Reject,
                LowMemoryDropCount = 1,
                MaxItemsPerFrame = 1,
                AllowInlineExecutionOnMainThread = false
            });
            scheduler.Configure(new TextureDecodeSchedulerOptions { MaxConcurrentDecodes = 1, MaxQueuedDecodes = 8 });
            try
            {
                _ = MainThreadDispatcher.ExecuteAsync(() => { });
                Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth, "the user lane is full");

                for (var i = 0; i < Downloads; i++)
                    tasks[i] = client.GetSpriteAsync("https://example.test/sprite" + i + ".png");

                var maxQueuedFinalizations = 0;
                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                while (!AllCompleted(tasks) && Time.realtimeSinceStartup < deadline)
                {
                    var controlDepth = MainThreadDispatcher.GetMetrics().Queue.ControlQueueDepth;
                    var finalizations = controlDepth - Volatile.Read(ref _pendingKeepers);
                    maxQueuedFinalizations = Math.Max(maxQueuedFinalizations, finalizations);

                    Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth,
                        "the user lane stays full while the downloads finalize");

                    if (controlDepth == 0)
                        EnqueueKeeper();

                    yield return null;
                }

                for (var i = 0; i < Downloads; i++)
                {
                    Assert.AreEqual(TaskStatus.RanToCompletion, tasks[i].Status,
                        "download " + i + ": " + tasks[i].Exception);
                    Assert.IsTrue(tasks[i].Result != null, "download " + i + " returned a sprite");
                    Assert.IsTrue(tasks[i].Result.texture != null, "download " + i + " sprite owns its texture");
                }

                Assert.LessOrEqual(maxQueuedFinalizations, 1,
                    "queued texture and sprite finalizations stay within MaxConcurrentDecodes = 1");
            }
            finally
            {
                MainThreadDispatcher.Configure(dispatcherDefaults);
                scheduler.Configure(schedulerDefaults);
                client.Dispose();
                for (var i = 0; i < Downloads; i++)
                {
                    if (tasks[i] == null || tasks[i].Status != TaskStatus.RanToCompletion || tasks[i].Result == null)
                        continue;

                    var sprite = tasks[i].Result;
                    if (sprite.texture != null)
                        UnityEngine.Object.Destroy(sprite.texture);
                    UnityEngine.Object.Destroy(sprite);
                }
            }
        }

        private void EnqueueKeeper()
        {
            Interlocked.Increment(ref _pendingKeepers);
            _ = MainThreadDispatcher.ExecuteFinalizationAsync(
                () => Interlocked.Decrement(ref _pendingKeepers),
                null,
                CancellationToken.None);
        }

        private static bool AllCompleted(Task<Sprite>[] tasks)
        {
            for (var i = 0; i < tasks.Length; i++)
            {
                if (tasks[i] == null || !tasks[i].IsCompleted)
                    return false;
            }

            return true;
        }

        private static UHttpResponse CreateResponse(UHttpRequest request, byte[] body)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "image/png");
            return new UHttpResponse(HttpStatusCode.OK, headers, body, TimeSpan.Zero, request);
        }

        private static byte[] CreatePngBytes(int width, int height)
        {
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            try
            {
                texture.Apply();
                return texture.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }
    }
}
