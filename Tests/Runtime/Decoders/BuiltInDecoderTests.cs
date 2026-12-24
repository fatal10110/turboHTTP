using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity.Decoders;

namespace TurboHTTP.Tests.Decoders
{
    /// <summary>
    /// #158: every decoder the registry adds by default decodes what its CanDecode accepts. The
    /// StbImageSharp, NVorbis and NLayer placeholders always throw, so they are not added.
    /// </summary>
    [TestFixture]
    public class BuiltInDecoderTests
    {
        [Test]
        public void Defaults_AreWavAndAiffOnly()
        {
            var defaults = Defaults();

            CollectionAssert.AreEqual(
                new[] { typeof(WavPcmDecoder), typeof(AiffPcmDecoder) },
                defaults.AudioDecoders.Select(decoder => decoder.GetType()).ToArray());
            Assert.AreEqual(0, defaults.ImageDecoders.Count, "no built-in managed image decoder exists");
        }

        [TestCase("audio/wav", ".wav", true)]
        [TestCase("audio/x-wav", "", true)]
        [TestCase("audio/aiff", ".aiff", true)]
        [TestCase("audio/x-aiff", "", true)]
        [TestCase(null, ".aif", true)]
        [TestCase("audio/ogg", ".ogg", false)]
        [TestCase("audio/mpeg", ".mp3", false)]
        public async Task AudioDefault_ThatAcceptsAFormat_DecodesIt(string contentType, string extension, bool supported)
        {
            var accepting = Defaults().AudioDecoders.Where(decoder => decoder.CanDecode(contentType, extension)).ToList();

            Assert.AreEqual(supported ? 1 : 0, accepting.Count, "decoders that accept " + contentType + " " + extension);
            foreach (var decoder in accepting)
            {
                var fixture = decoder is WavPcmDecoder ? AudioFixtures.Wav() : AudioFixtures.Aiff();
                var decoded = await decoder.DecodeAsync(fixture, CancellationToken.None);

                AudioFixtures.AssertDecoded(decoded);
            }
        }

        [TestCase("image/png", ".png")]
        [TestCase("image/jpeg", ".jpg")]
        public void NoImageDefault_AcceptsAFormat(string contentType, string extension)
        {
            Assert.IsFalse(
                Defaults().ImageDecoders.Any(decoder => decoder.CanDecode(contentType, extension)),
                "Unity decodes " + contentType + " unless a custom decoder is registered");
        }

        private static DecoderRegistryBuilder Defaults()
        {
            var builder = new DecoderRegistryBuilder();
            DecoderRegistry.AddDefaultDecoders(builder);
            return builder;
        }
    }

    /// <summary>Two mono 16-bit samples, 0.5 and -0.5, at 44.1 kHz.</summary>
    internal static class AudioFixtures
    {
        internal static byte[] Wav()
        {
            var bytes = new List<byte>();
            Ascii(bytes, "RIFF");
            bytes.AddRange(new byte[] { 40, 0, 0, 0 });
            Ascii(bytes, "WAVEfmt ");
            bytes.AddRange(new byte[]
            {
                16, 0, 0, 0,
                1, 0, 1, 0, // PCM, mono
                0x44, 0xAC, 0, 0, // 44100 Hz
                0x88, 0x58, 1, 0, // 88200 bytes per second
                2, 0, 16, 0
            });
            Ascii(bytes, "data");
            bytes.AddRange(new byte[] { 4, 0, 0, 0, 0x00, 0x40, 0x00, 0xC0 });
            return bytes.ToArray();
        }

        internal static byte[] Aiff()
        {
            var bytes = new List<byte>();
            Ascii(bytes, "FORM");
            bytes.AddRange(new byte[] { 0, 0, 0, 50 });
            Ascii(bytes, "AIFFCOMM");
            bytes.AddRange(new byte[]
            {
                0, 0, 0, 18,
                0, 1, 0, 0, 0, 2, 0, 16, // mono, 2 frames, 16-bit
                0x40, 0x0E, 0xAC, 0x44, 0, 0, 0, 0, 0, 0 // 44100 Hz as an 80-bit float
            });
            Ascii(bytes, "SSND");
            bytes.AddRange(new byte[] { 0, 0, 0, 12, 0, 0, 0, 0, 0, 0, 0, 0, 0x40, 0x00, 0xC0, 0x00 });
            return bytes.ToArray();
        }

        internal static void AssertDecoded(DecodedAudio decoded)
        {
            Assert.AreEqual(1, decoded.Channels);
            Assert.AreEqual(44100, decoded.SampleRate);
            CollectionAssert.AreEqual(new[] { 0.5f, -0.5f }, decoded.Samples);
        }

        private static void Ascii(List<byte> bytes, string text) => bytes.AddRange(Encoding.ASCII.GetBytes(text));
    }
}
