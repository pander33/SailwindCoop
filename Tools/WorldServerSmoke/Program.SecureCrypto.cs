using System;
using System.Linq;
using System.Security.Cryptography;
using X25519 = Org.BouncyCastle.Math.EC.Rfc7748.X25519;
using SailwindCoop.Net.Secure;

internal static partial class Program
{
    // The managed primitives exist because Unity Mono has none; here they meet two independent implementations.
    private static void TestSecureCryptoReference()
    {
        var random = new Random(20261223);
        byte[] Bytes(int n) { var b = new byte[n]; random.NextBytes(b); return b; }

        for (int i = 0; i < 10000; i++)
        {
            byte[] key = Bytes(32), nonce = Bytes(12), aad = Bytes(random.Next(40)), plain = Bytes(random.Next(1500));
            int offset = random.Next(20);
            byte[] buffer = Bytes(offset + plain.Length + 16);
            Buffer.BlockCopy(plain, 0, buffer, offset, plain.Length);
            byte[] cipher = new byte[plain.Length], tag = new byte[16];
            using (var reference = new ChaCha20Poly1305(key)) reference.Encrypt(nonce, plain, cipher, tag, aad);
            ChaCha20Poly1305Managed.Seal(key, nonce, aad, buffer, offset, plain.Length);
            Assert(buffer.AsSpan(offset, plain.Length).SequenceEqual(cipher) &&
                buffer.AsSpan(offset + plain.Length, 16).SequenceEqual(tag), "AEAD differs from the system one at case " + i);
            Assert(ChaCha20Poly1305Managed.TryOpen(key, nonce, aad, buffer, offset, plain.Length) &&
                buffer.AsSpan(offset, plain.Length).SequenceEqual(plain), "AEAD did not open at case " + i);

            byte[] ikm = Bytes(1 + random.Next(64)), salt = Bytes(random.Next(80)), info = Bytes(random.Next(40));
            int length = 1 + random.Next(100);
            Assert(Hkdf.Sha256(ikm, salt, info, length).SequenceEqual(
                HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, length, salt, info)), "HKDF differs at case " + i);
        }

        // Carry handling in Poly1305 shows up on saturated input, which random data almost never reaches.
        foreach (byte fill in new byte[] { 0x00, 0xff })
            for (int length = 0; length < 200; length++)
            {
                byte[] key = Enumerable.Repeat(fill, 32).ToArray(), nonce = Enumerable.Repeat(fill, 12).ToArray();
                byte[] plain = Enumerable.Repeat(fill, length).ToArray(), cipher = new byte[length], tag = new byte[16];
                byte[] buffer = plain.Concat(new byte[16]).ToArray();
                using (var reference = new ChaCha20Poly1305(key)) reference.Encrypt(nonce, plain, cipher, tag, plain);
                ChaCha20Poly1305Managed.Seal(key, nonce, plain, buffer, 0, length);
                Assert(buffer.SequenceEqual(cipher.Concat(tag)), "AEAD differs on fill " + fill + " length " + length);
            }

        for (int i = 0; i < 1000; i++)
        {
            byte[] scalar = Bytes(32), point = Bytes(32), expected = new byte[32];
            // Values at and above p must be reduced, not refused.
            if (i < 20) { point = Enumerable.Repeat((byte)0xff, 32).ToArray(); point[0] = (byte)(0xe8 + i); point[31] = 0x7f; }
            X25519.ScalarMult(scalar, 0, point, 0, expected, 0);
            bool zero = expected.All(b => b == 0);
            Assert(SailwindCoop.Net.Secure.X25519.TryShared(scalar, point, out byte[] shared) == !zero &&
                (zero || shared.SequenceEqual(expected)), "X25519 differs from BouncyCastle at case " + i);
            X25519.ScalarMultBase(scalar, 0, expected, 0);
            Assert(SailwindCoop.Net.Secure.X25519.PublicKey(scalar).SequenceEqual(expected), "X25519 public key differs at case " + i);
        }
    }
}
