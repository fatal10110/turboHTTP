using System;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// The sizes successive reads of a <see cref="TestDuplexStream"/> end stream are capped at (#890): a fixed
    /// cycle (e.g. every read 1 byte, or 7 bytes so a 9-byte frame header arrives as 7 + 2) or a seeded
    /// uniform draw from 1..max, reproducible from the seed in <see cref="ToString"/>. One instance serves one
    /// reading direction; like the stream's current chunk it is used only by that direction's reader.
    /// </summary>
    internal sealed class ReadSchedule
    {
        private readonly int[] _sizes;
        private readonly Random _random;
        private readonly int _seed;
        private readonly int _maxReadSize;
        private int _index;

        private ReadSchedule(int[] sizes, Random random, int seed, int maxReadSize)
        {
            _sizes = sizes;
            _random = random;
            _seed = seed;
            _maxReadSize = maxReadSize;
        }

        /// <summary>Caps the reads at <paramref name="sizes"/>, cycling; every size must be at least 1.</summary>
        public static ReadSchedule Fixed(params int[] sizes)
        {
            if (sizes == null || sizes.Length == 0)
                throw new ArgumentException("At least one read size is required.", nameof(sizes));
            foreach (var size in sizes)
            {
                if (size < 1)
                    throw new ArgumentOutOfRangeException(nameof(sizes), size, "A read size must be at least 1.");
            }

            return new ReadSchedule((int[])sizes.Clone(), null, 0, 0);
        }

        /// <summary>Caps each read at a size drawn uniformly from 1..<paramref name="maxReadSize"/> by a <see cref="Random"/> seeded with <paramref name="seed"/>.</summary>
        public static ReadSchedule Seeded(int seed, int maxReadSize)
        {
            if (maxReadSize < 1)
                throw new ArgumentOutOfRangeException(nameof(maxReadSize), maxReadSize, "The largest read size must be at least 1.");

            return new ReadSchedule(null, new Random(seed), seed, maxReadSize);
        }

        /// <summary>The cap for the next read (at least 1).</summary>
        public int Next()
        {
            if (_random != null)
                return _random.Next(1, _maxReadSize + 1);

            int size = _sizes[_index];
            _index = (_index + 1) % _sizes.Length;
            return size;
        }

        public override string ToString() => _random != null
            ? "seeded(seed=" + _seed + ", 1.." + _maxReadSize + ")"
            : "fixed(" + string.Join(",", _sizes) + ")";
    }
}
