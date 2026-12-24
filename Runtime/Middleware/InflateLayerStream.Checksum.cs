using System;

namespace TurboHTTP.Middleware
{
    internal sealed partial class InflateLayerStream
    {
        private const uint AdlerModulus = 65521;
        private const int AdlerBlockBytes = 5552;

        // Slicing-by-8 (#792): eight 256-entry tables in one array. Entry k * 256 + b is the CRC of byte b followed
        // by k zero bytes.
        private const int Crc32TableEntries = 256;
        private const int Crc32SliceBytes = 8;

        private static readonly uint[] Crc32Tables = BuildCrc32Tables();

        private void Observe(ReadOnlySpan<byte> decoded)
        {
            if (_format == Format.Gzip)
            {
                _crc32 = UpdateCrc32(_crc32, decoded);
                _memberBytes += decoded.Length;
            }
            else if (_format == Format.Zlib)
            {
                UpdateAdler32(decoded);
            }
        }

        private void UpdateAdler32(ReadOnlySpan<byte> data)
        {
            // RFC 1950 section 8.2; reduce every 5552 bytes so the sums cannot overflow 32 bits.
            uint a = _adlerA;
            uint b = _adlerB;
            while (!data.IsEmpty)
            {
                var count = Math.Min(data.Length, AdlerBlockBytes);
                for (var i = 0; i < count; i++)
                {
                    a += data[i];
                    b += a;
                }

                a %= AdlerModulus;
                b %= AdlerModulus;
                data = data.Slice(count);
            }

            _adlerA = a;
            _adlerB = b;
        }

        private uint ReadUInt32LittleEndian(int offset)
        {
            return (uint)(_in[offset] | (_in[offset + 1] << 8) | (_in[offset + 2] << 16) | (_in[offset + 3] << 24));
        }

        /// <summary>
        /// Advances the CRC-32 of RFC 1952 section 8 over <paramref name="data"/>. <paramref name="crc32"/> is the
        /// running value before the final inversion (all ones at the start); the data may be split anywhere.
        /// </summary>
        internal static uint UpdateCrc32(uint crc32, ReadOnlySpan<byte> data)
        {
            var tables = Crc32Tables;
            var crc = crc32;
            var i = 0;
            for (; i <= data.Length - Crc32SliceBytes; i += Crc32SliceBytes)
            {
                // The running value only reaches the first four bytes. Bytes are combined by shifts, so the result
                // depends on neither the byte order nor the alignment of the platform.
                crc ^= (uint)(data[i] | (data[i + 1] << 8) | (data[i + 2] << 16) | (data[i + 3] << 24));
                crc = tables[(7 * Crc32TableEntries) + (int)(crc & 0xFF)]
                    ^ tables[(6 * Crc32TableEntries) + (int)((crc >> 8) & 0xFF)]
                    ^ tables[(5 * Crc32TableEntries) + (int)((crc >> 16) & 0xFF)]
                    ^ tables[(4 * Crc32TableEntries) + (int)(crc >> 24)]
                    ^ tables[(3 * Crc32TableEntries) + data[i + 4]]
                    ^ tables[(2 * Crc32TableEntries) + data[i + 5]]
                    ^ tables[Crc32TableEntries + data[i + 6]]
                    ^ tables[data[i + 7]];
            }

            for (; i < data.Length; i++)
                crc = tables[(int)((crc ^ data[i]) & 0xFF)] ^ (crc >> 8);

            return crc;
        }

        private static uint[] BuildCrc32Tables()
        {
            var tables = new uint[Crc32SliceBytes * Crc32TableEntries];
            for (uint i = 0; i < Crc32TableEntries; i++)
            {
                var value = i;
                for (var bit = 0; bit < 8; bit++)
                {
                    value = (value & 1) != 0
                        ? 0xEDB88320u ^ (value >> 1)
                        : value >> 1;
                }

                tables[(int)i] = value;
            }

            for (var i = Crc32TableEntries; i < tables.Length; i++)
            {
                var previous = tables[i - Crc32TableEntries];
                tables[i] = tables[(int)(previous & 0xFF)] ^ (previous >> 8);
            }

            return tables;
        }
    }
}
