using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    public readonly struct ItemCatalogEntry
    {
        public readonly int PrefabIndex;
        public readonly string Name;
        public readonly string Category;
        public readonly bool IsContainer;

        public ItemCatalogEntry(int prefabIndex, string name, string category, bool isContainer)
        {
            PrefabIndex = prefabIndex;
            Name = name ?? "";
            Category = string.IsNullOrWhiteSpace(category) ? "misc" : category;
            IsContainer = isContainer;
        }
    }

    /// <summary>
    /// Data-driven catalog of vanilla and custom Sailwind item prefabs.
    /// Loads canonical entries from embedded <c>WorldServer/Data/items-catalog.json</c>
    /// and optionally overlays <c>&lt;worldDir&gt;/items-catalog.override.json</c>.
    /// </summary>
    public sealed class ItemCatalogService
    {
        private const string EmbeddedResourceName = "SailwindCoop.WorldServer.Data.items-catalog.json";
        public const string OverrideFileName = "items-catalog.override.json";
        private const long MaxOverrideBytes = 4L * 1024 * 1024;

        private static readonly ItemCatalogService _defaultInstance = new ItemCatalogService(worldDir: null, log: null);
        public static ItemCatalogService Default => _defaultInstance;

        private readonly object _lock = new object();
        private readonly Dictionary<int, ItemCatalogEntry> _entries = new Dictionary<int, ItemCatalogEntry>();
        private readonly Action<string> _log;

        internal readonly HashSet<int> ExplicitPrefabs = new HashSet<int>();
        public string OverrideDigestHex { get; private set; } = "";

        public ItemCatalogService(string worldDir = null, Action<string> log = null)
        {
            _log = log;
            LoadEmbeddedDefaults();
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

        public bool TryGetItem(int prefabIndex, out ItemCatalogEntry entry)
        {
            lock (_lock) return _entries.TryGetValue(prefabIndex, out entry);
        }

        public int[] GetKnownPrefabIndices()
        {
            lock (_lock)
            {
                if (_entries.Count == 0) return Array.Empty<int>();
                var ids = new int[_entries.Count];
                int i = 0;
                foreach (int id in _entries.Keys)
                    ids[i++] = id;
                return ids;
            }
        }

        public string DescribeItem(int prefabIndex)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(prefabIndex, out ItemCatalogEntry entry) && !string.IsNullOrEmpty(entry.Name))
                    return entry.Name;
            }
            return "Prefab #" + prefabIndex;
        }

        public string GetCategory(int prefabIndex)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(prefabIndex, out ItemCatalogEntry entry) && !string.IsNullOrEmpty(entry.Category))
                    return entry.Category;
            }
            return "unknown";
        }

        public bool IsContainerPrefab(int prefabIndex)
        {
            lock (_lock)
            {
                return _entries.TryGetValue(prefabIndex, out ItemCatalogEntry entry) && entry.IsContainer;
            }
        }

        public void RegisterOrOverride(ItemCatalogEntry entry)
        {
            if (entry.PrefabIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(entry), "PrefabIndex must be non-negative.");
            lock (_lock)
                _entries[entry.PrefabIndex] = entry;
        }

        private void LoadEmbeddedDefaults()
        {
            var asm = typeof(ItemCatalogService).Assembly;
            string json;
            using (Stream stream = asm.GetManifestResourceStream(EmbeddedResourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("Missing embedded resource: " + EmbeddedResourceName);
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    json = reader.ReadToEnd();
            }
            ApplyJson(json, isOverride: false);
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
                    _log?.Invoke("[ItemCatalog] Refused symlink/reparse override: " + overridePath);
                    return;
                }
                if (info.Length > MaxOverrideBytes)
                {
                    _log?.Invoke("[ItemCatalog] Refused oversized override (" + info.Length + " bytes): " + overridePath);
                    return;
                }
                byte[] rawBytes = File.ReadAllBytes(overridePath);
                string json = Encoding.UTF8.GetString(rawBytes);
                int applied = ApplyJson(json, isOverride: true);
                OverrideDigestHex = CatalogOverrideGuard.ComputeSha256Hex(rawBytes);
                if (applied > 0)
                    _log?.Invoke("[ItemCatalog] Loaded " + applied + " item override(s) from " + overridePath);
            }
            catch (Exception ex)
            {
                _log?.Invoke("[ItemCatalog] Failed to load " + overridePath + ": " + ex.Message);
            }
        }

        private int ApplyJson(string json, bool isOverride)
        {
            Dictionary<string, object> root = SimpleJson.ParseObject(json);
            if (root == null) return 0;

            if (!root.TryGetValue("items", out object rawItems) || !(rawItems is List<object> list))
            {
                if (!isOverride)
                    throw new InvalidDataException("Embedded items-catalog.json is missing 'items' array.");
                return 0;
            }

            int count = 0;
            lock (_lock)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (!(list[i] is Dictionary<string, object> obj)) continue;
                    int prefabIndex = SimpleJson.GetInt(obj, "prefabIndex", -1);
                    if (prefabIndex < 0) continue;

                    bool hasExisting = _entries.TryGetValue(prefabIndex, out ItemCatalogEntry prev);
                    string name = obj.ContainsKey("name")
                        ? SimpleJson.GetString(obj, "name", hasExisting ? prev.Name : ("Prefab #" + prefabIndex))
                        : (hasExisting ? prev.Name : ("Prefab #" + prefabIndex));
                    if (name.Length > 96) name = name.Substring(0, 96);

                    string category = obj.ContainsKey("category")
                        ? SimpleJson.GetString(obj, "category", hasExisting ? prev.Category : "misc")
                        : (hasExisting ? prev.Category : "misc");
                    if (category.Length > 32) category = category.Substring(0, 32);

                    bool isContainer = obj.ContainsKey("isContainer")
                        ? SimpleJson.GetBool(obj, "isContainer", hasExisting && prev.IsContainer)
                        : (hasExisting && prev.IsContainer);

                    if (isOverride && prefabIndex > 0 && prefabIndex <= ushort.MaxValue) ExplicitPrefabs.Add(prefabIndex);
                    _entries[prefabIndex] = new ItemCatalogEntry(prefabIndex, name, category, isContainer);
                    count++;
                }
            }
            return count;
        }
    }
}
