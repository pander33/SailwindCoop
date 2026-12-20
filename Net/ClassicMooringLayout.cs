using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SailwindCoop.Net
{
    // Do not sort. Saves address these slots by ordinal, including holes and duplicate references.
    internal static class ClassicMooringLayout
    {
        internal const int DigestBytes = 32, MaxSlots = 4096;
        internal static byte[] Fingerprint<T>(T[] slots, Action<BinaryWriter, T> writeDock) where T : class
        {
            if (slots == null || slots.Length == 0 || slots.Length > MaxSlots || writeDock == null)
                throw new InvalidDataException("Mooring registry is not ready or exceeds its slot limit.");
            var first = new Dictionary<T, int>();
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            using (var hash = SHA256.Create())
            {
                writer.Write((byte)1); // canonical layout encoding
                writer.Write(slots.Length);
                for (int i = 0; i < slots.Length; i++)
                {
                    var dock = slots[i];
                    if (ReferenceEquals(dock, null)) { writer.Write((byte)0); continue; }
                    if (first.TryGetValue(dock, out int seen)) { writer.Write((byte)2); writer.Write(seen); continue; }
                    first.Add(dock, i);
                    writer.Write((byte)1);
                    writeDock(writer, dock);
                    if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("Mooring layout exceeds its size limit.");
                }
                if (first.Count == 0) throw new InvalidDataException("Mooring registry has no ready docks.");
                writer.Flush(); stream.Position = 0;
                return hash.ComputeHash(stream);
            }
        }

        internal static bool Matches(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != DigestBytes || b.Length != DigestBytes) return false;
            for (int i = 0; i < DigestBytes; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
