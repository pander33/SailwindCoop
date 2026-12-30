using System;
using System.IO;
using System.IO.Compression;

namespace SailwindCoop.Net
{
    // One identity and one item-scoped API key. Hidden model bytes are opaque; the qualified serving header is verified by the server.
    internal static class GalleyScopedItem
    {
        internal const string Guid = "com.pander33.sailwind.vittles.item";
        internal const ushort Key = 1;
        internal static readonly uint ModId = ModIdHasher.ComputeModId(Guid);
        private const int Header = 13, ServingBytes = 21, Max = 8192, Limit = 8183;
        public static byte[] Pack(int prefab, float water, uint revision, byte[] payload, GalleyPotProfile? serving = null)
        {
            if (prefab <= 0 || !Water(water) || payload?.Length > Max || (serving.HasValue && (!NativeSoupSlice.IsPot(prefab) || !serving.Value.Valid || serving.Value.Mode == 0))) throw Bad();
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                bool zip = Header + (serving.HasValue ? ServingBytes : 0) + (payload?.Length ?? 0) > Limit;
                w.Write((byte)((zip ? 2 : 1) + (serving.HasValue ? 2 : 0))); w.Write(prefab); w.Write(water); w.Write(revision);
                if (serving.HasValue) { var p = serving.Value; w.Write(p.Mode); w.Write(p.DrinkFraction); w.Write(p.AlcoholPerWater); w.Write(p.MeanHydrationDelta); w.Write(p.DishExtra); w.Write(p.Done); }
                if (zip)
                {
                    w.Write((ushort)payload.Length);
                    using (var z = new DeflateStream(stream, CompressionMode.Compress, true)) z.Write(payload, 0, payload.Length);
                }
                else if (payload != null) w.Write(payload);
                if (stream.Length > Limit) throw new InvalidDataException("This Vittles recipe exceeds the item binding limit.");
                return stream.ToArray();
            }
        }
        internal static bool MatchesPrefab(byte[] bytes, int prefab)
        {
            if (bytes == null || bytes.Length < Header || bytes.Length > Limit || (bytes[0] < 1 || bytes[0] > 4)) throw Bad();
            return BitConverter.ToInt32(bytes, 1) == prefab;
        }
        public static byte[] Unpack(byte[] bytes, int prefab, out float water, out uint rev) => Unpack(bytes, prefab, out water, out rev, out _);
        public static byte[] Unpack(byte[] bytes, int prefab, out float water, out uint rev, out GalleyPotProfile? serving)
        {
            serving = null;
            if (prefab <= 0 || bytes == null || bytes.Length < Header || bytes.Length > Limit) throw Bad();
            using (var stream = new MemoryStream(bytes, false))
            using (var r = new BinaryReader(stream))
            {
                byte format = r.ReadByte();
                if (r.ReadInt32() != prefab || format < 1 || format > 4 || !Water(water = r.ReadSingle())) throw Bad();
                rev = r.ReadUInt32();
                int header = Header;
                if (format > 2)
                {
                    if (!NativeSoupSlice.IsPot(prefab) || bytes.Length < Header + ServingBytes) throw Bad();
                    var p = new GalleyPotProfile(r.ReadByte(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
                    if (p.Mode == 0 || !p.Valid) throw Bad(); serving = p; header += ServingBytes; format -= 2;
                }
                int count = bytes.Length - header;
                if (count == 0) { if (format != 1) throw Bad(); return null; }
                if (format == 1) return r.ReadBytes(count);
                if (count < 3) throw Bad();
                int size = r.ReadUInt16(); if (size <= Limit - header || size > Max) throw Bad();
                using (var source = new DeflateStream(stream, CompressionMode.Decompress))
                {
                    var buffer = new byte[Max + 1]; int n = 0, read;
                    while (n <= Max && (read = source.Read(buffer, n, buffer.Length - n)) > 0) n += read;
                    if (n != size) throw Bad();
                    Array.Resize(ref buffer, n); return buffer;
                }
            }
        }
        internal static bool VerifiedServing(byte[] stamped, int sourcePrefab, float sourceWater, GalleyPotProfile advertised)
        {
            if (!NativeSoupSlice.IsPot(sourcePrefab) || stamped == null || stamped.Length < 9 + Header + ServingBytes || stamped.Length > Limit + 9 || stamped[0] != 1) return false;
            // Check the small typed header on every sip, not an 8 KiB model decompression inside the server tick.
            if ((stamped[9] != 3 && stamped[9] != 4) || BitConverter.ToInt32(stamped,10) != sourcePrefab || BitConverter.ToSingle(stamped,14) != sourceWater) return false;
            int i = 9 + Header; var p = new GalleyPotProfile(stamped[i],BitConverter.ToSingle(stamped,i+1),BitConverter.ToSingle(stamped,i+5),BitConverter.ToSingle(stamped,i+9),BitConverter.ToSingle(stamped,i+13),BitConverter.ToSingle(stamped,i+17));
            return p.Valid && p.Mode != 0 && p.SameServing(advertised);
        }
        private static bool Water(float n) => n >= 0f && n <= 10000f;
        private static InvalidDataException Bad() => new InvalidDataException("Invalid or mismatched Vittles item state.");
    }
}
