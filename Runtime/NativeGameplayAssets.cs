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
    // external bindings are compared. MonoScript references in globalgamemanagers.assets are
    // resolved by (Assembly, Namespace, ClassName) so unrelated new scripts in maintenance
    // patches never break gameplay contracts while keeping every MonoScript body, m_PropertiesHash,
    // type layout, prefab slot and component payload verified against the original v1 contract.
    internal static class NativeGameplayAssets
    {
        private const string Resource = "SailwindCoop.Runtime.NativeGameplayAssets.v1";
        internal const SailwindBuildCapability Domains = SailwindBuildCapability.NativeConsumptionV1 |
            SailwindBuildCapability.NativeWater | SailwindBuildCapability.DeckCharts | SailwindBuildCapability.NativeCaulk;

        private readonly struct CanonicalScript
        {
            internal readonly long CanonicalId;
            internal readonly MonoScriptKey Key;
            internal CanonicalScript(long canonicalId, string assembly, string ns, string className)
            {
                CanonicalId = canonicalId;
                Key = new MonoScriptKey(assembly, ns, className);
            }
        }

        // Canonical v1 MonoScript PathIDs mapped to their stable (Assembly, Namespace, ClassName).
        // Keeping the canonical IDs preserves the v1 manifest and NativeCaulkCatalog.ContractDigest.
        private static readonly CanonicalScript[] CanonicalScripts =
        {
            new CanonicalScript(173,  "Assembly-CSharp.dll", "", "ShipItemOakum"),
            new CanonicalScript(249,  "Assembly-CSharp.dll", "", "ShipItemBottle"),
            new CanonicalScript(308,  "Assembly-CSharp.dll", "", "CookableFoodSoup"),
            new CanonicalScript(382,  "Assembly-CSharp.dll", "", "Mug"),
            new CanonicalScript(514,  "Assembly-CSharp.dll", "", "SoupSpill"),
            new CanonicalScript(520,  "Assembly-CSharp.dll", "", "ShipItemElixir"),
            new CanonicalScript(728,  "Assembly-CSharp.dll", "", "PrefabsDirectory"),
            new CanonicalScript(848,  "Assembly-CSharp.dll", "", "ShipItemFood"),
            new CanonicalScript(911,  "Assembly-CSharp.dll", "", "ShipItemSoup"),
            new CanonicalScript(912,  "Assembly-CSharp.dll", "", "SaveablePrefab"),
            new CanonicalScript(950,  "Assembly-CSharp.dll", "", "CookableFoodKettle"),
            new CanonicalScript(990,  "Assembly-CSharp.dll", "", "ShipItemRandomElixir"),
            new CanonicalScript(1060, "Assembly-CSharp.dll", "", "FoodState"),
            new CanonicalScript(1150, "Assembly-CSharp.dll", "", "Good"),
            new CanonicalScript(1166, "Assembly-CSharp.dll", "", "ShipItemKettle"),
            new CanonicalScript(1185, "Assembly-CSharp.dll", "", "CookableFood"),
            new CanonicalScript(1266, "Assembly-CSharp.dll", "", "BottleDrinking"),
            new CanonicalScript(1338, "Assembly-CSharp.dll", "", "ShipItemFoldable"),
        };

        internal static SailwindBuildCapability Verify(string dataPath, MonoScriptTable table = null)
        {
            using (var stream = typeof(NativeGameplayAssets).Assembly.GetManifestResourceStream(Resource))
            using (var text = new StreamReader(stream ?? throw new InvalidDataException("Missing native prefab contract.")))
                return table != null ? Verify(dataPath, text, table) : Verify(dataPath, text);
        }

        internal static SailwindBuildCapability Verify(string path, TextReader manifest)
        {
            MonoScriptTable table;
            try { table = MonoScriptTable.Load(path); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is InvalidDataException || e is ArgumentException || e is OverflowException)
            { return SailwindBuildCapability.None; }
            return Verify(path, manifest, table);
        }

        internal static SailwindBuildCapability Verify(string path, TextReader manifest, MonoScriptTable table)
        {
            if (table == null) return SailwindBuildCapability.None;
            var rows = new List<Row>();
            string line;
            while ((line = manifest.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                if (line.Length > 8192 || rows.Count >= 128) throw UnitySerializedFile.Invalid();
                rows.Add(new Row(line));
            }

            var scripts = ScriptMap.Build(table);
            var accepted = Domains;
            foreach (var group in rows.GroupBy(r => r.File, StringComparer.Ordinal))
            {
                try
                {
                    var requested = new HashSet<long>();
                    bool isMetadata = group.Key == "globalgamemanagers.assets";
                    foreach (var row in group)
                    {
                        foreach (var id in row.Directory ? row.Ids.Take(1) : row.Ids)
                        {
                            if (!isMetadata) requested.Add(id);
                            else if (scripts.TryToActual(id, out long actual)) requested.Add(actual);
                        }
                    }
                    using (var file = File.OpenRead(Path.Combine(path, group.Key)))
                    {
                        var index = UnitySerializedFile.OpenByIds(file, requested);
                        foreach (var row in group)
                            if (!Matches(file, index, row, scripts)) accepted &= ~row.Domain;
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

        private static bool Matches(Stream file, UnitySerializedFile index, Row row, ScriptMap scripts)
        {
            if (index.Externals.Length < row.Externals.Length ||
                !row.Externals.SequenceEqual(index.Externals.Take(row.Externals.Length)))
                return false;

            bool isMetadata = row.File == "globalgamemanagers.assets";
            using (var b = new MemoryStream())
            using (var w = new BinaryWriter(b, Encoding.UTF8, true))
            using (var sha = SHA256.Create())
            {
                foreach (var id in row.Directory ? row.Ids.Take(1) : row.Ids)
                {
                    long actual = id;
                    if (isMetadata && !scripts.TryToActual(id, out actual)) return false;
                    if (!index.TryGetObject(actual, out var o)) return false;
                    w.Write(id);
                    w.Write(o.Layout.Class);
                    if (o.Layout.Script != null) w.Write(o.Layout.Script);
                    w.Write(o.Layout.Hash);
                    var raw = UnitySerializedFile.ReadRaw(file, o);
                    if (o.Layout.Class == UnitySerializedFile.ClassMonoBehaviour)
                    {
                        if (raw.Length < 28 || !BitConverter.IsLittleEndian) return false;
                        int scriptFileId = BitConverter.ToInt32(raw, 16);
                        if (!string.Equals(index.ExternalFileName(scriptFileId), "globalgamemanagers.assets",
                            StringComparison.OrdinalIgnoreCase))
                            return false;
                        long actualScript = BitConverter.ToInt64(raw, 20);
                        if (!scripts.TryToCanonical(actualScript, out long canonicalScript)) return false;
                        if (canonicalScript != actualScript) BitConverter.GetBytes(canonicalScript).CopyTo(raw, 20);
                    }
                    if (!row.Directory)
                    {
                        w.Write(raw.Length);
                        w.Write(raw);
                    }
                    else
                    {
                        if (o.Layout.Class != UnitySerializedFile.ClassMonoBehaviour || raw.Length < 36 || !BitConverter.IsLittleEndian)
                            return false;
                        int n = BitConverter.ToInt32(raw, 32);
                        if (n < 0 || n > 4096 || raw.Length < 36 + n * 12) return false;
                        w.Write(raw, 0, 32);
                        foreach (long slot in row.Ids.Skip(1))
                        {
                            if (slot < 0 || slot >= n) return false;
                            w.Write((int)slot);
                            w.Write(raw, 36 + (int)slot * 12, 12);
                        }
                    }
                    if (b.Length > 16 * 1024 * 1024) return false;
                }
                w.Flush();
                b.Position = 0;
                return string.Equals(BitConverter.ToString(sha.ComputeHash(b)).Replace("-", ""),
                    row.Hash, StringComparison.OrdinalIgnoreCase);
            }
        }

        private sealed class ScriptMap
        {
            private readonly Dictionary<long, long> _canonicalToActual = new Dictionary<long, long>();
            private readonly Dictionary<long, long> _actualToCanonical = new Dictionary<long, long>();

            internal static ScriptMap Build(MonoScriptTable table)
            {
                var map = new ScriptMap();
                foreach (var entry in CanonicalScripts)
                {
                    if (!table.TryResolve(entry.Key, out long actual)) continue;
                    if (map._actualToCanonical.ContainsKey(actual)) continue;
                    map._canonicalToActual[entry.CanonicalId] = actual;
                    map._actualToCanonical[actual] = entry.CanonicalId;
                }
                return map;
            }

            internal bool TryToActual(long canonicalId, out long actualId)
                => _canonicalToActual.TryGetValue(canonicalId, out actualId);

            internal bool TryToCanonical(long actualId, out long canonicalId)
                => _actualToCanonical.TryGetValue(actualId, out canonicalId);
        }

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
                    p[5].Length != 64) throw UnitySerializedFile.Invalid();
                Domain = p[0] == "Meals" ? SailwindBuildCapability.NativeConsumptionV1 :
                    p[0] == "Water" ? SailwindBuildCapability.NativeWater :
                    p[0] == "Caulk" ? SailwindBuildCapability.NativeCaulk :
                    p[0] == "Charts" ? SailwindBuildCapability.DeckCharts : throw UnitySerializedFile.Invalid();
                File = p[2];
                Directory = p[1] == "directory";
                Hash = p[5];
                Externals = p[3].Length == 0 ? new string[0] : p[3].Split(';');
                Ids = p[4].Split(',').Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                if (Ids.Length == 0 || Ids.Length > 2048 || (Directory && Ids.Length < 2))
                    throw UnitySerializedFile.Invalid();
            }
        }
    }
}
