using System;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Shared binary WAL facts encoding, bounds-checked decoding, saturation math, and string sanitizers
    /// usable by all domain services without coupling to <see cref="EconomyEngine"/>.
    /// </summary>
    public static class WalFactsCodec
    {
        public static byte[] EncodeFacts(Action<BinaryWriter> write)
        {
            using (var ms = new MemoryStream(128))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                write(bw);
                return ms.ToArray();
            }
        }

        public static int ReadCheckedCount(BinaryReader br, Stream stream, int maxCount, int elemBytes, string context)
        {
            if (stream.Length - stream.Position < sizeof(int))
                throw new InvalidDataException("Truncated " + context + " count.");
            int count = br.ReadInt32();
            long remaining = stream.Length - stream.Position;
            if (count < 0 || count > maxCount || (long)count * elemBytes > remaining)
                throw new InvalidDataException(context + " count out of bounds: " + count);
            return count;
        }

        public static int SaturatingAdd(int a, int b)
        {
            long sum = (long)a + b;
            if (sum > int.MaxValue) return int.MaxValue;
            if (sum < int.MinValue) return int.MinValue;
            return (int)sum;
        }

        public static string SanitizePlayerName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch >= 0x20 && ch != 0x7F)
                    sb.Append(ch);
            }
            string cleaned = sb.ToString().Trim();
            return cleaned.Length <= 64 ? cleaned : cleaned.Substring(0, 64);
        }

        public static string SanitizeVesselName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (!char.IsControl(ch) && ch != '\u2028' && ch != '\u2029')
                    sb.Append(ch);
            }
            string cleaned = sb.ToString().Trim();
            if (cleaned.Length <= VesselManifestDto.MaxCustomNameChars)
                return cleaned;
            int cut = VesselManifestDto.MaxCustomNameChars;
            if (char.IsHighSurrogate(cleaned[cut - 1]))
                cut--;
            return cleaned.Substring(0, cut);
        }
    }
}
