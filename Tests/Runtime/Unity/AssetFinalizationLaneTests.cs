using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Text;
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
    /// Texture and AudioClip finalization does not ride the droppable user lane: with the user lane
    /// full (Reject policy) a completed download still finalizes, through the control lane, and the
    /// number of queued finalizations stays within the decode scheduler's limit (#994).
    /// The test thread never yields while it waits for a download to reach finalization, so the
    /// dispatcher does not drain and the user lane stays full; waits are bounded so a regression
    /// fails instead of hanging.
    /// </summary>
    public class AssetFinalizationLaneTests
    {
        private const int Downloads = 3;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
        private const float WaitBoundSeconds = 10f;

        [UnityTest]
        public IEnumerator GetTextureAsync_UserLaneFull_CompletesAndFinalizationsStayBounded()
        {
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var png = CreatePngBytes(2, 2);
            var dispatcherDefaults = MainThreadDispatcher.GetSettings();
            var scheduler = TextureDecodeScheduler.Shared;
            var schedulerDefaults = scheduler.GetOptions();
            var tasks = new Task<Texture2D>[Downloads];
            var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(request => CreateResponse(request, png, "image/png")),
                DisposeTransport = true
            });

            MainThreadDispatcher.Configure(QueuedOnly(capacity: 1));
            scheduler.Configure(new TextureDecodeSchedulerOptions { MaxConcurrentDecodes = 1, MaxQueuedDecodes = 8 });
            try
            {
                _ = MainThreadDispatcher.ExecuteAsync(() => { });
                Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth, "the user lane is full");

                for (var i = 0; i < Downloads; i++)
                    tasks[i] = client.GetTextureAsync("https://example.test/image" + i + ".png");

                var maxControl = 0;
                Assert.IsTrue(
                    SpinWait.SpinUntil(
                        () =>
                        {
                            var depth = MainThreadDispatcher.GetMetrics().Queue.ControlQueueDepth;
                            maxControl = Math.Max(maxControl, depth);
                            return AllCompleted(tasks) || depth > 0;
                        },
                        Bound),
                    "a download reached finalization or failed");
                Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth,
                    "the user lane was still full when finalization was enqueued");

                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                while (!AllCompleted(tasks) && Time.realtimeSinceStartup < deadline)
                {
                    maxControl = Math.Max(maxControl, MainThreadDispatcher.GetMetrics().Queue.ControlQueueDepth);
                    yield return null;
                }

                for (var i = 0; i < Downloads; i++)
                {
                    Assert.AreEqual(TaskStatus.RanToCompletion, tasks[i].Status,
                        "download " + i + ": " + tasks[i].Exception);
                    Assert.IsNotNull(tasks[i].Result);
                }

                Assert.LessOrEqual(maxControl, 1, "queued finalizations stay within MaxConcurrentDecodes = 1");
            }
            finally
            {
                MainThreadDispatcher.Configure(dispatcherDefaults);
                scheduler.Configure(schedulerDefaults);
                client.Dispose();
                for (var i = 0; i < Downloads; i++)
                {
                    if (tasks[i] != null && tasks[i].Status == TaskStatus.RanToCompletion && tasks[i].Result != null)
                        UnityEngine.Object.Destroy(tasks[i].Result);
                }
            }
        }

        [UnityTest]
        public IEnumerator AsAudioClipAsync_ManagedDecodeWithUserLaneFull_FinalizesWithoutTempFileFallback()
        {
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var dispatcherDefaults = MainThreadDispatcher.GetSettings();
            var audioDefaults = AudioClipHandler.GetOptions();
            var audioOptions = audioDefaults.Clone();
            audioOptions.EnableThreadedDecode = true;
            audioOptions.ThreadedDecodeMinBytes = 1;

            var response = CreateResponse(
                new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/clip.wav")),
                BuildPcm16Wav(sampleRate: 8000, samples: 64),
                "audio/wav");
            Task<AudioClip> task = null;

            AudioClipHandler.Configure(audioOptions);
            MainThreadDispatcher.Configure(QueuedOnly(capacity: 1));
            try
            {
                _ = MainThreadDispatcher.ExecuteAsync(() => { });
                Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth, "the user lane is full");
                var tempFilesBefore = AudioClipHandler.GetTempFileMetrics().Created;

                task = response.AsAudioClipAsync(AudioClipType.WAV, "clip");

                Assert.IsTrue(
                    SpinWait.SpinUntil(
                        () => task.IsCompleted || MainThreadDispatcher.GetMetrics().Queue.ControlQueueDepth > 0,
                        Bound),
                    "the managed decode reached finalization or failed");
                Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth,
                    "the user lane was still full when finalization was enqueued");

                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                while (!task.IsCompleted && Time.realtimeSinceStartup < deadline)
                    yield return null;

                Assert.AreEqual(TaskStatus.RanToCompletion, task.Status, "clip: " + task.Exception);
                Assert.IsNotNull(task.Result);
                Assert.AreEqual(tempFilesBefore, AudioClipHandler.GetTempFileMetrics().Created,
                    "the managed clip finalized without falling back to the temp-file decode");
            }
            finally
            {
                MainThreadDispatcher.Configure(dispatcherDefaults);
                AudioClipHandler.Configure(audioDefaults);
                response.Dispose();
                if (task != null && task.Status == TaskStatus.RanToCompletion && task.Result != null)
                    UnityEngine.Object.Destroy(task.Result);
            }
        }

        private static bool AllCompleted(Task<Texture2D>[] tasks)
        {
            for (var i = 0; i < tasks.Length; i++)
            {
                if (tasks[i] == null || !tasks[i].IsCompleted)
                    return false;
            }

            return true;
        }

        private static MainThreadDispatcherSettings QueuedOnly(int capacity)
        {
            return new MainThreadDispatcherSettings
            {
                UserQueueCapacity = capacity,
                BackpressurePolicy = MainThreadBackpressurePolicy.Reject,
                LowMemoryDropCount = capacity,
                AllowInlineExecutionOnMainThread = false
            };
        }

        private static UHttpResponse CreateResponse(UHttpRequest request, byte[] body, string contentType)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", contentType);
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

        private static byte[] BuildPcm16Wav(int sampleRate, int samples)
        {
            const short channels = 1;
            const short bytesPerSample = 2;
            var dataSize = samples * bytesPerSample;
            var buffer = new byte[44 + dataSize];

            WriteAscii(buffer, 0, "RIFF");
            WriteInt32Le(buffer, 4, 36 + dataSize);
            WriteAscii(buffer, 8, "WAVE");
            WriteAscii(buffer, 12, "fmt ");
            WriteInt32Le(buffer, 16, 16);
            WriteInt16Le(buffer, 20, 1);
            WriteInt16Le(buffer, 22, channels);
            WriteInt32Le(buffer, 24, sampleRate);
            WriteInt32Le(buffer, 28, sampleRate * channels * bytesPerSample);
            WriteInt16Le(buffer, 32, channels * bytesPerSample);
            WriteInt16Le(buffer, 34, 16);
            WriteAscii(buffer, 36, "data");
            WriteInt32Le(buffer, 40, dataSize);
            return buffer;
        }

        private static void WriteAscii(byte[] buffer, int offset, string text)
        {
            Encoding.ASCII.GetBytes(text, 0, text.Length, buffer, offset);
        }

        private static void WriteInt16Le(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
        }

        private static void WriteInt32Le(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }
    }
}
