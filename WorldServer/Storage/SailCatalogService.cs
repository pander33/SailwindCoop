using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    public readonly struct SailCatalogEntry
    {
        public readonly int SailPrefabIndex;
        public readonly string Name;
        public readonly string Category;
        public readonly int PriceGold;
        public readonly int Region;

        public SailCatalogEntry(int sailPrefabIndex, string name, string category, int priceGold, int region)
        {
            SailPrefabIndex = sailPrefabIndex;
            Name = name ?? "";
            Category = string.IsNullOrWhiteSpace(category) ? "sail" : category;
            PriceGold = priceGold;
            Region = region;
        }
    }

    /// <summary>
    /// Data-driven catalog for custom sail prefabs loaded from optional
    /// <c>&lt;worldDir&gt;/sails-catalog.override.json</c>.
    /// </summary>
    public sealed class SailCatalogService
    {
        public const string OverrideFileName = "sails-catalog.override.json";
        private const long MaxOverrideBytes = 4L * 1024 * 1024;

        private readonly object _lock = new object();
        private readonly Dictionary<int, SailCatalogEntry> _entries = new Dictionary<int, SailCatalogEntry>();
        private readonly Action<string> _log;

        public string OverrideDigestHex { get; private set; } = "";

        public SailCatalogService(string worldDir = null, Action<string> log = null)
        {
            _log = log;
            if (!string.IsNullOrWhiteSpace(worldDir))
                TryLoadWorldOverride(Path.Combine(worldDir, OverrideFileName));
        }

        public int Count
        {
            get
            {
                lock (_lock) return _entries.Count;
            }
        }

        public bool TryGetSail(int sailPrefabIndex, out SailCatalogEntry entry)
        {
            lock (_lock) return _entries.TryGetValue(sailPrefabIndex, out entry);
        }

        public List<SailCatalogEntry> GetAllSails()
        {
            lock (_lock) return new List<SailCatalogEntry>(_entries.Values);
        }

        public void RegisterOrOverride(SailCatalogEntry entry)
        {
            if (entry.SailPrefabIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(entry), "SailPrefabIndex must be non-negative.");
            lock (_lock)
                _entries[entry.SailPrefabIndex] = entry;
        }

        private void TryLoadWorldOverride(string overridePath)
        {
            if (string.IsNullOrWhiteSpace(overridePath) || !File.Exists(overridePath))
                return;
            try
            {
                var info = new FileInfo(overridePath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    _log?.Invoke("[SailCatalog] Refused symlink/reparse override: " + overridePath);
                    return;
                }
                if (info.Length > MaxOverrideBytes)
                {
                    _log?.Invoke("[SailCatalog] Refused oversized override (" + info.Length + " bytes): " + overridePath);
                    return;
                }
                byte[] bytes = File.ReadAllBytes(overridePath);
                string json = Encoding.UTF8.GetString(bytes);
                if (!TryApplyJson(json, out int applied))
                {
                    _log?.Invoke("[SailCatalog] Ignored malformed sail override JSON: " + overridePath);
                    return;
                }
                OverrideDigestHex = CatalogOverrideGuard.ComputeSha256Hex(bytes);
                if (applied > 0)
                    _log?.Invoke("[SailCatalog] Loaded " + applied + " sail override(s) from " + overridePath);
            }
            catch (Exception ex)
            {
                _log?.Invoke("[SailCatalog] Failed to load " + overridePath + ": " + ex.Message);
            }
        }

        private bool TryApplyJson(string json, out int count)
        {
            count = 0;
            Dictionary<string, object> root = SimpleJson.ParseObject(json);
            if (root == null) return false;
            if (!root.TryGetValue("sails", out object rawSails) || !(rawSails is List<object> list))
                return false;

            lock (_lock)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (!(list[i] is Dictionary<string, object> obj)) continue;
                    int prefabIndex = SimpleJson.GetInt(obj, "sailPrefabIndex", SimpleJson.GetInt(obj, "prefabIndex", -1));
                    if (prefabIndex < 0) continue;

                    string name = SimpleJson.GetString(obj, "name", "Sail #" + prefabIndex);
                    if (name.Length > 96) name = name.Substring(0, 96);
                    string category = SimpleJson.GetString(obj, "category", "sail");
                    if (category.Length > 32) category = category.Substring(0, 32);
                    int priceGold = Math.Max(0, SimpleJson.GetInt(obj, "priceGold", 0));
                    int region = Math.Max(0, Math.Min(3, SimpleJson.GetInt(obj, "region", 0)));

                    _entries[prefabIndex] = new SailCatalogEntry(prefabIndex, name, category, priceGold, region);
                    count++;
                }
            }
            return true;
        }
    }
}
