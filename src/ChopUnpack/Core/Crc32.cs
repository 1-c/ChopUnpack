// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

namespace ChopUnpack.Core
{
    /// <summary>CRC-32 (IEEE 802.3, the one ZIP and RAR use), slicing-by-8.</summary>
    internal static class Crc32
    {
        private static readonly uint[][] T = Build();

        public const uint Seed = 0xFFFFFFFFu;

        private static uint[][] Build()
        {
            uint[][] t = new uint[8][];
            for (int i = 0; i < 8; i++) t[i] = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[0][n] = c;
            }
            for (uint n = 0; n < 256; n++)
            {
                uint c = t[0][n];
                for (int k = 1; k < 8; k++)
                {
                    c = t[0][c & 0xFF] ^ (c >> 8);
                    t[k][n] = c;
                }
            }
            return t;
        }

        /// <summary>Feeds bytes into a running CRC. Start with <see cref="Seed"/>, finish with <c>crc ^ 0xFFFFFFFF</c>.</summary>
        public static uint Update(uint crc, byte[] buf, int offset, int count)
        {
            unchecked
            {
                uint[] t0 = T[0], t1 = T[1], t2 = T[2], t3 = T[3], t4 = T[4], t5 = T[5], t6 = T[6], t7 = T[7];
                int i = offset;
                int end = offset + count;
                while (end - i >= 8)
                {
                    uint a = crc ^ ((uint)(buf[i] | (buf[i + 1] << 8) | (buf[i + 2] << 16)) | ((uint)buf[i + 3] << 24));
                    uint b = (uint)(buf[i + 4] | (buf[i + 5] << 8) | (buf[i + 6] << 16)) | ((uint)buf[i + 7] << 24);
                    crc = t7[a & 0xFF] ^ t6[(a >> 8) & 0xFF] ^ t5[(a >> 16) & 0xFF] ^ t4[a >> 24]
                        ^ t3[b & 0xFF] ^ t2[(b >> 8) & 0xFF] ^ t1[(b >> 16) & 0xFF] ^ t0[b >> 24];
                    i += 8;
                }
                while (i < end)
                {
                    crc = t0[(crc ^ buf[i]) & 0xFF] ^ (crc >> 8);
                    i++;
                }
                return crc;
            }
        }
    }
}
