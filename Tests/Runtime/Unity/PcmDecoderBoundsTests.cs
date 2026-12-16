using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using TurboHTTP.Unity.Decoders;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Bounds and format tests for the managed PCM decoders (#899) and AIFF-C compression types (#958).
    /// Both decoders parse network bytes (registered by default in <see cref="DecoderRegistry"/>) and wrap
    /// every parse failure in an outer <see cref="InvalidOperationException"/>, so each malformed case asserts
    /// the inner exception: it must be the decoder's own <see cref="InvalidOperationException"/> with its
    /// message, not an index, slice or overflow fault that only the catch-all turned into an error.
    /// </summary>
    public class PcmDecoderBoundsTests
    {
        private static readonly short[] Pcm16 = { 0, 16384, -16384, 32767 };
        private static readonly float[] Pcm16Expected = { 0f, 0.5f, -0.5f, 32767f / 32768f };

        // ── WAV ────────────────────────────────────────────────────────────────

        private static IEnumerable<TestCaseData> MalformedWavCases()
        {
            yield return Case("Wav_TruncatedHeader", Truncate(ValidWav(), 30), "too small");
            yield return Case("Wav_RiffMissing", Patch(ValidWav(), 0, "RIFX"), "RIFF/WAVE missing");
            yield return Case("Wav_DataChunkPastEof",
                Wav(Fmt(1, 1, 8000, 16), Chunk("data", Pcm16Le(Pcm16), declaredSize: 8 + 100)),
                "extends beyond payload length");
            yield return Case("Wav_DataChunkSizeNearIntMax",
                Wav(Fmt(1, 1, 8000, 16), Chunk("data", Pcm16Le(Pcm16), declaredSize: int.MaxValue - 4)),
                "extends beyond payload length");
            yield return Case("Wav_UnknownChunkSizeIntMax",
                Wav(Chunk("LIST", new byte[4], declaredSize: int.MaxValue), Fmt(1, 1, 8000, 16), Data(Pcm16Le(Pcm16))),
                "extends beyond payload length");
            yield return Case("Wav_ChunkSizeHighBitSet",
                Wav(Fmt(1, 1, 8000, 16), Chunk("data", Pcm16Le(Pcm16), declaredSize: unchecked((int)0xFFFFFFF0))),
                "chunk size is invalid");
            yield return Case("Wav_FmtChunkTooSmall",
                Wav(Chunk("fmt ", new byte[14]), Data(Pcm16Le(Pcm16)), Chunk("pad ", new byte[8])),
                "fmt chunk is too small");
            yield return Case("Wav_DataChunkMissing",
                Wav(Fmt(1, 1, 8000, 16), Chunk("LIST", new byte[16])),
                "missing fmt or data chunk");
            yield return Case("Wav_ZeroChannels", Wav(Fmt(1, 0, 8000, 16), Data(Pcm16Le(Pcm16))), "channels must be > 0");
            yield return Case("Wav_NegativeChannels", Wav(Fmt(1, -1, 8000, 16), Data(Pcm16Le(Pcm16))), "channels must be > 0");
            yield return Case("Wav_ZeroSampleRate", Wav(Fmt(1, 1, 0, 16), Data(Pcm16Le(Pcm16))), "sampleRate must be > 0");
            yield return Case("Wav_UnsupportedBits", Wav(Fmt(1, 1, 8000, 12), Data(Pcm16Le(Pcm16))), "bitsPerSample is unsupported");
            yield return Case("Wav_UnsupportedFormat", Wav(Fmt(2, 1, 8000, 16), Data(Pcm16Le(Pcm16))), "audio format is unsupported");
            yield return Case("Wav_Float16Bits", Wav(Fmt(3, 1, 8000, 16), Data(new byte[0])), "only 32-bit samples");
        }

        [TestCaseSource(nameof(MalformedWavCases))]
        public void WavPcmDecoder_MalformedPayload_ThrowsDefinedError(byte[] payload, string expectedMessage)
        {
            AssertDefinedError(new WavPcmDecoder(), payload, expectedMessage, "WAV decode failed at parse stage.");
        }

        [Test]
        public void WavPcmDecoder_Pcm16_DecodesSamples()
        {
            var decoded = Decode(new WavPcmDecoder(), ValidWav());

            Assert.That(decoded.Channels, Is.EqualTo(1));
            Assert.That(decoded.SampleRate, Is.EqualTo(8000));
            Assert.That(decoded.Samples, Is.EqualTo(Pcm16Expected));
        }

        [Test]
        public void WavPcmDecoder_OddSizedChunkWithPadByte_IsSkipped()
        {
            // An odd chunk is followed by one pad byte (RIFF word alignment); the next chunk starts after it.
            var wav = Wav(Fmt(1, 1, 8000, 16), Chunk("LIST", new byte[] { 1, 2, 3 }), Data(Pcm16Le(Pcm16)));

            var decoded = Decode(new WavPcmDecoder(), wav);

            Assert.That(decoded.Samples, Is.EqualTo(Pcm16Expected));
        }

        [Test]
        public void WavPcmDecoder_OddDataSize_DecodesWholeFramesOnly()
        {
            var data = new byte[9];
            Array.Copy(Pcm16Le(Pcm16), data, 8);
            data[8] = 0x7F;

            var decoded = Decode(new WavPcmDecoder(), Wav(Fmt(1, 1, 8000, 16), Data(data), Chunk("LIST", new byte[4])));

            Assert.That(decoded.Samples, Is.EqualTo(Pcm16Expected));
        }

        // ── AIFF / AIFF-C ──────────────────────────────────────────────────────

        private static IEnumerable<TestCaseData> MalformedAiffCases()
        {
            yield return Case("Aiff_TruncatedHeader", Truncate(ValidAiff(), 40), "too small");
            yield return Case("Aiff_FormMissing", Patch(ValidAiff(), 0, "RIFF"), "FORM missing");
            yield return Case("Aiff_FormTypeUnsupported", Patch(ValidAiff(), 8, "WAVE"), "FORM type is unsupported");
            yield return Case("Aiff_CommChunkPastEof",
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16, 8000), declaredSize: 4096), Ssnd(Pcm16Be(Pcm16))),
                "extends beyond payload length");
            yield return Case("Aiff_SsndChunkSizeNearIntMax",
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16, 8000)), Chunk("SSND", SsndBody(Pcm16Be(Pcm16)), declaredSize: int.MaxValue - 4)),
                "extends beyond payload length");
            yield return Case("Aiff_UnknownChunkSizeIntMax",
                Aiff("AIFF", Chunk("ANNO", new byte[4], declaredSize: int.MaxValue), Chunk("COMM", Comm(1, 4, 16, 8000)), Ssnd(Pcm16Be(Pcm16))),
                "extends beyond payload length");
            yield return Case("Aiff_ChunkSizeHighBitSet",
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16, 8000)), Chunk("SSND", SsndBody(Pcm16Be(Pcm16)), declaredSize: unchecked((int)0xFFFFFFF0))),
                "chunk size is invalid");
            yield return Case("Aiff_CommTooSmall",
                Aiff("AIFF", Chunk("COMM", new byte[16]), Ssnd(Pcm16Be(Pcm16)), Chunk("ANNO", new byte[8])),
                "COMM chunk is too small");
            yield return Case("Aiff_ZeroChannels",
                Aiff("AIFF", Chunk("COMM", Comm(0, 4, 16, 8000)), Ssnd(Pcm16Be(Pcm16))), "COMM values are invalid");
            yield return Case("Aiff_SampleFramesHighBitSet",
                Aiff("AIFF", Chunk("COMM", Comm(1, unchecked((int)0x80000000), 16, 8000)), Ssnd(Pcm16Be(Pcm16))),
                "COMM values are invalid");
            yield return Case("Aiff_UnsupportedSampleSize",
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 12, 8000)), Ssnd(Pcm16Be(Pcm16))), "sample size is unsupported");
            yield return Case("Aiff_SampleRateInfinite",
                Aiff("AIFF", Chunk("COMM", CommRaw(1, 4, 16, 0x7FFF, 0x8000000000000000UL)), Ssnd(Pcm16Be(Pcm16))),
                "sample rate is invalid");
            yield return Case("Aiff_SampleRateAboveIntMax",
                Aiff("AIFF", Chunk("COMM", CommRaw(1, 4, 16, 16383 + 40, 0x8000000000000000UL)), Ssnd(Pcm16Be(Pcm16))),
                "sample rate is invalid");
            yield return Case("Aiff_SsndTooSmall",
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16, 8000)), Chunk("SSND", new byte[4]), Chunk("ANNO", new byte[12])),
                "SSND chunk is too small");
            yield return Case("Aiff_SsndOffsetPastChunk",
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16, 8000)), Chunk("SSND", SsndBody(Pcm16Be(Pcm16), dataOffset: int.MaxValue))),
                "SSND payload is invalid");
            yield return Case("Aiff_SsndMissing",
                Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16, 8000)), Chunk("ANNO", new byte[16])), "SSND chunk was not found");
            yield return Case("Aiff_CommMissing",
                Aiff("AIFF", Chunk("ANNO", new byte[26]), Ssnd(Pcm16Be(Pcm16))), "COMM chunk was not found");

            // #958: AIFF-C must carry compressionType, and only NONE/sowt are decoded.
            yield return Case("Aifc_CommWithoutCompressionType",
                Aiff("AIFC", Chunk("COMM", Comm(1, 4, 16, 8000)), Ssnd(Pcm16Be(Pcm16)), Chunk("ANNO", new byte[8])),
                "COMM chunk is too small");
            foreach (var type in new[] { "fl32", "fl64", "ulaw", "alaw", "ima4", "twos", "raw ", "none", "SOWT" })
            {
                yield return Case("Aifc_Unsupported_" + type.Trim(),
                    Aiff("AIFC", Chunk("COMM", Comm(1, 4, 16, 8000, type)), Ssnd(Pcm16Be(Pcm16))),
                    "compression type is unsupported");
            }
        }

        [TestCaseSource(nameof(MalformedAiffCases))]
        public void AiffPcmDecoder_MalformedPayload_ThrowsDefinedError(byte[] payload, string expectedMessage)
        {
            AssertDefinedError(new AiffPcmDecoder(), payload, expectedMessage, "AIFF decode failed at parse stage.");
        }

        [Test]
        public void AiffPcmDecoder_PlainAiffPcm16_DecodesBigEndianSamples()
        {
            var decoded = Decode(new AiffPcmDecoder(), ValidAiff());

            Assert.That(decoded.Channels, Is.EqualTo(1));
            Assert.That(decoded.SampleRate, Is.EqualTo(8000));
            Assert.That(decoded.Samples, Is.EqualTo(Pcm16Expected));
        }

        [Test]
        public void AiffPcmDecoder_AifcNone_DecodesBigEndianSamples()
        {
            // Real AIFF-C files follow compressionType with a pstring compressionName; COMM is then odd-padded.
            var aifc = Aiff("AIFC", Chunk("FVER", new byte[] { 0xA2, 0x80, 0x51, 0x40 }),
                Chunk("COMM", Comm(1, 4, 16, 8000, "NONE", "not compressed")), Ssnd(Pcm16Be(Pcm16)));

            var decoded = Decode(new AiffPcmDecoder(), aifc);

            Assert.That(decoded.SampleRate, Is.EqualTo(8000));
            Assert.That(decoded.Samples, Is.EqualTo(Pcm16Expected));
        }

        [TestCase(16)]
        [TestCase(24)]
        [TestCase(32)]
        public void AiffPcmDecoder_AifcSowt_DecodesLittleEndianSamples(int bits)
        {
            var bytesPerSample = bits / 8;
            var data = new byte[Pcm16.Length * bytesPerSample];
            for (var i = 0; i < Pcm16.Length; i++)
            {
                // The 16-bit value in the top bytes, little-endian: identical float for every depth.
                var value = Pcm16[i] << (bits - 16);
                for (var b = 0; b < bytesPerSample; b++)
                    data[i * bytesPerSample + b] = (byte)(value >> (8 * b));
            }

            var aifc = Aiff("AIFC", Chunk("COMM", Comm(2, 2, (short)bits, 44100, "sowt", "")), Ssnd(data));

            var decoded = Decode(new AiffPcmDecoder(), aifc);

            Assert.That(decoded.Channels, Is.EqualTo(2));
            Assert.That(decoded.SampleRate, Is.EqualTo(44100));
            Assert.That(decoded.Samples, Is.EqualTo(Pcm16Expected));
        }

        [Test]
        public void AiffPcmDecoder_OddSizedChunkWithPadByte_IsSkipped()
        {
            var aiff = Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16, 8000)), Chunk("ANNO", new byte[] { 0x41, 0x42, 0x43 }),
                Ssnd(Pcm16Be(Pcm16)));

            var decoded = Decode(new AiffPcmDecoder(), aiff);

            Assert.That(decoded.Samples, Is.EqualTo(Pcm16Expected));
        }

        [Test]
        public void AiffPcmDecoder_OddSoundDataSize_DecodesWholeFramesOnly()
        {
            var data = new byte[9];
            Array.Copy(Pcm16Be(Pcm16), data, 8);
            data[8] = 0x7F;

            var aiff = Aiff("AIFF", Chunk("COMM", Comm(1, 0, 16, 8000)), Ssnd(data), Chunk("ANNO", new byte[4]));

            var decoded = Decode(new AiffPcmDecoder(), aiff);

            Assert.That(decoded.Samples, Is.EqualTo(Pcm16Expected));
        }

        // A tiny file claiming a huge positive numSampleFrames must size the buffer from the SSND bytes
        // actually present, never from the header (no int overflow, no multi-gigabyte allocation).
        [TestCase((short)1, int.MaxValue)]
        [TestCase((short)2, int.MaxValue)]
        [TestCase((short)2, int.MaxValue / 2 + 1)]
        public void AiffPcmDecoder_HugeDeclaredSampleFrames_ClampsToAvailableData(short channels, int declaredFrames)
        {
            var aiff = Aiff("AIFF", Chunk("COMM", Comm(channels, declaredFrames, 16, 8000)), Ssnd(Pcm16Be(Pcm16)));

            var decoded = Decode(new AiffPcmDecoder(), aiff);

            Assert.That(decoded.Channels, Is.EqualTo(channels));
            Assert.That(decoded.Samples, Is.EqualTo(Pcm16Expected));
        }

        [Test]
        public void AiffPcmDecoder_DeclaredSampleFramesBelowAvailable_DecodesDeclaredFramesOnly()
        {
            var aiff = Aiff("AIFF", Chunk("COMM", Comm(1, 2, 16, 8000)), Ssnd(Pcm16Be(Pcm16)));

            var decoded = Decode(new AiffPcmDecoder(), aiff);

            Assert.That(decoded.Samples, Is.EqualTo(new[] { Pcm16Expected[0], Pcm16Expected[1] }));
        }

        // ── Assertions ─────────────────────────────────────────────────────────

        private static void AssertDefinedError(IAudioDecoder decoder, byte[] payload, string expectedMessage, string outerMessage)
        {
            var ex = AssertAsync.ThrowsAsync<InvalidOperationException, DecodedAudio>(
                () => decoder.DecodeAsync(payload, default));

            Assert.That(ex.Message, Is.EqualTo(outerMessage));
            Assert.That(ex.InnerException, Is.Not.Null, "the parse failure must be kept as the inner exception");
            Assert.That(ex.InnerException.GetType(), Is.EqualTo(typeof(InvalidOperationException)),
                "a bounds check must reject the payload, not an index or slice fault: " + ex.InnerException);
            StringAssert.Contains(expectedMessage, ex.InnerException.Message);
        }

        private static DecodedAudio Decode(IAudioDecoder decoder, byte[] payload)
        {
            DecodedAudio decoded = null;
            AssertAsync.Run(async () => decoded = await decoder.DecodeAsync(payload, default).ConfigureAwait(false));
            return decoded;
        }

        private static TestCaseData Case(string name, byte[] payload, string expectedMessage)
        {
            return new TestCaseData(payload, expectedMessage).SetName(name);
        }

        // ── Fixture builders ───────────────────────────────────────────────────

        private sealed class RawChunk
        {
            public string Id;
            public byte[] Body;
            public int? DeclaredSize;
        }

        private static RawChunk Chunk(string id, byte[] body, int? declaredSize = null)
        {
            return new RawChunk { Id = id, Body = body, DeclaredSize = declaredSize };
        }

        private static byte[] ValidWav() => Wav(Fmt(1, 1, 8000, 16), Data(Pcm16Le(Pcm16)));

        private static byte[] ValidAiff() => Aiff("AIFF", Chunk("COMM", Comm(1, 4, 16, 8000)), Ssnd(Pcm16Be(Pcm16)));

        private static byte[] Wav(params RawChunk[] chunks)
        {
            return Container("RIFF", "WAVE", chunks, bigEndian: false);
        }

        private static byte[] Aiff(string formType, params RawChunk[] chunks)
        {
            return Container("FORM", formType, chunks, bigEndian: true);
        }

        private static byte[] Container(string magic, string formType, RawChunk[] chunks, bool bigEndian)
        {
            using (var body = new MemoryStream())
            {
                WriteAscii(body, formType);
                foreach (var chunk in chunks)
                {
                    WriteAscii(body, chunk.Id);
                    WriteInt32(body, chunk.DeclaredSize ?? chunk.Body.Length, bigEndian);
                    body.Write(chunk.Body, 0, chunk.Body.Length);
                    if ((chunk.Body.Length & 1) == 1)
                        body.WriteByte(0);
                }

                using (var file = new MemoryStream())
                {
                    WriteAscii(file, magic);
                    WriteInt32(file, (int)body.Length, bigEndian);
                    body.Position = 0;
                    body.CopyTo(file);
                    return file.ToArray();
                }
            }
        }

        private static RawChunk Fmt(short audioFormat, short channels, int sampleRate, short bits)
        {
            var body = new byte[16];
            var blockAlign = (short)(channels * (bits / 8));
            PutInt16Le(body, 0, audioFormat);
            PutInt16Le(body, 2, channels);
            PutInt32Le(body, 4, sampleRate);
            PutInt32Le(body, 8, sampleRate * blockAlign);
            PutInt16Le(body, 12, blockAlign);
            PutInt16Le(body, 14, bits);
            return Chunk("fmt ", body);
        }

        private static RawChunk Data(byte[] samples) => Chunk("data", samples);

        private static byte[] Comm(short channels, int sampleFrames, short sampleSize, int sampleRate,
            string compressionType = null, string compressionName = null)
        {
            var exponent = 0;
            while ((sampleRate >> (exponent + 1)) > 0)
                exponent++;

            var mantissa = (ulong)sampleRate << (63 - exponent);
            var comm = CommRaw(channels, sampleFrames, sampleSize, (short)(16383 + exponent), mantissa);
            if (compressionType == null)
                return comm;

            using (var stream = new MemoryStream())
            {
                stream.Write(comm, 0, comm.Length);
                WriteAscii(stream, compressionType);
                if (compressionName != null)
                {
                    // pstring: count byte, text, padded to an even total length.
                    stream.WriteByte((byte)compressionName.Length);
                    WriteAscii(stream, compressionName);
                    if (((compressionName.Length + 1) & 1) == 1)
                        stream.WriteByte(0);
                }

                return stream.ToArray();
            }
        }

        private static byte[] CommRaw(short channels, int sampleFrames, short sampleSize, int exponent, ulong mantissa)
        {
            var body = new byte[18];
            PutInt16Be(body, 0, channels);
            PutInt32Be(body, 2, sampleFrames);
            PutInt16Be(body, 6, sampleSize);
            PutInt16Be(body, 8, (short)exponent);
            for (var i = 0; i < 8; i++)
                body[10 + i] = (byte)(mantissa >> (56 - 8 * i));
            return body;
        }

        private static RawChunk Ssnd(byte[] soundData) => Chunk("SSND", SsndBody(soundData));

        private static byte[] SsndBody(byte[] soundData, int dataOffset = 0)
        {
            var body = new byte[8 + soundData.Length];
            PutInt32Be(body, 0, dataOffset);
            PutInt32Be(body, 4, 0);
            Array.Copy(soundData, 0, body, 8, soundData.Length);
            return body;
        }

        private static byte[] Pcm16Le(short[] samples)
        {
            var bytes = new byte[samples.Length * 2];
            for (var i = 0; i < samples.Length; i++)
                PutInt16Le(bytes, i * 2, samples[i]);
            return bytes;
        }

        private static byte[] Pcm16Be(short[] samples)
        {
            var bytes = new byte[samples.Length * 2];
            for (var i = 0; i < samples.Length; i++)
                PutInt16Be(bytes, i * 2, samples[i]);
            return bytes;
        }

        private static byte[] Truncate(byte[] payload, int length)
        {
            var result = new byte[length];
            Array.Copy(payload, result, length);
            return result;
        }

        private static byte[] Patch(byte[] payload, int offset, string ascii)
        {
            for (var i = 0; i < ascii.Length; i++)
                payload[offset + i] = (byte)ascii[i];
            return payload;
        }

        private static void WriteAscii(Stream stream, string value)
        {
            for (var i = 0; i < value.Length; i++)
                stream.WriteByte((byte)value[i]);
        }

        private static void WriteInt32(Stream stream, int value, bool bigEndian)
        {
            var bytes = new byte[4];
            if (bigEndian)
                PutInt32Be(bytes, 0, value);
            else
                PutInt32Le(bytes, 0, value);
            stream.Write(bytes, 0, 4);
        }

        private static void PutInt16Le(byte[] buffer, int offset, short value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
        }

        private static void PutInt32Le(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        private static void PutInt16Be(byte[] buffer, int offset, short value)
        {
            buffer[offset] = (byte)(value >> 8);
            buffer[offset + 1] = (byte)value;
        }

        private static void PutInt32Be(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }
    }
}
