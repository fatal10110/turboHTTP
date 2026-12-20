using NUnit.Framework;
using TurboHTTP.Unity.Decoders;
using static TurboHTTP.Tests.UnityModule.PcmFuzzFixtures;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Fixed-seed mutation tests for <see cref="AiffPcmDecoder"/> (Apple AIFF 1.3 COMM and SSND chunks, AIFF-C
    /// 'NONE' and 'sowt'), the Unity mirror of the <c>aiff</c> target in Tools~/fuzz/Targets.cs (#1560). The
    /// input is the raw file; the oracle is <see cref="PcmFuzzFixtures.AssertDecoderOracle"/>: the decoder's own
    /// InvalidOperationException is the documented failure (an inner index, overflow or argument fault from the
    /// 80-bit sample rate or a chunk size is a defect), and the decoded sample count stays bounded by the input.
    /// </summary>
    [TestFixture]
    public class AiffFuzzRegressionTests
    {
        private const int Iterations = 3000;
        private const int MaxLength = 1024;

        [Test]
        public void Aiff_MutatedFiles_FailOnlyWithTheDecodersOwnBoundsChecks()
        {
            // COMM body: channels, frames, sample size, 80-bit extended rate (8000 Hz: exponent 16383 + 12), AIFF-C type.
            byte[] Comm(int channels, int frames, int bits, string type = null)
            {
                var comm = Concat(Int16(channels, true), Int32(frames, true), Int16(bits, true), Int16(16383 + 12, true),
                    new byte[] { 0xFA, 0, 0, 0, 0, 0, 0, 0 });
                return type == null ? comm : Concat(comm, System.Text.Encoding.ASCII.GetBytes(type), new byte[] { 0, 0 });
            }

            byte[] Ssnd(byte[] sound, int dataOffset = 0, int? declaredSize = null) =>
                Chunk("SSND", Concat(Int32(dataOffset, true), Int32(0, true), sound), bigEndian: true, declaredSize: declaredSize);

            byte[] Aiff(string form, params byte[][] chunks) => Container("FORM", form, bigEndian: true, chunks);

            var be16 = Pcm16Bytes(bigEndian: true);
            var sowt = Pcm16Bytes(bigEndian: false);
            var valid = Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16), bigEndian: true), Ssnd(be16));
            var seeds = new[]
            {
                valid,
                Aiff("AIFF", Chunk("COMM", Comm(2, 2, 16), bigEndian: true), Ssnd(be16)),
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 8), bigEndian: true), Ssnd(new byte[] { 0, 0x40, 0x80, 0x7F })),
                Aiff("AIFF", Chunk("COMM", Comm(1, 2, 24), bigEndian: true), Ssnd(new byte[] { 0x80, 0, 0, 0x7F, 0xFF, 0xFF })),
                Aiff("AIFF", Chunk("COMM", Comm(2, 1, 32), bigEndian: true), Ssnd(new byte[] { 0x80, 0, 0, 0, 0x7F, 0xFF, 0xFF, 0xFF })),
                Aiff("AIFC", Chunk("COMM", Comm(1, 4, 16, "NONE"), bigEndian: true), Ssnd(be16)),
                Aiff("AIFC", Chunk("COMM", Comm(1, 4, 16, "sowt"), bigEndian: true), Ssnd(sowt)),
                Aiff("AIFC", Chunk("COMM", Comm(1, 4, 16, "ulaw"), bigEndian: true), Ssnd(be16)),
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16), bigEndian: true), Chunk("ANNO", new byte[] { 0x41, 0x42, 0x43 }, bigEndian: true), Ssnd(be16)),
                Aiff("AIFF", Chunk("COMM", Comm(2, int.MaxValue, 16), bigEndian: true), Ssnd(be16)),
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16), bigEndian: true), Ssnd(be16, dataOffset: int.MaxValue)),
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16), bigEndian: true), Ssnd(be16, declaredSize: int.MaxValue - 4)),
                Aiff("AIFF", Chunk("COMM", Concat(Int16(1, true), Int32(4, true), Int16(16, true), Int16(0x7FFF, true),
                    new byte[] { 0x80, 0, 0, 0, 0, 0, 0, 0 }), bigEndian: true), Ssnd(be16)),
                Slice(valid, 0, 40),
            };

            AssertAsync.Run(() => SeededMutator.RunAsync("aiff", 1560, Iterations, MaxLength, seeds,
                payload => AssertDecoderOracle(new AiffPcmDecoder(), payload)));
        }
    }
}
