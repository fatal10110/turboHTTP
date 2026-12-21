using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity.Decoders;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Shared by <see cref="WavFuzzRegressionTests"/> and <see cref="AiffFuzzRegressionTests"/> (#1560): the
    /// documented-exception oracle of the <c>wav</c> and <c>aiff</c> targets in Tools~/fuzz/Targets.cs and small
    /// RIFF/FORM seed builders (the PcmDecoderBoundsTests fixtures are private to that file).
    /// </summary>
    internal static class PcmFuzzFixtures
    {
        public static readonly short[] Pcm16 = { 0, 16384, -16384, 32767 };

        /// <summary>
        /// The only failure is the decoder's outer InvalidOperationException wrapping its own
        /// InvalidOperationException (a bounds check); a decoded result holds a positive channel count and
        /// sample rate, whole frames and no more samples than input bytes, and every sample is finite and within
        /// [-1, 1] (IEEE float WAV normalizes NaN, infinities and out-of-range values, #1615).
        /// </summary>
        public static async Task AssertDecoderOracle(IAudioDecoder decoder, byte[] data)
        {
            DecodedAudio audio;
            try
            {
                audio = await decoder.DecodeAsync(data, CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                Assert.IsNotNull(ex.InnerException, "the parse failure must be kept as the inner exception");
                Assert.AreEqual(typeof(InvalidOperationException), ex.InnerException.GetType(),
                    "a bounds check must reject the payload, not an index or overflow fault: " + ex.InnerException);
                return;
            }

            Assert.GreaterOrEqual(audio.Channels, 1);
            Assert.GreaterOrEqual(audio.SampleRate, 1);
            Assert.LessOrEqual(audio.Samples.Length, data.Length, "more samples than input bytes");
            Assert.AreEqual(0, audio.Samples.Length % audio.Channels, "not whole frames");
            Assert.AreEqual(audio.Samples.Length / audio.Channels, audio.SampleFrames);
            for (var i = 0; i < audio.Samples.Length; i++)
            {
                var sample = audio.Samples[i];
                if (float.IsNaN(sample) || float.IsInfinity(sample) || sample < -1f || sample > 1f)
                    Assert.Fail($"sample {i} is {sample}, outside the finite range [-1, 1]");
            }
        }

        public static byte[] Chunk(string id, byte[] body, bool bigEndian, int? declaredSize = null)
        {
            using (var chunk = new MemoryStream())
            {
                chunk.Write(Encoding.ASCII.GetBytes(id), 0, 4);
                var size = Int32(declaredSize ?? body.Length, bigEndian);
                chunk.Write(size, 0, 4);
                chunk.Write(body, 0, body.Length);
                if ((body.Length & 1) == 1)
                    chunk.WriteByte(0);
                return chunk.ToArray();
            }
        }

        public static byte[] Container(string magic, string formType, bool bigEndian, params byte[][] chunks)
        {
            var body = Concat(new List<byte[]> { Encoding.ASCII.GetBytes(formType) }, chunks);
            return Concat(new List<byte[]> { Encoding.ASCII.GetBytes(magic), Int32(body.Length, bigEndian) }, body);
        }

        public static byte[] Int32(int value, bool bigEndian)
        {
            var bytes = new[] { (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24) };
            if (bigEndian)
                Array.Reverse(bytes);
            return bytes;
        }

        public static byte[] Int16(int value, bool bigEndian)
        {
            var bytes = new[] { (byte)value, (byte)(value >> 8) };
            if (bigEndian)
                Array.Reverse(bytes);
            return bytes;
        }

        public static byte[] Pcm16Bytes(bool bigEndian)
        {
            var parts = new List<byte[]>();
            foreach (var sample in Pcm16)
                parts.Add(Int16(sample, bigEndian));
            return Concat(parts);
        }

        public static byte[] Concat(params byte[][] parts) => Concat(new List<byte[]>(), parts);

        public static byte[] Concat(List<byte[]> head, params byte[][] tail)
        {
            head.AddRange(tail);
            using (var result = new MemoryStream())
            {
                foreach (var part in head)
                    result.Write(part, 0, part.Length);
                return result.ToArray();
            }
        }

        public static byte[] Slice(byte[] data, int offset, int count)
        {
            var result = new byte[count];
            Array.Copy(data, offset, result, 0, count);
            return result;
        }
    }
}
