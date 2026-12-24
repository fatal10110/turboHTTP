using System;

namespace TurboHTTP.Unity.Decoders
{
    /// <summary>
    /// Decoded RGBA image payload.
    /// </summary>
    public sealed class DecodedImage
    {
        /// <summary>
        /// Wraps decoded pixels. The array is not copied: hand it over and do not change it afterwards.
        /// </summary>
        /// <param name="width">Width in pixels; at least 1.</param>
        /// <param name="height">Height in pixels; at least 1.</param>
        /// <param name="rgba32">The pixels in the layout of <see cref="Rgba32"/>.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="width"/> or <paramref name="height"/> is less than 1.
        /// </exception>
        /// <exception cref="ArgumentNullException"><paramref name="rgba32"/> is null.</exception>
        /// <exception cref="ArgumentException">
        /// The array length is not width * height * 4, or that size exceeds <see cref="int.MaxValue"/>.
        /// </exception>
        public DecodedImage(int width, int height, byte[] rgba32)
        {
            if (width < 1) throw new ArgumentOutOfRangeException(nameof(width));
            if (height < 1) throw new ArgumentOutOfRangeException(nameof(height));
            Rgba32 = rgba32 ?? throw new ArgumentNullException(nameof(rgba32));

            long requiredBytesLong = (long)width * height * 4;
            if (requiredBytesLong > int.MaxValue)
            {
                throw new ArgumentException(
                    "Image dimensions are too large (width * height * 4 exceeds int.MaxValue).",
                    nameof(rgba32));
            }

            var requiredBytes = (int)requiredBytesLong;
            if (rgba32.Length != requiredBytes)
            {
                throw new ArgumentException(
                    "RGBA payload length does not match width*height*4.",
                    nameof(rgba32));
            }

            Width = width;
            Height = height;
        }

        /// <summary>Width in pixels.</summary>
        public int Width { get; }

        /// <summary>Height in pixels.</summary>
        public int Height { get; }

        /// <summary>
        /// Four bytes per pixel in the order R, G, B, A, without row padding: the array given to the constructor,
        /// not a copy. It becomes mip level 0 of the texture unchanged, so the rows are in Unity's texture order,
        /// the bottom row of the image first.
        /// </summary>
        public byte[] Rgba32 { get; }
    }
}
