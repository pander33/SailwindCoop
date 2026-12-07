using System;

namespace SailwindCoop.Net
{
    /// <summary>
    /// Standard IEEE 802.3 CRC-32 (reflected polynomial 0xEDB88320).
    /// Pure managed implementation compatible with both net46 and net8.0.
    /// </summary>
    public static class Crc32
    {
        private const uint Polynomial = 0xEDB88320u;
        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint crc = i;
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1u) != 0 ? (crc >> 1) ^ Polynomial : (crc >> 1);
                }
                table[i] = crc;
            }
            return table;
        }

        public static uint Compute(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            return Compute(data, 0, data.Length);
        }

        public static uint Compute(byte[] data, int offset, int count)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (offset < 0 || count < 0 || offset + count > data.Length)
                throw new ArgumentOutOfRangeException(nameof(count));

            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < count; i++)
            {
                byte b = data[offset + i];
                crc = (crc >> 8) ^ Table[(crc ^ b) & 0xFFu];
            }
            return ~crc;
        }

        public static uint Compute(ArraySegment<byte> segment)
        {
            if (segment.Array == null) throw new ArgumentNullException(nameof(segment));
            return Compute(segment.Array, segment.Offset, segment.Count);
        }
    }
}
