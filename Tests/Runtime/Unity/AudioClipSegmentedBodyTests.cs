using System;
using System.Collections;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Core;
using TurboHTTP.Unity;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #954: a clip whose body is held in several segments loads through the temp file with its samples intact.
    /// </summary>
    public class AudioClipSegmentedBodyTests
    {
        private const int SampleCount = 40000;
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
        public IEnumerator SegmentedWav_LoadsThroughTheTempFile()
        {
            Assert.IsNotNull(MainThreadDispatcher.Instance);
            AudioClipHandler.Configure(new AudioClipPipelineOptions
            {
                EnableThreadedDecode = false,
                EnableStreamingForLargeClips = false
            });

            var headers = new HttpHeaders();
            headers.Set("Content-Type", "audio/wav");
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/clip.wav"));

            // An odd segment size cuts 16-bit samples in half.
            var body = SegmentedBody.CutEvery(BuildPcm16Wav(8000), 16 * 1024 - 1);
            Assert.IsFalse(body.IsSingleSegment);
            using (var response = new UHttpResponse(HttpStatusCode.OK, headers, body, null, TimeSpan.Zero, request))
            {
                var task = Task.Run(() => response.AsAudioClipAsync(AudioClipType.WAV, "segmented"));
                yield return new WaitUntil(() => task.IsCompleted);

                Assert.AreEqual(TaskStatus.RanToCompletion, task.Status, task.Exception?.ToString());
                var clip = task.Result;
                try
                {
                    Assert.AreEqual(SampleCount, clip.samples);
                    var samples = new float[SampleCount];
                    Assert.IsTrue(clip.GetData(samples, 0));
                    for (var i = 0; i < SampleCount; i++)
                    {
                        if (Math.Abs(samples[i] - SampleAt(i) / 32768f) > 0.001f)
                            Assert.Fail("sample " + i + " differs: " + samples[i]);
                    }
                }
                finally
                {
                    UnityEngine.Object.Destroy(clip);
                }
            }
        }

        private static short SampleAt(int index)
        {
            return (short)((index % 100) * 300 - 15000);
        }

        private static byte[] BuildPcm16Wav(int sampleRate)
        {
            var dataSize = SampleCount * 2;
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
                for (var i = 0; i < SampleCount; i++)
                    writer.Write(SampleAt(i));
                writer.Flush();
                return stream.ToArray();
            }
        }
    }
}
