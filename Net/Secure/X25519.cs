using System;
using System.Security.Cryptography;

namespace SailwindCoop.Net.Secure
{
    // RFC 7748 key exchange in the TweetNaCl layout: 16 limbs of 16 bits in long.
    // No branches or table lookups depend on the private key.
    internal static class X25519
    {
        internal const int KeyLength = 32;

        private static readonly long[] A24 = { 0xDB41, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

        internal static byte[] GeneratePrivateKey()
        {
            var key = new byte[KeyLength];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
            return key;
        }

        internal static byte[] PublicKey(byte[] privateKey)
        {
            var basePoint = new byte[KeyLength];
            basePoint[0] = 9;
            return Multiply(privateKey, basePoint);
        }

        // False for a malformed point or one that forces an all-zero secret.
        internal static bool TryShared(byte[] privateKey, byte[] peerPublicKey, out byte[] shared)
        {
            shared = null;
            if (peerPublicKey == null || peerPublicKey.Length != KeyLength) return false;
            byte[] result = Multiply(privateKey, peerPublicKey);
            int bits = 0;
            for (int i = 0; i < result.Length; i++) bits |= result[i];
            if (bits == 0) return false;
            shared = result;
            return true;
        }

        private static byte[] Multiply(byte[] scalar, byte[] point)
        {
            if (scalar == null || scalar.Length != KeyLength) throw new ArgumentException("X25519 private key must be 32 bytes.");
            var z = (byte[])scalar.Clone();
            z[31] = (byte)(z[31] & 127 | 64);
            z[0] &= 248;

            var x = new long[16];
            for (int i = 0; i < 16; i++) x[i] = point[2 * i] + ((long)point[2 * i + 1] << 8);
            x[15] &= 0x7fff;

            long[] a = new long[16], b = (long[])x.Clone(), c = new long[16], d = new long[16];
            long[] e = new long[16], f = new long[16], t = new long[31];
            a[0] = d[0] = 1;
            for (int i = 254; i >= 0; i--)
            {
                long bit = z[i >> 3] >> (i & 7) & 1;
                Swap(a, b, bit);
                Swap(c, d, bit);
                Add(e, a, c);
                Sub(a, a, c);
                Add(c, b, d);
                Sub(b, b, d);
                Mul(d, e, e, t);
                Mul(f, a, a, t);
                Mul(a, c, a, t);
                Mul(c, b, e, t);
                Add(e, a, c);
                Sub(a, a, c);
                Mul(b, a, a, t);
                Sub(c, d, f);
                Mul(a, c, A24, t);
                Add(a, a, d);
                Mul(c, c, a, t);
                Mul(a, d, f, t);
                Mul(d, b, x, t);
                Mul(b, e, e, t);
                Swap(a, b, bit);
                Swap(c, d, bit);
            }

            // a / c, with the inverse taken as c^(p-2).
            var inverse = (long[])c.Clone();
            for (int i = 253; i >= 0; i--)
            {
                Mul(inverse, inverse, inverse, t);
                if (i != 2 && i != 4) Mul(inverse, inverse, c, t);
            }
            Mul(a, a, inverse, t);
            Array.Clear(z, 0, z.Length);
            return Pack(a);
        }

        private static void Swap(long[] p, long[] q, long bit)
        {
            long mask = ~(bit - 1);
            for (int i = 0; i < 16; i++)
            {
                long t = mask & (p[i] ^ q[i]);
                p[i] ^= t;
                q[i] ^= t;
            }
        }

        private static void Add(long[] o, long[] a, long[] b)
        {
            for (int i = 0; i < 16; i++) o[i] = a[i] + b[i];
        }

        private static void Sub(long[] o, long[] a, long[] b)
        {
            for (int i = 0; i < 16; i++) o[i] = a[i] - b[i];
        }

        private static void Mul(long[] o, long[] a, long[] b, long[] t)
        {
            Array.Clear(t, 0, 31);
            for (int i = 0; i < 16; i++)
            {
                long ai = a[i];
                for (int j = 0; j < 16; j++) t[i + j] += ai * b[j];
            }
            for (int i = 0; i < 15; i++) t[i] += 38 * t[i + 16];
            for (int i = 0; i < 16; i++) o[i] = t[i];
            Carry(o);
            Carry(o);
        }

        private static void Carry(long[] o)
        {
            for (int i = 0; i < 16; i++)
            {
                o[i] += 1L << 16;
                long c = o[i] >> 16;
                if (i < 15) o[i + 1] += c - 1;
                else o[0] += 38 * (c - 1);
                o[i] -= c << 16;
            }
        }

        private static byte[] Pack(long[] n)
        {
            var t = (long[])n.Clone();
            var m = new long[16];
            Carry(t);
            Carry(t);
            Carry(t);
            for (int j = 0; j < 2; j++)
            {
                m[0] = t[0] - 0xffed;
                for (int i = 1; i < 15; i++)
                {
                    m[i] = t[i] - 0xffff - (m[i - 1] >> 16 & 1);
                    m[i - 1] &= 0xffff;
                }
                m[15] = t[15] - 0x7fff - (m[14] >> 16 & 1);
                long borrow = m[15] >> 16 & 1;
                m[14] &= 0xffff;
                Swap(t, m, 1 - borrow);
            }
            var o = new byte[KeyLength];
            for (int i = 0; i < 16; i++)
            {
                o[2 * i] = (byte)t[i];
                o[2 * i + 1] = (byte)(t[i] >> 8);
            }
            return o;
        }
    }
}
