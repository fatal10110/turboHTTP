using System;

namespace TurboHTTP.Unity.Decoders
{
    /// <summary>
    /// Decoded PCM audio payload.
    /// </summary>
    public sealed class DecodedAudio
    {
        /// <summary>
        /// Wraps decoded samples. The array is not copied: hand it over and do not change it afterwards.
        /// </summary>
        /// <param name="channels">Number of channels; at least 1.</param>
        /// <param name="sampleRate">Sample frames per second (Hz); at least 1.</param>
        /// <param name="samples">Interleaved samples, nominally in [-1, 1].</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="channels"/> or <paramref name="sampleRate"/> is less than 1.
        /// </exception>
        /// <exception cref="ArgumentNullException"><paramref name="samples"/> is null.</exception>
        public DecodedAudio(int channels, int sampleRate, float[] samples)
        {
            if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
            if (sampleRate < 1) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            Samples = samples ?? throw new ArgumentNullException(nameof(samples));

            Channels = channels;
            SampleRate = sampleRate;
        }

        /// <summary>Number of channels.</summary>
        public int Channels { get; }

        /// <summary>Sample frames per second, in Hz.</summary>
        public int SampleRate { get; }

        /// <summary>The interleaved samples: the array given to the constructor, not a copy.</summary>
        public float[] Samples { get; }

        /// <summary>Number of sample frames (samples per channel).</summary>
        public int SampleFrames => Channels == 0 ? 0 : Samples.Length / Channels;
    }
}
