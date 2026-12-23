using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SailwindCoop.Net.Secure;

namespace ProtocolSmoke
{
    internal static class SecureCryptoTests
    {
        private static byte[] Hex(string s) =>
            Enumerable.Range(0, s.Length / 2).Select(i => Convert.ToByte(s.Substring(i * 2, 2), 16)).ToArray();

        private static byte[] Range(int from, int count) => Enumerable.Range(from, count).Select(i => (byte)i).ToArray();

        public static void Run(List<string> failures)
        {
            void Check(bool ok, string what) { if (!ok) failures.Add("Secure crypto: " + what); }

            // RFC 7748 5.2, first vector.
            Check(X25519.TryShared(Hex("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4"),
                    Hex("e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c"), out byte[] shared) &&
                shared.SequenceEqual(Hex("c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552")), "X25519 RFC 7748 vector");
            Check(X25519.PublicKey(Hex("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb"))
                .SequenceEqual(Hex("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f")), "X25519 public key");
            for (int i = 0; i < 100; i++)
            {
                byte[] a = X25519.GeneratePrivateKey(), b = X25519.GeneratePrivateKey();
                Check(X25519.TryShared(a, X25519.PublicKey(b), out byte[] ab) && X25519.TryShared(b, X25519.PublicKey(a), out byte[] ba) &&
                    ab.SequenceEqual(ba) && !a.SequenceEqual(b), "random pair " + i + " disagrees");
            }
            byte[] any = X25519.GeneratePrivateKey();
            Check(!X25519.TryShared(any, new byte[32], out byte[] none) && none == null, "zero point accepted");
            byte[] one = new byte[32]; one[0] = 1;
            Check(!X25519.TryShared(any, one, out _), "small order point accepted");
            Check(!X25519.TryShared(any, new byte[31], out _) && !X25519.TryShared(any, null, out _), "wrong point length accepted");

            // RFC 5869, case 1.
            Check(Hkdf.Sha256(Enumerable.Repeat((byte)0x0b, 22).ToArray(), Range(0, 13), Range(0xf0, 10), 42)
                .SequenceEqual(Hex("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865")), "HKDF RFC 5869 vector");

            // RFC 8439 2.8.2, at an offset so neighbouring bytes are checked too.
            byte[] key = Range(0x80, 32), nonce = Hex("070000004041424344454647"), aad = Hex("50515253c0c1c2c3c4c5c6c7");
            byte[] text = Encoding.ASCII.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");
            Check(text.Length == 114, "vector text length");
            byte[] buffer = Enumerable.Repeat((byte)0xEE, 3 + 114 + 16 + 2).ToArray();
            Buffer.BlockCopy(text, 0, buffer, 3, 114);
            ChaCha20Poly1305Managed.Seal(key, nonce, aad, buffer, 3, 114);
            Check(buffer.Skip(3).Take(16).SequenceEqual(Hex("d31a8d34648e60db7b86afbc53ef7ec2")), "AEAD ciphertext vector");
            Check(buffer.Skip(117).Take(16).SequenceEqual(Hex("1ae10b594f09e26a7e902ecbd0600691")), "AEAD tag vector");
            Check(buffer.Take(3).Concat(buffer.Skip(133)).All(b => b == 0xEE), "AEAD wrote outside its range");
            for (int i = 3; i < 133; i++)
            {
                byte[] bad = (byte[])buffer.Clone();
                bad[i] ^= 1;
                byte[] before = (byte[])bad.Clone();
                Check(!ChaCha20Poly1305Managed.TryOpen(key, nonce, aad, bad, 3, 114) && bad.SequenceEqual(before), "changed byte " + i + " accepted or buffer touched");
            }
            for (int i = 0; i < aad.Length; i++)
            {
                byte[] badAad = (byte[])aad.Clone();
                badAad[i] ^= 0x80;
                Check(!ChaCha20Poly1305Managed.TryOpen(key, nonce, badAad, buffer, 3, 114), "changed aad accepted");
            }
            Check(ChaCha20Poly1305Managed.TryOpen(key, nonce, aad, buffer, 3, 114) && buffer.Skip(3).Take(114).SequenceEqual(text), "AEAD round trip");

            var random = new Random(144);
            foreach (int length in new[] { 0, 1, 63, 64, 65, 1432 })
            {
                byte[] plain = new byte[length];
                random.NextBytes(plain);
                byte[] work = new byte[length + 16];
                Buffer.BlockCopy(plain, 0, work, 0, length);
                ChaCha20Poly1305Managed.Seal(key, nonce, new byte[0], work, 0, length);
                Check(length < 16 || !work.Take(length).SequenceEqual(plain), "length " + length + " was not encrypted");
                Check(ChaCha20Poly1305Managed.TryOpen(key, nonce, new byte[0], work, 0, length) && work.Take(length).SequenceEqual(plain), "length " + length + " did not open");
            }
        }
    }
}
