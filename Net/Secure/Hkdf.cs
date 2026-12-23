using System;
using System.Security.Cryptography;

namespace SailwindCoop.Net.Secure
{
    // RFC 5869 with SHA-256.
    internal static class Hkdf
    {
        internal static byte[] Sha256(byte[] ikm, byte[] salt, byte[] info, int length)
        {
            if (length < 1 || length > 255 * 32) throw new ArgumentOutOfRangeException(nameof(length));
            info = info ?? new byte[0];
            byte[] prk;
            using (var extract = new HMACSHA256(salt == null || salt.Length == 0 ? new byte[32] : salt))
                prk = extract.ComputeHash(ikm);
            var output = new byte[length];
            var previous = new byte[0];
            using (var expand = new HMACSHA256(prk))
            {
                for (int done = 0, block = 1; done < length; block++)
                {
                    var input = new byte[previous.Length + info.Length + 1];
                    Buffer.BlockCopy(previous, 0, input, 0, previous.Length);
                    Buffer.BlockCopy(info, 0, input, previous.Length, info.Length);
                    input[input.Length - 1] = (byte)block;
                    previous = expand.ComputeHash(input);
                    int take = Math.Min(previous.Length, length - done);
                    Buffer.BlockCopy(previous, 0, output, done, take);
                    done += take;
                }
            }
            return output;
        }
    }
}
