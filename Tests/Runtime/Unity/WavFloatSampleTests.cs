using System;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Unity.Decoders;
using static TurboHTTP.Tests.UnityModule.PcmFuzzFixtures;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// 32-bit IEEE float WAV samples are normalized to [-1, 1] (#1615): NaN and infinities decode as
    /// 0, finite values beyond full scale are clamped, and in-range values are kept exactly.
    /// </summary>
    [TestFixture]
    public class WavFloatSampleTests
    {
        [Test]
        public void WavPcmDecoder_Float32NanAndInfinity_DecodeAsSilence()
        {
            // Tools~/fuzz/corpus/wav/seed-float32-nan: a NaN (0x7FC00000) and +Infinity (0x7F800000).
            var audio = Decode(FloatWav(new byte[] { 0, 0, 0xC0, 0x7F, 0, 0, 0x80, 0x7F }));

            CollectionAssert.AreEqual(new[] { 0f, 0f }, audio.Samples);
        }

        [Test]
        public void WavPcmDecoder_Float32NegativeInfinity_DecodesAsSilence()
        {
            var audio = Decode(FloatWav(FloatBytes(float.NegativeInfinity, float.NaN)));

            CollectionAssert.AreEqual(new[] { 0f, 0f }, audio.Samples);
        }

        [Test]
        public void WavPcmDecoder_Float32OutOfRange_IsClampedToFullScale()
        {
            var audio = Decode(FloatWav(FloatBytes(1.5f, -2f, float.MaxValue, -float.MaxValue)));

            CollectionAssert.AreEqual(new[] { 1f, -1f, 1f, -1f }, audio.Samples);
        }

        [Test]
        public void WavPcmDecoder_Float32InRange_IsKeptExactly()
        {
            var expected = new[] { 0f, 0.25f, -0.5f, 1f, -1f, float.Epsilon };
            var audio = Decode(FloatWav(FloatBytes(expected)));

            CollectionAssert.AreEqual(expected, audio.Samples);
        }

        private static DecodedAudio Decode(byte[] wav)
        {
            DecodedAudio audio = null;
            AssertAsync.Run(async () =>
                audio = await new WavPcmDecoder().DecodeAsync(wav, CancellationToken.None).ConfigureAwait(false));
            foreach (var sample in audio.Samples)
            {
                Assert.IsFalse(float.IsNaN(sample) || float.IsInfinity(sample), "non-finite sample " + sample);
                Assert.That(sample, Is.InRange(-1f, 1f));
            }

            return audio;
        }

        private static byte[] FloatWav(byte[] data)
        {
            const int Channels = 1;
            const int Rate = 8000;
            const int Bits = 32;
            const int BlockAlign = Channels * (Bits / 8);
            var fmt = Chunk("fmt ", Concat(Int16(3, false), Int16(Channels, false), Int32(Rate, false),
                Int32(Rate * BlockAlign, false), Int16(BlockAlign, false), Int16(Bits, false)), bigEndian: false);
            return Container("RIFF", "WAVE", bigEndian: false, fmt, Chunk("data", data, bigEndian: false));
        }

        private static byte[] FloatBytes(params float[] values)
        {
            var bytes = new byte[values.Length * 4];
            for (var i = 0; i < values.Length; i++)
            {
                var raw = BitConverter.GetBytes(values[i]);
                if (!BitConverter.IsLittleEndian)
                    Array.Reverse(raw);
                Buffer.BlockCopy(raw, 0, bytes, i * 4, 4);
            }

            return bytes;
        }
    }
}
