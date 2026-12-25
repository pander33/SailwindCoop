using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.Runtime
{
    // Bounded reader for the stock little-endian Unity serialized-file v19 layout (no type trees).
    // Never invokes Unity APIs; all counts, sizes and string lengths are explicitly bounded.
    internal sealed class UnitySerializedFile
    {
        internal const int ClassGameObject = 1;
        internal const int ClassTransform = 4;
        internal const int ClassMonoBehaviour = 114;
        internal const int ClassMonoScript = 115;

        internal sealed class Layout
        {
            internal int Class;
            internal byte[] Hash;
            internal byte[] Script;
        }

        internal sealed class Obj
        {
            internal long PathId;
            internal long Start;
            internal int Size;
            internal Layout Layout;
        }

        private readonly Dictionary<long, Obj> _objects = new Dictionary<long, Obj>();
        private readonly string[] _externals;

        internal IReadOnlyDictionary<long, Obj> Objects => _objects;
        internal string[] Externals => _externals;

        internal static UnitySerializedFile OpenByIds(Stream file, HashSet<long> wantedIds)
            => new UnitySerializedFile(file, wantedIds, null);

        internal static UnitySerializedFile OpenByClasses(Stream file, HashSet<int> wantedClasses)
            => new UnitySerializedFile(file, null, wantedClasses);

        private UnitySerializedFile(Stream file, HashSet<long> wantedIds, HashSet<int> wantedClasses)
        {
            if (!BitConverter.IsLittleEndian) throw Invalid();
            file.Position = 0;
            var head = new byte[20];
            ReadInto(file, head);
            uint Big(int p) => (uint)(head[p] << 24 | head[p + 1] << 16 | head[p + 2] << 8 | head[p + 3]);
            long meta = Big(0), offset = Big(12);
            if (Big(8) != 19 || Big(4) != file.Length || Big(16) != 0 || meta <= 0 ||
                meta > 16 * 1024 * 1024 || meta + head.Length > offset || offset > file.Length)
                throw Invalid();

            var bytes = new byte[(int)meta + 20];
            Buffer.BlockCopy(head, 0, bytes, 0, head.Length);
            int done = 20;
            while (done != bytes.Length)
            {
                int n = file.Read(bytes, done, bytes.Length - done);
                if (n <= 0) throw Invalid();
                done += n;
            }

            using (var mem = new MemoryStream(bytes, false))
            using (var r = new BinaryReader(mem))
            {
                mem.Position = 20;
                if (!ReadCString(r).StartsWith("2019.", StringComparison.Ordinal)) throw Invalid();
                r.ReadInt32();
                if (r.ReadByte() != 0) throw Invalid();

                var types = new Layout[ReadCount(r, 8192)];
                for (int i = 0; i < types.Length; i++)
                {
                    var t = types[i] = new Layout { Class = r.ReadInt32() };
                    r.ReadByte();
                    r.ReadInt16();
                    if (t.Class == ClassMonoBehaviour) t.Script = ReadExact(r, 16);
                    t.Hash = ReadExact(r, 16);
                }

                int count = ReadCount(r, 500000);
                for (int i = 0; i < count; i++)
                {
                    Align(mem);
                    long id = r.ReadInt64();
                    long start = offset + r.ReadUInt32();
                    uint size = r.ReadUInt32();
                    int type = r.ReadInt32();
                    if (type < 0 || type >= types.Length) throw Invalid();
                    bool keep = (wantedIds != null && wantedIds.Contains(id)) ||
                        (wantedClasses != null && wantedClasses.Contains(types[type].Class));
                    if (!keep) continue;
                    if (start > file.Length || size > file.Length - start ||
                        size > 2 * 1024 * 1024 || _objects.ContainsKey(id))
                        throw Invalid();
                    _objects.Add(id, new Obj { PathId = id, Start = start, Size = (int)size, Layout = types[type] });
                }

                int scripts = ReadCount(r, 65536);
                for (int i = 0; i < scripts; i++)
                {
                    r.ReadInt32();
                    Align(mem);
                    r.ReadInt64();
                }

                _externals = new string[ReadCount(r, 4096)];
                for (int i = 0; i < _externals.Length; i++)
                {
                    ReadCString(r);
                    ReadExact(r, 16);
                    r.ReadInt32();
                    _externals[i] = ReadCString(r);
                }
            }
        }

        internal bool TryGetObject(long pathId, out Obj obj) => _objects.TryGetValue(pathId, out obj);

        internal string ExternalFileName(int fileId)
        {
            if (fileId <= 0 || fileId > _externals.Length) return null;
            return Path.GetFileName(_externals[fileId - 1]);
        }

        internal int FindExternalFileId(string fileName)
        {
            int found = 0;
            for (int i = 0; i < _externals.Length; i++)
            {
                if (!string.Equals(Path.GetFileName(_externals[i]), fileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (found != 0) return -1;
                found = i + 1;
            }
            return found;
        }

        internal static byte[] ReadRaw(Stream file, Obj obj)
        {
            var raw = new byte[obj.Size];
            file.Position = obj.Start;
            ReadInto(file, raw);
            return raw;
        }

        internal static bool TryReadPrefix(Stream file, Obj obj, byte[] buffer, int count)
        {
            if (obj.Size < count || buffer.Length < count) return false;
            file.Position = obj.Start;
            int pos = 0;
            while (pos < count)
            {
                int n = file.Read(buffer, pos, count - pos);
                if (n <= 0) return false;
                pos += n;
            }
            return true;
        }

        internal static bool TryReadAlignedString(byte[] raw, ref int offset, int maxBytes, out string value)
        {
            value = null;
            if (offset < 0 || offset > raw.Length - 4) return false;
            int len = BitConverter.ToInt32(raw, offset);
            offset += 4;
            if (len < 0 || len > maxBytes || len > raw.Length - offset) return false;
            value = len == 0 ? "" : Encoding.UTF8.GetString(raw, offset, len);
            offset += len;
            int padded = (offset + 3) & ~3;
            if (padded > raw.Length) return false;
            offset = padded;
            return true;
        }

        internal static bool TryReadInt32(byte[] raw, ref int offset, out int value)
        {
            value = 0;
            if (offset < 0 || offset > raw.Length - 4) return false;
            value = BitConverter.ToInt32(raw, offset);
            offset += 4;
            return true;
        }

        internal static bool TryReadInt64(byte[] raw, ref int offset, out long value)
        {
            value = 0;
            if (offset < 0 || offset > raw.Length - 8) return false;
            value = BitConverter.ToInt64(raw, offset);
            offset += 8;
            return true;
        }

        internal static bool TryReadSingle(byte[] raw, ref int offset, out float value)
        {
            value = 0f;
            if (offset < 0 || offset > raw.Length - 4) return false;
            value = BitConverter.ToSingle(raw, offset);
            offset += 4;
            return true;
        }

        internal static bool TryReadAlignedBool(byte[] raw, ref int offset, out bool value)
        {
            value = false;
            if (offset < 0 || offset > raw.Length - 4) return false;
            byte b = raw[offset];
            if (b > 1) return false;
            value = b != 0;
            offset += 4;
            return true;
        }

        internal static bool TryReadPPtr(byte[] raw, ref int offset, out int fileId, out long pathId)
        {
            fileId = 0;
            pathId = 0;
            if (offset < 0 || offset > raw.Length - 12) return false;
            fileId = BitConverter.ToInt32(raw, offset);
            pathId = BitConverter.ToInt64(raw, offset + 4);
            offset += 12;
            return true;
        }

        internal static InvalidDataException Invalid()
            => new InvalidDataException("Unsupported native prefab contract or Unity file layout.");

        private static string ReadCString(BinaryReader r)
        {
            var b = new List<byte>();
            for (int i = 0; i < 512; i++)
            {
                byte v = r.ReadByte();
                if (v == 0) return Encoding.UTF8.GetString(b.ToArray());
                b.Add(v);
            }
            throw Invalid();
        }

        private static byte[] ReadExact(BinaryReader r, int n)
        {
            var b = r.ReadBytes(n);
            if (b.Length != n) throw Invalid();
            return b;
        }

        private static int ReadCount(BinaryReader r, int max)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > max) throw Invalid();
            return n;
        }

        private static void Align(Stream s) => s.Position = (s.Position + 3) & ~3L;

        private static void ReadInto(Stream s, byte[] buf)
        {
            int pos = 0;
            while (pos < buf.Length)
            {
                int n = s.Read(buf, pos, buf.Length - pos);
                if (n <= 0) throw Invalid();
                pos += n;
            }
        }
    }

    internal readonly struct MonoScriptKey : IEquatable<MonoScriptKey>
    {
        internal readonly string Assembly;
        internal readonly string Namespace;
        internal readonly string ClassName;

        internal MonoScriptKey(string assembly, string ns, string className)
        {
            Assembly = assembly ?? "";
            Namespace = ns ?? "";
            ClassName = className ?? "";
        }

        public bool Equals(MonoScriptKey other) =>
            string.Equals(Assembly, other.Assembly, StringComparison.Ordinal) &&
            string.Equals(Namespace, other.Namespace, StringComparison.Ordinal) &&
            string.Equals(ClassName, other.ClassName, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is MonoScriptKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = StringComparer.Ordinal.GetHashCode(Assembly);
                h = (h * 397) ^ StringComparer.Ordinal.GetHashCode(Namespace);
                h = (h * 397) ^ StringComparer.Ordinal.GetHashCode(ClassName);
                return h;
            }
        }
    }

    // Indexes all MonoScript (ClassID 115) objects in globalgamemanagers.assets by
    // (Assembly, Namespace, ClassName). Duplicate keys (such as stock UnityEngine.UI stubs)
    // are marked ambiguous and fail closed only if queried.
    internal sealed class MonoScriptTable
    {
        private readonly Dictionary<long, MonoScriptKey> _byPathId = new Dictionary<long, MonoScriptKey>();
        private readonly Dictionary<MonoScriptKey, long> _byKey = new Dictionary<MonoScriptKey, long>();
        private readonly HashSet<MonoScriptKey> _ambiguous = new HashSet<MonoScriptKey>();

        internal static MonoScriptTable Load(string dataPath)
        {
            using (var file = File.OpenRead(Path.Combine(dataPath, "globalgamemanagers.assets")))
                return Load(file);
        }

        internal static MonoScriptTable Load(Stream globalGameManagersAssets)
        {
            var table = new MonoScriptTable();
            var index = UnitySerializedFile.OpenByClasses(globalGameManagersAssets,
                new HashSet<int> { UnitySerializedFile.ClassMonoScript });
            foreach (var kv in index.Objects)
            {
                var raw = UnitySerializedFile.ReadRaw(globalGameManagersAssets, kv.Value);
                if (!TryParseMonoScript(raw, out var key)) throw UnitySerializedFile.Invalid();
                table._byPathId[kv.Key] = key;
                if (table._ambiguous.Contains(key)) continue;
                if (table._byKey.ContainsKey(key))
                {
                    table._byKey.Remove(key);
                    table._ambiguous.Add(key);
                }
                else
                {
                    table._byKey[key] = kv.Key;
                }
            }
            return table;
        }

        internal bool TryResolve(MonoScriptKey key, out long pathId)
        {
            pathId = 0;
            return !_ambiguous.Contains(key) && _byKey.TryGetValue(key, out pathId);
        }

        internal bool TryResolve(string assembly, string ns, string className, out long pathId)
            => TryResolve(new MonoScriptKey(assembly, ns, className), out pathId);

        internal bool TryGetKey(long pathId, out MonoScriptKey key) => _byPathId.TryGetValue(pathId, out key);

        internal bool IsAmbiguous(MonoScriptKey key) => _ambiguous.Contains(key);

        private static bool TryParseMonoScript(byte[] raw, out MonoScriptKey key)
        {
            key = default;
            int offset = 0;
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out _)) return false; // m_Name
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out _)) return false; // m_ExecutionOrder
            if (offset > raw.Length - 16) return false;
            offset += 16; // m_PropertiesHash (Hash128)
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out string className)) return false;
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out string ns)) return false;
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out string assembly)) return false;
            if (offset != raw.Length) return false;
            key = new MonoScriptKey(assembly, ns, className);
            return true;
        }
    }
}
