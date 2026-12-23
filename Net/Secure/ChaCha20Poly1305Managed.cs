using System;

namespace SailwindCoop.Net.Secure
{
    // RFC 8439 AEAD, in place. The 16-byte tag sits right after the data.
    // Called from LiteNetLib threads, so the work buffers are per thread.
    internal static class ChaCha20Poly1305Managed
    {
        internal const int KeyLength = 32;
        internal const int NonceLength = 12;
        internal const int TagLength = 16;

        [ThreadStatic] private static uint[] _state;
        [ThreadStatic] private static uint[] _block;
        [ThreadStatic] private static byte[] _tag;

        internal static void Seal(byte[] key, byte[] nonce, byte[] aad, byte[] buffer, int offset, int count)
        {
            uint[] state = Prepare(key, nonce, buffer, offset, count);
            Xor(state, buffer, offset, count);
            byte[] tag = ComputeTag(state, aad, buffer, offset, count);
            Buffer.BlockCopy(tag, 0, buffer, offset + count, TagLength);
        }

        internal static bool TryOpen(byte[] key, byte[] nonce, byte[] aad, byte[] buffer, int offset, int count)
        {
            uint[] state = Prepare(key, nonce, buffer, offset, count);
            byte[] tag = ComputeTag(state, aad, buffer, offset, count);
            int difference = 0;
            for (int i = 0; i < TagLength; i++) difference |= tag[i] ^ buffer[offset + count + i];
            if (difference != 0) return false;
            Xor(state, buffer, offset, count);
            return true;
        }

        private static uint[] Prepare(byte[] key, byte[] nonce, byte[] buffer, int offset, int count)
        {
            if (key == null || key.Length != KeyLength) throw new ArgumentException("ChaCha20 key must be 32 bytes.");
            if (nonce == null || nonce.Length != NonceLength) throw new ArgumentException("ChaCha20 nonce must be 12 bytes.");
            if (buffer == null || offset < 0 || count < 0 || offset > buffer.Length - TagLength - count)
                throw new ArgumentException("The buffer has no room for the data and its tag.");
            uint[] s = _state ?? (_state = new uint[16]);
            if (_block == null) _block = new uint[16];
            if (_tag == null) _tag = new byte[TagLength];
            s[0] = 0x61707865;
            s[1] = 0x3320646e;
            s[2] = 0x79622d32;
            s[3] = 0x6b206574;
            for (int i = 0; i < 8; i++) s[4 + i] = Read32(key, i * 4);
            for (int i = 0; i < 3; i++) s[13 + i] = Read32(nonce, i * 4);
            return s;
        }

        private static void Xor(uint[] state, byte[] data, int offset, int count)
        {
            uint[] block = _block;
            state[12] = 1;
            while (count >= 64)
            {
                NextBlock(state, block);
                for (int i = 0; i < 16; i++, offset += 4)
                {
                    uint k = block[i];
                    data[offset] ^= (byte)k;
                    data[offset + 1] ^= (byte)(k >> 8);
                    data[offset + 2] ^= (byte)(k >> 16);
                    data[offset + 3] ^= (byte)(k >> 24);
                }
                count -= 64;
            }
            if (count == 0) return;
            NextBlock(state, block);
            for (int i = 0; i < count; i++) data[offset + i] ^= (byte)(block[i >> 2] >> ((i & 3) << 3));
        }

        private static void NextBlock(uint[] s, uint[] o)
        {
            uint x0 = s[0], x1 = s[1], x2 = s[2], x3 = s[3], x4 = s[4], x5 = s[5], x6 = s[6], x7 = s[7];
            uint x8 = s[8], x9 = s[9], x10 = s[10], x11 = s[11], x12 = s[12], x13 = s[13], x14 = s[14], x15 = s[15];
            for (int i = 0; i < 10; i++)
            {
                x0 += x4; x12 ^= x0; x12 = x12 << 16 | x12 >> 16; x8 += x12; x4 ^= x8; x4 = x4 << 12 | x4 >> 20;
                x0 += x4; x12 ^= x0; x12 = x12 << 8 | x12 >> 24; x8 += x12; x4 ^= x8; x4 = x4 << 7 | x4 >> 25;
                x1 += x5; x13 ^= x1; x13 = x13 << 16 | x13 >> 16; x9 += x13; x5 ^= x9; x5 = x5 << 12 | x5 >> 20;
                x1 += x5; x13 ^= x1; x13 = x13 << 8 | x13 >> 24; x9 += x13; x5 ^= x9; x5 = x5 << 7 | x5 >> 25;
                x2 += x6; x14 ^= x2; x14 = x14 << 16 | x14 >> 16; x10 += x14; x6 ^= x10; x6 = x6 << 12 | x6 >> 20;
                x2 += x6; x14 ^= x2; x14 = x14 << 8 | x14 >> 24; x10 += x14; x6 ^= x10; x6 = x6 << 7 | x6 >> 25;
                x3 += x7; x15 ^= x3; x15 = x15 << 16 | x15 >> 16; x11 += x15; x7 ^= x11; x7 = x7 << 12 | x7 >> 20;
                x3 += x7; x15 ^= x3; x15 = x15 << 8 | x15 >> 24; x11 += x15; x7 ^= x11; x7 = x7 << 7 | x7 >> 25;

                x0 += x5; x15 ^= x0; x15 = x15 << 16 | x15 >> 16; x10 += x15; x5 ^= x10; x5 = x5 << 12 | x5 >> 20;
                x0 += x5; x15 ^= x0; x15 = x15 << 8 | x15 >> 24; x10 += x15; x5 ^= x10; x5 = x5 << 7 | x5 >> 25;
                x1 += x6; x12 ^= x1; x12 = x12 << 16 | x12 >> 16; x11 += x12; x6 ^= x11; x6 = x6 << 12 | x6 >> 20;
                x1 += x6; x12 ^= x1; x12 = x12 << 8 | x12 >> 24; x11 += x12; x6 ^= x11; x6 = x6 << 7 | x6 >> 25;
                x2 += x7; x13 ^= x2; x13 = x13 << 16 | x13 >> 16; x8 += x13; x7 ^= x8; x7 = x7 << 12 | x7 >> 20;
                x2 += x7; x13 ^= x2; x13 = x13 << 8 | x13 >> 24; x8 += x13; x7 ^= x8; x7 = x7 << 7 | x7 >> 25;
                x3 += x4; x14 ^= x3; x14 = x14 << 16 | x14 >> 16; x9 += x14; x4 ^= x9; x4 = x4 << 12 | x4 >> 20;
                x3 += x4; x14 ^= x3; x14 = x14 << 8 | x14 >> 24; x9 += x14; x4 ^= x9; x4 = x4 << 7 | x4 >> 25;
            }
            o[0] = x0 + s[0]; o[1] = x1 + s[1]; o[2] = x2 + s[2]; o[3] = x3 + s[3];
            o[4] = x4 + s[4]; o[5] = x5 + s[5]; o[6] = x6 + s[6]; o[7] = x7 + s[7];
            o[8] = x8 + s[8]; o[9] = x9 + s[9]; o[10] = x10 + s[10]; o[11] = x11 + s[11];
            o[12] = x12 + s[12]; o[13] = x13 + s[13]; o[14] = x14 + s[14]; o[15] = x15 + s[15];
            s[12]++;
        }

        // Poly1305 over 26-bit limbs. Every input is zero-padded to 16 bytes, so all blocks are full.
        private struct Poly
        {
            public uint R0, R1, R2, R3, R4, H0, H1, H2, H3, H4;

            public void Block(uint t0, uint t1, uint t2, uint t3)
            {
                ulong h0 = H0 + (t0 & 0x3ffffff);
                ulong h1 = H1 + ((t0 >> 26 | t1 << 6) & 0x3ffffff);
                ulong h2 = H2 + ((t1 >> 20 | t2 << 12) & 0x3ffffff);
                ulong h3 = H3 + ((t2 >> 14 | t3 << 18) & 0x3ffffff);
                ulong h4 = H4 + (t3 >> 8 | 1u << 24);
                ulong r0 = R0, r1 = R1, r2 = R2, r3 = R3, r4 = R4;
                ulong s1 = r1 * 5, s2 = r2 * 5, s3 = r3 * 5, s4 = r4 * 5;

                ulong d0 = h0 * r0 + h1 * s4 + h2 * s3 + h3 * s2 + h4 * s1;
                ulong d1 = h0 * r1 + h1 * r0 + h2 * s4 + h3 * s3 + h4 * s2;
                ulong d2 = h0 * r2 + h1 * r1 + h2 * r0 + h3 * s4 + h4 * s3;
                ulong d3 = h0 * r3 + h1 * r2 + h2 * r1 + h3 * r0 + h4 * s4;
                ulong d4 = h0 * r4 + h1 * r3 + h2 * r2 + h3 * r1 + h4 * r0;

                d1 += d0 >> 26;
                d2 += d1 >> 26;
                d3 += d2 >> 26;
                d4 += d3 >> 26;
                ulong low = (d0 & 0x3ffffff) + (d4 >> 26) * 5;
                H0 = (uint)(low & 0x3ffffff);
                H1 = (uint)((d1 & 0x3ffffff) + (low >> 26));
                H2 = (uint)(d2 & 0x3ffffff);
                H3 = (uint)(d3 & 0x3ffffff);
                H4 = (uint)(d4 & 0x3ffffff);
            }

            public void Data(byte[] data, int offset, int count)
            {
                for (; count >= 16; offset += 16, count -= 16)
                    Block(Read32(data, offset), Read32(data, offset + 4), Read32(data, offset + 8), Read32(data, offset + 12));
                if (count == 0) return;
                uint t0 = 0, t1 = 0, t2 = 0, t3 = 0;
                for (int i = 0; i < count; i++)
                {
                    uint value = (uint)data[offset + i] << ((i & 3) << 3);
                    switch (i >> 2)
                    {
                        case 0: t0 |= value; break;
                        case 1: t1 |= value; break;
                        case 2: t2 |= value; break;
                        default: t3 |= value; break;
                    }
                }
                Block(t0, t1, t2, t3);
            }
        }

        private static byte[] ComputeTag(uint[] state, byte[] aad, byte[] data, int offset, int count)
        {
            uint[] k = _block;
            state[12] = 0;
            NextBlock(state, k);
            var p = new Poly
            {
                R0 = k[0] & 0x3ffffff,
                R1 = (k[0] >> 26 | k[1] << 6) & 0x3ffff03,
                R2 = (k[1] >> 20 | k[2] << 12) & 0x3ffc0ff,
                R3 = (k[2] >> 14 | k[3] << 18) & 0x3f03fff,
                R4 = k[3] >> 8 & 0x00fffff,
            };
            uint pad0 = k[4], pad1 = k[5], pad2 = k[6], pad3 = k[7];
            int aadLength = aad?.Length ?? 0;
            if (aadLength != 0) p.Data(aad, 0, aadLength);
            p.Data(data, offset, count);
            p.Block((uint)aadLength, 0, (uint)count, 0);

            uint h0 = p.H0, h1 = p.H1, h2 = p.H2, h3 = p.H3, h4 = p.H4;
            uint c = h1 >> 26; h1 &= 0x3ffffff;
            h2 += c; c = h2 >> 26; h2 &= 0x3ffffff;
            h3 += c; c = h3 >> 26; h3 &= 0x3ffffff;
            h4 += c; c = h4 >> 26; h4 &= 0x3ffffff;
            h0 += c * 5; c = h0 >> 26; h0 &= 0x3ffffff;
            h1 += c;

            // Subtract 2^130 - 5 once if the value is not below it, without branching.
            uint g0 = h0 + 5; c = g0 >> 26; g0 &= 0x3ffffff;
            uint g1 = h1 + c; c = g1 >> 26; g1 &= 0x3ffffff;
            uint g2 = h2 + c; c = g2 >> 26; g2 &= 0x3ffffff;
            uint g3 = h3 + c; c = g3 >> 26; g3 &= 0x3ffffff;
            uint g4 = h4 + c - (1u << 26);
            uint useG = (g4 >> 31) - 1, useH = ~useG;
            h0 = h0 & useH | g0 & useG;
            h1 = h1 & useH | g1 & useG;
            h2 = h2 & useH | g2 & useG;
            h3 = h3 & useH | g3 & useG;
            h4 = h4 & useH | g4 & useG;

            byte[] tag = _tag;
            ulong f = (ulong)(h0 | h1 << 26) + pad0;
            Write32(tag, 0, (uint)f);
            f = (ulong)(h1 >> 6 | h2 << 20) + pad1 + (f >> 32);
            Write32(tag, 4, (uint)f);
            f = (ulong)(h2 >> 12 | h3 << 14) + pad2 + (f >> 32);
            Write32(tag, 8, (uint)f);
            f = (ulong)(h3 >> 18 | h4 << 8) + pad3 + (f >> 32);
            Write32(tag, 12, (uint)f);
            return tag;
        }

        private static uint Read32(byte[] b, int i) => (uint)(b[i] | b[i + 1] << 8 | b[i + 2] << 16 | b[i + 3] << 24);

        private static void Write32(byte[] b, int i, uint v)
        {
            b[i] = (byte)v;
            b[i + 1] = (byte)(v >> 8);
            b[i + 2] = (byte)(v >> 16);
            b[i + 3] = (byte)(v >> 24);
        }
    }
}
