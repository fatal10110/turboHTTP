using System;
using System.Collections;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Unity;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// A streamed AudioClip keeps its temp file while it lives and the file is removed once the clip
    /// is destroyed; an in-memory clip releases its file as soon as it is loaded (#96).
    /// </summary>
    public class StreamedAudioTempFileTests
    {
        private AudioClipPipelineOptions _original;

        [SetUp]
        public void SetUp()
        {
            _original = AudioClipHandler.GetOptions();
        }

        [TearDown]
        public void TearDown()
        {
            AudioClipHandler.Configure(_original);
        }

        [UnityTest]
        public IEnumerator StreamedClip_KeepsItsTempFileUntilDestroyed()
        {
            Assert.IsNotNull(MainThreadDispatcher.Instance);
            AudioClipHandler.Configure(new AudioClipPipelineOptions
            {
                EnableThreadedDecode = false,
                EnableStreamingForLargeClips = true,
                StreamingThresholdBytes = 1
            });

            // Two seconds of PCM: larger than one streaming decode buffer.
            var response = CreateResponse(BuildPcm16Wav(sampleRate: 22050, sampleCount: 44100));
            var task = Task.Run(() => response.AsAudioClipAsync(AudioClipType.WAV, "streamed-" + Guid.NewGuid().ToString("N")));
            yield return new WaitUntil(() => task.IsCompleted);

            Assert.AreEqual(TaskStatus.RanToCompletion, task.Status, task.Exception?.ToString());
            var clip = task.Result;
            Assert.IsTrue(StreamedAudioTempFiles.TryGetTrackedPath(clip, out var path), "the clip owns its file");
            Assert.AreEqual(44100, clip.samples);

            for (var i = 0; i < 3; i++)
                yield return null;
            StreamedAudioTempFiles.SweepNow();
            Assert.IsTrue(File.Exists(path), "the file outlives loading while the clip is alive");

            UnityEngine.Object.Destroy(clip);
            yield return null;
            StreamedAudioTempFiles.SweepNow();
            Assert.IsFalse(StreamedAudioTempFiles.TryGetTrackedPath(clip, out _));

            var deadline = Time.realtimeSinceStartup + 10f;
            yield return new WaitUntil(() => !File.Exists(path) || Time.realtimeSinceStartup > deadline);
            Assert.IsFalse(File.Exists(path), "the file is deleted after the clip is destroyed");
        }

        [UnityTest]
        public IEnumerator StreamedClip_PlaysToTheEnd_WhileItsFileIsKept()
        {
            Assert.IsNotNull(MainThreadDispatcher.Instance);
            if (AudioSettings.outputSampleRate <= 0)
                TestRequirements.IgnoreEnvironment("no audio output in this player");

            // Without a running audio clock neither the playback nor its duration can be observed.
            var clock = AudioSettings.dspTime;
            var clockBound = Time.realtimeSinceStartup + 5f;
            yield return new WaitUntil(
                () => AudioSettings.dspTime > clock || Time.realtimeSinceStartup > clockBound);
            if (AudioSettings.dspTime <= clock)
                TestRequirements.IgnoreEnvironment("the audio clock does not run");

            AudioClipHandler.Configure(new AudioClipPipelineOptions
            {
                EnableThreadedDecode = false,
                EnableStreamingForLargeClips = true,
                StreamingThresholdBytes = 1
            });

            var response = CreateResponse(BuildPcm16Wav(sampleRate: 22050, sampleCount: 44100));
            var task = Task.Run(() => response.AsAudioClipAsync(AudioClipType.WAV, "streamed-play"));
            yield return new WaitUntil(() => task.IsCompleted);
            Assert.AreEqual(TaskStatus.RanToCompletion, task.Status, task.Exception?.ToString());
            var clip = task.Result;
            Assert.IsTrue(StreamedAudioTempFiles.TryGetTrackedPath(clip, out var path));

            var host = new GameObject("streamed-audio-test");
            var source = host.AddComponent<AudioSource>();
            source.volume = 0f;
            source.clip = clip;
            var started = AudioSettings.dspTime;
            source.Play();

            var maxPosition = 0;
            var maxPositionAt = started;
            var stopped = false;
            var secondsAfterMaxPosition = 0d;
            var deadline = Time.realtimeSinceStartup + 30f;
            yield return new WaitUntil(() =>
            {
                if (source.isPlaying)
                {
                    RecordSample(source.timeSamples, AudioSettings.dspTime, ref maxPosition, ref maxPositionAt);
                    return Time.realtimeSinceStartup > deadline;
                }

                stopped = true;
                secondsAfterMaxPosition = AudioSettings.dspTime - maxPositionAt;
                return true;
            });

            var fileKept = File.Exists(path);
            var sampledSeconds = (double)maxPosition / clip.frequency;
            UnityEngine.Object.Destroy(host);
            UnityEngine.Object.Destroy(clip);

            if (!stopped && maxPosition == 0)
                TestRequirements.IgnoreEnvironment("the audio device did not advance");
            Assert.IsTrue(
                PlayedToTheEnd(stopped, sampledSeconds, secondsAfterMaxPosition, clipSeconds: 2),
                $"the clip played to the end: stopped {stopped}, last sampled position {maxPosition} " +
                $"({sampledSeconds:F3} s), stop seen {secondsAfterMaxPosition:F3} s of audio clock later");
            Assert.IsTrue(fileKept, "the file was kept while the clip played");
        }

        [Test]
        public void EndCheck_PassesAfterASlowFrame_AndFailsAnEarlyStop()
        {
            Assert.IsTrue(PlayedToTheEnd(true, 1.98, 0.04, 2), "stopped after the whole clip");
            Assert.IsTrue(PlayedToTheEnd(true, 1.5, 2.0, 2), "a slow frame only delays the frame that finds it stopped");
            Assert.IsTrue(PlayedToTheEnd(true, 0, 2.5, 2), "a slow first frame left no position sample");
            Assert.IsFalse(PlayedToTheEnd(true, 1.48, 0.02, 2), "stopped early");
            Assert.IsFalse(
                PlayedToTheEnd(true, 28000d / 22050, 0.02, 2),
                "stalled or started late, then stopped early: 1.87 s of audio clock since Play() is not the clip");
            Assert.IsFalse(PlayedToTheEnd(true, 0, 0.02, 2), "never played");
            Assert.IsFalse(PlayedToTheEnd(false, 1.98, 28, 2), "still playing at the deadline");

            var position = 0;
            var positionAt = 0d;
            RecordSample(28000, 1.3, ref position, ref positionAt);
            RecordSample(28000, 1.9, ref position, ref positionAt);
            RecordSample(0, 1.95, ref position, ref positionAt);
            Assert.AreEqual(28000, position, "the furthest position is kept");
            Assert.AreEqual(1.9, positionAt, "a frozen position counts from the last frame that saw it");
        }

        // A frame that sees the furthest position again moves its time on, so a freeze is not counted as playback.
        private static void RecordSample(int position, double now, ref int maxPosition, ref double maxPositionAt)
        {
            if (position < maxPosition)
                return;

            maxPosition = position;
            maxPositionAt = now;
        }

        // The last position sampled alone cannot judge the end: one slow frame near the end leaves no sample there
        // (#1942). The audio clock from that sample to the first frame that finds the source stopped is added to it.
        // A slow frame only lengthens that time. Time before the sample does not count, so a stall or a late start
        // does not hide a source that then stops early.
        private static bool PlayedToTheEnd(
            bool stopped, double sampledSeconds, double secondsAfterSample, double clipSeconds)
        {
            return stopped && sampledSeconds + secondsAfterSample >= clipSeconds * 0.9;
        }

        [UnityTest]
        public IEnumerator InMemoryClip_ReleasesItsTempFileAfterLoading()
        {
            Assert.IsNotNull(MainThreadDispatcher.Instance);
            AudioClipHandler.Configure(new AudioClipPipelineOptions
            {
                EnableThreadedDecode = false,
                EnableStreamingForLargeClips = false
            });

            var activeBefore = AudioClipHandler.GetTempFileMetrics().ActiveFiles;
            var response = CreateResponse(BuildPcm16Wav(sampleRate: 8000, sampleCount: 800));
            var task = Task.Run(() => response.AsAudioClipAsync(AudioClipType.WAV, "in-memory"));
            yield return new WaitUntil(() => task.IsCompleted);

            Assert.AreEqual(TaskStatus.RanToCompletion, task.Status, task.Exception?.ToString());
            var clip = task.Result;
            Assert.IsFalse(StreamedAudioTempFiles.TryGetTrackedPath(clip, out _));
            Assert.AreEqual(activeBefore, AudioClipHandler.GetTempFileMetrics().ActiveFiles);
            UnityEngine.Object.Destroy(clip);
        }

        private static UHttpResponse CreateResponse(byte[] body)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "audio/wav");
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/clip.wav"));
            return new UHttpResponse(HttpStatusCode.OK, headers, body, TimeSpan.Zero, request);
        }

        private static byte[] BuildPcm16Wav(int sampleRate, int sampleCount)
        {
            var dataSize = sampleCount * 2;
            using (var stream = new MemoryStream(44 + dataSize))
            using (var writer = new BinaryWriter(stream, Encoding.ASCII))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + dataSize);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(sampleRate);
                writer.Write(sampleRate * 2);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(dataSize);
                for (var i = 0; i < sampleCount; i++)
                    writer.Write((short)((i % 100) * 300 - 15000));
                writer.Flush();
                return stream.ToArray();
            }
        }
    }
}
