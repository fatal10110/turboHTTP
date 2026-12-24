using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity.Decoders
{
    /// <summary>
    /// Managed WAV PCM/float decoder.
    /// </summary>
    /// <remarks>
    /// Every decoded sample is finite and within [-1, 1]. For 32-bit IEEE float files, NaN and
    /// infinite samples decode as 0 and finite samples beyond full scale are clamped to -1 or 1
    /// (#1615).
    /// </remarks>
    public sealed class WavPcmDecoder : IAudioDecoder
    {
        /// <summary>Always <c>"wav-pcm"</c>.</summary>
        public string Id => "wav-pcm";

        /// <summary>
        /// Whether the payload is WAV: an <c>audio/wav</c>, <c>audio/x-wav</c> or <c>audio/wave</c> content type, or
        /// the extension <c>.wav</c>. The payload itself is checked by <see cref="DecodeAsync"/>.
        /// </summary>
        /// <param name="contentType">The <c>Content-Type</c> value, parameters included; may be null.</param>
        /// <param name="fileExtension">The extension with its leading dot, or an empty string when unknown.</param>
        public bool CanDecode(string contentType, string fileExtension)
        {
            if (!string.IsNullOrWhiteSpace(contentType) &&
                (contentType.IndexOf("audio/wav", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 contentType.IndexOf("audio/x-wav", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 contentType.IndexOf("audio/wave", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            return string.Equals(fileExtension, ".wav", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Nothing to warm up: returns a completed task.
        /// </summary>
        /// <param name="cancellationToken">Checked once.</param>
        /// <exception cref="OperationCanceledException">The token is already canceled.</exception>
        public Task WarmupAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        /// <summary>
        /// Decodes the payload synchronously and reports the outcome through the returned task:
        /// cancellation as a canceled task (never wrapped, so callers do not treat it as a decode
        /// failure), a malformed payload as a faulted task. Never throws synchronously (#962).
        /// </summary>
        public Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(ParseWav(encodedBytes.Span, cancellationToken));
            }
            catch (OperationCanceledException ex)
            {
                return cancellationToken.IsCancellationRequested
                    ? Task.FromCanceled<DecodedAudio>(cancellationToken)
                    : Task.FromException<DecodedAudio>(ex);
            }
            catch (Exception ex)
            {
                return Task.FromException<DecodedAudio>(new InvalidOperationException(
                    "WAV decode failed at parse stage.",
                    ex));
            }
        }

        private static DecodedAudio ParseWav(ReadOnlySpan<byte> wav, CancellationToken cancellationToken)
        {
            if (wav.Length < 44)
                throw new InvalidOperationException("WAV payload is too small.");

            if (!MatchAscii(wav, 0, "RIFF") || !MatchAscii(wav, 8, "WAVE"))
                throw new InvalidOperationException("WAV header is invalid (RIFF/WAVE missing).");

            int fmtOffset = -1;
            int fmtSize = 0;
            int dataOffset = -1;
            int dataSize = 0;

            var offset = 12;
            while (offset + 8 <= wav.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var chunkId = ReadAscii(wav, offset, 4);
                var chunkSize = ReadInt32LittleEndian(wav, offset + 4);
                if (chunkSize < 0)
                    throw new InvalidOperationException("WAV chunk size is invalid.");

                var chunkDataOffset = offset + 8;
                // long: a chunk size near int.MaxValue must not wrap past the bound.
                if ((long)chunkDataOffset + chunkSize > wav.Length)
                    throw new InvalidOperationException("WAV chunk extends beyond payload length.");

                if (chunkId == "fmt ")
                {
                    fmtOffset = chunkDataOffset;
                    fmtSize = chunkSize;
                }
                else if (chunkId == "data")
                {
                    dataOffset = chunkDataOffset;
                    dataSize = chunkSize;
                }

                offset = chunkDataOffset + chunkSize;
                if ((offset & 1) == 1)
                    offset++;
            }

            if (fmtOffset < 0 || dataOffset < 0)
                throw new InvalidOperationException("WAV payload is missing fmt or data chunk.");

            if (fmtSize < 16)
                throw new InvalidOperationException("WAV fmt chunk is too small.");

            var audioFormat = ReadInt16LittleEndian(wav, fmtOffset + 0);
            var channels = ReadInt16LittleEndian(wav, fmtOffset + 2);
            var sampleRate = ReadInt32LittleEndian(wav, fmtOffset + 4);
            var bitsPerSample = ReadInt16LittleEndian(wav, fmtOffset + 14);

            if (channels <= 0)
                throw new InvalidOperationException("WAV channels must be > 0.");
            if (sampleRate <= 0)
                throw new InvalidOperationException("WAV sampleRate must be > 0.");
            if (bitsPerSample != 8 && bitsPerSample != 16 && bitsPerSample != 24 && bitsPerSample != 32)
                throw new InvalidOperationException("WAV bitsPerSample is unsupported.");
            if (audioFormat != 1 && audioFormat != 3)
                throw new InvalidOperationException("WAV audio format is unsupported (only PCM/IEEE float). ");
            if (audioFormat == 3 && bitsPerSample != 32)
                throw new InvalidOperationException("IEEE float WAV currently supports only 32-bit samples.");

            var bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample <= 0)
                throw new InvalidOperationException("WAV bytesPerSample is invalid.");

            var frameSize = bytesPerSample * channels;
            if (frameSize <= 0)
                throw new InvalidOperationException("WAV frame size is invalid.");

            var frameCount = dataSize / frameSize;
            var totalSamples = frameCount * channels;
            var samples = new float[totalSamples];

            var sampleOffset = dataOffset;
            for (var i = 0; i < totalSamples; i++)
            {
                if ((i & 0x1FFF) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                samples[i] = audioFormat == 3
                    ? ReadFloatSample(wav, sampleOffset, bitsPerSample)
                    : ReadPcmSample(wav, sampleOffset, bitsPerSample);

                sampleOffset += bytesPerSample;
            }

            return new DecodedAudio(channels, sampleRate, samples);
        }

        private static float ReadPcmSample(ReadOnlySpan<byte> wav, int offset, int bitsPerSample)
        {
            switch (bitsPerSample)
            {
                case 8:
                    // Unsigned 8-bit PCM.
                    return (wav[offset] - 128f) / 128f;

                case 16:
                    return ReadInt16LittleEndian(wav, offset) / 32768f;

                case 24:
                    {
                        var value = wav[offset] |
                                (wav[offset + 1] << 8) |
                                (wav[offset + 2] << 16);

                        if ((value & 0x800000) != 0)
                            value |= unchecked((int)0xFF000000);

                        return value / 8388608f;
                    }

                case 32:
                    return ReadInt32LittleEndian(wav, offset) / 2147483648f;

                default:
                    throw new InvalidOperationException("Unsupported PCM bit depth.");
            }
        }

        /// <summary>
        /// Reads one 32-bit IEEE float sample (WAVE_FORMAT_IEEE_FLOAT) and normalizes it to
        /// [-1, 1], the range the PCM paths and <see cref="AiffPcmDecoder"/> always produce (#1615).
        /// The stored values are peer-controlled and go on to <c>AudioClip.SetData</c> and the
        /// mixer: NaN and positive or negative infinity become 0 (silence, since a NaN would
        /// propagate through the mixer's filters), and finite values beyond [-1, 1] are clamped to
        /// -1 or 1 (float headroom above full scale is not kept, so the result clips as it would on
        /// output).
        /// </summary>
        private static float ReadFloatSample(ReadOnlySpan<byte> wav, int offset, int bitsPerSample)
        {
            if (bitsPerSample != 32)
            {
                throw new InvalidOperationException(
                    "IEEE float WAV currently supports only 32-bit samples.");
            }

            float value;
            if (BitConverter.IsLittleEndian)
            {
                value = MemoryMarshal.Read<float>(wav.Slice(offset, 4));
            }
            else
            {
                Span<byte> reversed = stackalloc byte[4];
                reversed[0] = wav[offset + 3];
                reversed[1] = wav[offset + 2];
                reversed[2] = wav[offset + 1];
                reversed[3] = wav[offset + 0];
                value = MemoryMarshal.Read<float>(reversed);
            }

            return NormalizeFloatSample(value);
        }

        /// <summary>
        /// Maps NaN and infinities to 0 and clamps finite values to [-1, 1] (#1615).
        /// </summary>
        internal static float NormalizeFloatSample(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 0f;
            if (value > 1f)
                return 1f;
            if (value < -1f)
                return -1f;
            return value;
        }

        private static bool MatchAscii(ReadOnlySpan<byte> bytes, int offset, string expected)
        {
            if (offset < 0 || offset + expected.Length > bytes.Length)
                return false;

            for (var i = 0; i < expected.Length; i++)
            {
                if (bytes[offset + i] != expected[i])
                    return false;
            }

            return true;
        }

        private static string ReadAscii(ReadOnlySpan<byte> bytes, int offset, int count)
        {
            return Encoding.ASCII.GetString(bytes.Slice(offset, count).ToArray());
        }

        private static short ReadInt16LittleEndian(ReadOnlySpan<byte> bytes, int offset)
        {
            return (short)(bytes[offset] | (bytes[offset + 1] << 8));
        }

        private static int ReadInt32LittleEndian(ReadOnlySpan<byte> bytes, int offset)
        {
            return bytes[offset]
                | (bytes[offset + 1] << 8)
                | (bytes[offset + 2] << 16)
                | (bytes[offset + 3] << 24);
        }
    }
}
