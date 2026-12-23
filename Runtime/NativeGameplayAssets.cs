using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // Bounded reader for the stock little-endian Unity serialized-file v19 layout (no type trees).
    // Only the relevant PrefabsDirectory slots, root components, script layouts and their
    // external bindings are compared. Texture/material/other scene changes do not requalify
    // rights or invalidate the gameplay contract. New file layouts require a new reader.
    internal static class NativeGameplayAssets
    {
        private const string Resource = "SailwindCoop.Runtime.NativeGameplayAssets.v1";
        internal const SailwindBuildCapability Domains = SailwindBuildCapability.NativeConsumptionV1 |
            SailwindBuildCapability.NativeWater | SailwindBuildCapability.DeckCharts | SailwindBuildCapability.NativeCaulk;

        internal static SailwindBuildCapability Verify(string dataPath)
        {
            using (var stream = typeof(NativeGameplayAssets).Assembly.GetManifestResourceStream(Resource))
            using (var text = new StreamReader(stream ?? throw new InvalidDataException("Missing native prefab contract.")))
                return Verify(dataPath, text);
        }

        internal static SailwindBuildCapability Verify(string path, TextReader manifest)
        {
            var rows = new List<Row>();
            string line;
            while ((line = manifest.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                if (line.Length > 8192 || rows.Count >= 128) throw Invalid();
                rows.Add(new Row(line));
            }
            // Unity inserted a MonoScript in 27613042. Only that exact metadata table may
            // translate the surveyed script pointers. Keep hashing the script bodies, file IDs,
            // type layouts, prefab slots and all other bytes against the original v1 contract.
            bool shifted;
            try
            {
                using (var file = File.OpenRead(Path.Combine(path, "globalgamemanagers.assets")))
                using (var sha = SHA256.Create())
                    shifted = string.Equals(BitConverter.ToString(sha.ComputeHash(file)).Replace("-", ""),
                        SailwindBuildProfile.Metadata106, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            { return SailwindBuildCapability.None; }

            var accepted = Domains;
            foreach (var group in rows.GroupBy(r => r.File, StringComparer.Ordinal))
            {
                try
                {
                    var requested = new HashSet<long>(group.SelectMany(r => r.Directory ? r.Ids.Take(1) : r.Ids));
                    if (shifted && group.Key == "globalgamemanagers.assets")
                        requested = new HashSet<long>(requested.Select(Script106));
                    using (var file = File.OpenRead(Path.Combine(path, group.Key)))
                    {
                        var index = new Index(file, requested);
                        foreach (var row in group) if (!index.Matches(file, row, shifted)) accepted &= ~row.Domain;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException ||
                    ex is ArgumentException || ex is OverflowException)
                {
                    foreach (var row in group) accepted &= ~row.Domain;
                }
            }
            foreach (var domain in new[] { SailwindBuildCapability.NativeConsumptionV1, SailwindBuildCapability.NativeWater,
                SailwindBuildCapability.DeckCharts, SailwindBuildCapability.NativeCaulk })
                if (!rows.Any(r => r.Domain == domain && r.Directory) || !rows.Any(r => r.Domain == domain && !r.Directory))
                    accepted &= ~domain;
            return accepted;
        }

        // The first affected script in this manifest is CookableFoodSoup (308 -> 309).
        private static long Script106(long id) => id >= 308 ? checked(id + 1) : id;

        private sealed class Row
        {
            internal readonly SailwindBuildCapability Domain;
            internal readonly string File, Hash;
            internal readonly string[] Externals;
            internal readonly bool Directory;
            internal readonly long[] Ids;
            internal Row(string value)
            {
                var p = value.Split('|');
                if (p.Length != 6 || (p[1] != "directory" && p[1] != "objects") || Path.GetFileName(p[2]) != p[2] ||
                    p[5].Length != 64) throw Invalid();
                Domain = p[0] == "Meals" ? SailwindBuildCapability.NativeConsumptionV1 :
                    p[0] == "Water" ? SailwindBuildCapability.NativeWater :
                    p[0] == "Caulk" ? SailwindBuildCapability.NativeCaulk :
                    p[0] == "Charts" ? SailwindBuildCapability.DeckCharts : throw Invalid();
                File = p[2]; Directory = p[1] == "directory"; Hash = p[5];
                Externals = p[3].Length == 0 ? new string[0] : p[3].Split(';');
                Ids = p[4].Split(',').Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                if (Ids.Length == 0 || Ids.Length > 2048 || (Directory && Ids.Length < 2)) throw Invalid();
            }
        }

        private sealed class Layout { internal int Class; internal byte[] Hash, Script; }
        private sealed class Obj { internal long Start; internal int Size; internal Layout Layout; }
        private sealed class Index
        {
            private readonly Dictionary<long, Obj> _objects = new Dictionary<long, Obj>();
            private readonly string[] _externals;
            internal Index(Stream file, HashSet<long> wanted)
            {
                var head = new byte[20]; ReadInto(file, head);
                uint Big(int p) => (uint)(head[p] << 24 | head[p+1] << 16 | head[p+2] << 8 | head[p+3]);
                long meta = Big(0), offset = Big(12);
                if (Big(8) != 19 || Big(4) != file.Length || Big(16) != 0 || meta <= 0 ||
                    meta > 16 * 1024 * 1024 || meta + head.Length > offset || offset > file.Length) throw Invalid();
                var bytes = new byte[(int)meta + 20];
                Buffer.BlockCopy(head, 0, bytes, 0, head.Length);
                int done = 20;
                while (done != bytes.Length)
                {
                    int n = file.Read(bytes, done, bytes.Length - done);
                    if (n <= 0) throw Invalid(); done += n;
                }
                using (var mem = new MemoryStream(bytes, false))
                using (var r = new BinaryReader(mem))
                {
                    mem.Position = 20;
                    if (!Z(r).StartsWith("2019.", StringComparison.Ordinal)) throw Invalid();
                    r.ReadInt32();
                    if (r.ReadByte() != 0) throw Invalid();
                    var types = new Layout[Count(r, 8192)];
                    for (int i = 0; i < types.Length; i++)
                    {
                        var t = types[i] = new Layout { Class = r.ReadInt32() };
                        r.ReadByte(); r.ReadInt16();
                        if (t.Class == 114) t.Script = Exact(r, 16);
                        t.Hash = Exact(r, 16);
                    }
                    int count = Count(r, 500000);
                    for (int i = 0; i < count; i++)
                    {
                        Align(mem);
                        long id = r.ReadInt64(), start = offset + r.ReadUInt32();
                        uint size = r.ReadUInt32(); int type = r.ReadInt32();
                        if (!wanted.Contains(id)) continue;
                        if (type < 0 || type >= types.Length || start > file.Length || size > file.Length - start ||
                            size > 2 * 1024 * 1024 || _objects.ContainsKey(id)) throw Invalid();
                        _objects.Add(id, new Obj { Start = start, Size = (int)size, Layout = types[type] });
                    }
                    int scripts = Count(r, 65536);
                    for (int i=0; i<scripts; i++) { r.ReadInt32(); Align(mem); r.ReadInt64(); }
                    _externals = new string[Count(r,4096)];
                    for (int i=0; i<_externals.Length; i++)
                    {
                        Z(r); Exact(r,16); r.ReadInt32(); _externals[i]=Z(r);
                    }
                }
            }
            internal bool Matches(Stream file, Row row, bool shifted)
            {
                if (_externals.Length < row.Externals.Length || !row.Externals.SequenceEqual(_externals.Take(row.Externals.Length)))
                    return false;
                using (var b = new MemoryStream())
                using (var w = new BinaryWriter(b, Encoding.UTF8, true))
                using (var sha = SHA256.Create())
                {
                    foreach (var id in row.Directory ? row.Ids.Take(1) : row.Ids)
                    {
                        long actual = shifted && row.File == "globalgamemanagers.assets" ? Script106(id) : id;
                        if (!_objects.TryGetValue(actual, out var o)) return false;
                        w.Write(id); w.Write(o.Layout.Class); if (o.Layout.Script != null) w.Write(o.Layout.Script); w.Write(o.Layout.Hash);
                        var raw = new byte[o.Size];
                        file.Position = o.Start; ReadInto(file, raw);
                        if (shifted && o.Layout.Class == 114)
                        {
                            if (raw.Length < 28 || !BitConverter.IsLittleEndian) return false;
                            long script = BitConverter.ToInt64(raw, 20);
                            if (script == 308) return false;
                            if (script > 308) BitConverter.GetBytes(script - 1).CopyTo(raw, 20);
                        }
                        if (!row.Directory) { w.Write(raw.Length); w.Write(raw); }
                        else
                        {
                            if (o.Layout.Class != 114 || raw.Length < 36 || !BitConverter.IsLittleEndian) return false;
                            int n = BitConverter.ToInt32(raw,32);
                            if (n < 0 || n > 4096 || raw.Length < 36 + n * 12) return false;
                            w.Write(raw,0,32);
                            foreach (long slot in row.Ids.Skip(1))
                            {
                                if (slot < 0 || slot >= n) return false;
                                w.Write((int)slot); w.Write(raw,36 + (int)slot * 12,12);
                            }
                        }
                        if (b.Length > 16 * 1024 * 1024) return false;
                    }
                    w.Flush(); b.Position = 0;
                    return string.Equals(BitConverter.ToString(sha.ComputeHash(b)).Replace("-",""),row.Hash,StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        private static string Z(BinaryReader r)
        {
            var b = new List<byte>();
            for (int i=0; i<512; i++) { byte v=r.ReadByte(); if (v==0) return Encoding.UTF8.GetString(b.ToArray()); b.Add(v); }
            throw Invalid();
        }
        private static byte[] Exact(BinaryReader r,int n) { var b=r.ReadBytes(n); if (b.Length!=n) throw Invalid(); return b; }
        private static int Count(BinaryReader r,int max) { int n=r.ReadInt32(); if (n<0 || n>max) throw Invalid(); return n; }
        private static void Align(Stream s) { s.Position=(s.Position+3)&~3L; }
        private static void ReadInto(Stream s,byte[] buf) { int pos=0; while (pos<buf.Length) { int n=s.Read(buf,pos,buf.Length-pos); if(n<=0) throw Invalid(); pos+=n; } }
        private static InvalidDataException Invalid() => new InvalidDataException("Unsupported native prefab contract or Unity file layout.");
    }
}
