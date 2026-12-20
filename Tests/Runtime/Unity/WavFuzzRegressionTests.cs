using NUnit.Framework;
using TurboHTTP.Unity.Decoders;
using static TurboHTTP.Tests.UnityModule.PcmFuzzFixtures;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Fixed-seed mutation tests for <see cref="WavPcmDecoder"/> (RIFF WAVE fmt and data chunks), the Unity
    /// mirror of the <c>wav</c> target in Tools~/fuzz/Targets.cs (#1560). The input is the raw file; the oracle
    /// is <see cref="PcmFuzzFixtures.AssertDecoderOracle"/>: the decoder's own InvalidOperationException is the
    /// documented failure, and the decoded sample count stays bounded by the input length.
    /// </summary>
    [TestFixture]
    public class WavFuzzRegressionTests
    {
        private const int Iterations = 3000;
        private const int MaxLength = 1024;

        [Test]
        public void Wav_MutatedFiles_FailOnlyWithTheDecodersOwnBoundsChecks()
        {
            var data = Chunk("data", Pcm16Bytes(bigEndian: false), bigEndian: false);
            byte[] Fmt(int format, int channels, int rate, int bits)
            {
                int blockAlign = channels * (bits / 8);
                return Chunk("fmt ", Concat(Int16(format, false), Int16(channels, false), Int32(rate, false),
                    Int32(rate * blockAlign, false), Int16(blockAlign, false), Int16(bits, false)), bigEndian: false);
            }

            byte[] Wav(params byte[][] chunks) => Container("RIFF", "WAVE", bigEndian: false, chunks);

            var valid = Wav(Fmt(1, 1, 8000, 16), data);
            var seeds = new[]
            {
                valid,
                Wav(Fmt(1, 2, 44100, 16), data),
                Wav(Fmt(1, 1, 8000, 8), Chunk("data", new byte[] { 0, 64, 128, 192, 255 }, bigEndian: false)),
                Wav(Fmt(1, 1, 8000, 24), Chunk("data", new byte[] { 0, 0, 0x80, 0xFF, 0xFF, 0x7F }, bigEndian: false)),
                Wav(Fmt(1, 2, 8000, 32), Chunk("data", new byte[] { 0, 0, 0, 0x80, 0xFF, 0xFF, 0xFF, 0x7F }, bigEndian: false)),
                Wav(Fmt(3, 1, 8000, 32), Chunk("data", new byte[] { 0, 0, 0xC0, 0x7F, 0, 0, 0x80, 0x7F }, bigEndian: false)),
                Wav(Fmt(1, 1, 8000, 16), Chunk("LIST", new byte[] { 1, 2, 3 }, bigEndian: false), data),
                Slice(valid, 0, 30),
                Wav(Fmt(1, 1, 8000, 16), Chunk("data", Pcm16Bytes(false), bigEndian: false, declaredSize: int.MaxValue - 4)),
                Wav(Chunk("LIST", new byte[4], bigEndian: false, declaredSize: int.MaxValue), Fmt(1, 1, 8000, 16), data),
                Wav(Fmt(1, 0, 8000, 16), data),
                Wav(Fmt(2, 1, 8000, 16), data),
                Wav(Fmt(1, 32767, 8000, 32), data),
            };

            AssertAsync.Run(() => SeededMutator.RunAsync("wav", 1560, Iterations, MaxLength, seeds,
                payload => AssertDecoderOracle(new WavPcmDecoder(), payload)));
        }
    }
}
