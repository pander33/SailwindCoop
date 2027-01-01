using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    public readonly struct VesselCatalogEntry
    {
        public readonly int SceneIndex;
        public readonly string Name;
        public readonly int Region;
        public readonly bool IsStarter;
        public readonly bool IsPurchasable;
        public readonly bool IsHouse;
        public readonly int PriceGold;
        public readonly int MinPriceGold;
        public readonly float SellRefundRatio;
        public readonly float AnchorageClearanceMeters;

        public VesselCatalogEntry(
            int sceneIndex,
            string name,
            int region,
            bool isStarter,
            bool isPurchasable,
            bool isHouse,
            int priceGold,
            int minPriceGold,
            float sellRefundRatio,
            float anchorageClearanceMeters)
        {
            SceneIndex = sceneIndex;
            Name = name ?? "";
            Region = region;
            IsStarter = isStarter;
            IsPurchasable = isPurchasable;
            IsHouse = isHouse;
            PriceGold = priceGold;
            MinPriceGold = minPriceGold;
            SellRefundRatio = sellRefundRatio;
            AnchorageClearanceMeters = anchorageClearanceMeters;
        }
    }

    /// <summary>
    /// Data-driven catalog of vanilla and custom Sailwind vessels and houses.
    /// Loads canonical entries from embedded <c>WorldServer/Data/vessels-catalog.json</c>
    /// and optionally overlays <c>&lt;worldDir&gt;/vessels-catalog.override.json</c>
    /// using the exact same JSON schema.
    /// </summary>
    public sealed class VesselCatalogService
    {
        private const string EmbeddedResourceName = "SailwindCoop.WorldServer.Data.vessels-catalog.json";
        public const string OverrideFileName = "vessels-catalog.override.json";

        private static readonly VesselCatalogService _defaultInstance = new VesselCatalogService(worldDir: null, log: null);
        public static VesselCatalogService Default => _defaultInstance;

        private readonly object _lock = new object();
        private readonly Dictionary<int, VesselCatalogEntry> _entries = new Dictionary<int, VesselCatalogEntry>();
        // Keep reserved/legacy hull identities in _entries without admitting new purchases.
        private readonly HashSet<int> _saleBlocked = new HashSet<int>();
        // Ships of known mods: name and size only. The seller sets the price, so they stay out of _entries.
        private readonly Dictionary<int, KeyValuePair<string, float>> _modHulls = new Dictionary<int, KeyValuePair<string, float>>();
        private readonly Action<string> _log;

        public string OverrideDigestHex { get; private set; } = "";

        private int _defaultShipPriceGold = 2500;
        private int _defaultHouseMinPriceGold = 5000;
        private float _defaultSellRefundRatio = 0.5f;
        private float _defaultAnchorageClearanceMeters = 18f;

        public VesselCatalogService(string worldDir = null, Action<string> log = null)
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

        public bool TryGetVessel(int sceneIndex, out VesselCatalogEntry entry)
        {
            lock (_lock) return _entries.TryGetValue(sceneIndex, out entry);
        }

        public List<VesselCatalogEntry> GetAllVessels()
        {
            lock (_lock) return new List<VesselCatalogEntry>(_entries.Values);
        }

        public bool IsHouseSceneIndex(ushort sceneIndex)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(sceneIndex, out VesselCatalogEntry entry))
                    return entry.IsHouse;
                return false;
            }
        }

        public bool IsPurchasableShipSceneIndex(ushort sceneIndex)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(sceneIndex, out VesselCatalogEntry entry))
                    return !entry.IsHouse && entry.IsPurchasable;
                return false;
            }
        }

        // A ship that a mod adds is in no catalogue and can be bought. An entry can still close the sale.
        public bool CanBuyShipSceneIndex(ushort sceneIndex)
        {
            if (sceneIndex == 0 || sceneIndex >= WorldDatabase.FirstClonedBoatIndex) return false;
            lock (_lock)
                return !_entries.TryGetValue(sceneIndex, out VesselCatalogEntry entry) ||
                       (!entry.IsHouse && entry.IsPurchasable && !_saleBlocked.Contains(sceneIndex));
        }

        public bool IsStarterHullPrefab(int prefabIndex)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(prefabIndex, out VesselCatalogEntry entry))
                    return !entry.IsHouse && entry.IsStarter;
                return false;
            }
        }

        public string DescribeHull(int sceneIndex)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(sceneIndex, out VesselCatalogEntry entry) && !string.IsNullOrEmpty(entry.Name))
                    return entry.Name;
                return DefaultName(sceneIndex);
            }
        }

        // Keep the historical signature for callers; price fallbacks come from the server only.
        public int GetShipGoldPrice(int sceneIndex, int expectedFallback = 2500)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(sceneIndex, out VesselCatalogEntry entry) && !entry.IsHouse && entry.PriceGold > 0)
                    return entry.PriceGold;
                return _defaultShipPriceGold;
            }
        }

        public int GetHouseGoldPrice(int sceneIndex, int expectedFallback = 5000)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(sceneIndex, out VesselCatalogEntry entry) && entry.IsHouse)
                {
                    if (entry.PriceGold > 0)
                        return entry.PriceGold;
                    int minPrice = entry.MinPriceGold > 0 ? entry.MinPriceGold : _defaultHouseMinPriceGold;
                    return minPrice;
                }
                return _defaultHouseMinPriceGold;
            }
        }

        public int GetSellRefundGold(int prefabIndex, int recordedPurchasePriceGold)
        {
            float ratio;
            int full;
            lock (_lock)
            {
                ratio = _defaultSellRefundRatio;
                if (_entries.TryGetValue(prefabIndex, out VesselCatalogEntry entry))
                {
                    if (entry.SellRefundRatio >= 0f && entry.SellRefundRatio <= 1f && !float.IsNaN(entry.SellRefundRatio))
                        ratio = entry.SellRefundRatio;
                    full = recordedPurchasePriceGold > 0
                        ? recordedPurchasePriceGold
                        : (entry.PriceGold > 0 ? entry.PriceGold : _defaultShipPriceGold);
                }
                else
                {
                    full = recordedPurchasePriceGold > 0 ? recordedPurchasePriceGold : _defaultShipPriceGold;
                }
            }
            if (full <= 0) return 0;
            return Math.Max(0, (int)(full * ratio));
        }

        public float GetHullAnchorageClearance(int prefabIndex)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(prefabIndex, out VesselCatalogEntry entry) &&
                    entry.AnchorageClearanceMeters > 0f &&
                    !float.IsNaN(entry.AnchorageClearanceMeters) &&
                    !float.IsInfinity(entry.AnchorageClearanceMeters))
                {
                    return entry.AnchorageClearanceMeters;
                }
                return DefaultClearance(prefabIndex);
            }
        }

        private string DefaultName(int sceneIndex)
            => _modHulls.TryGetValue(sceneIndex, out var hull) ? hull.Key : "Boat #" + sceneIndex;

        private float DefaultClearance(int sceneIndex)
            => _modHulls.TryGetValue(sceneIndex, out var hull) ? hull.Value : _defaultAnchorageClearanceMeters;

        public void RegisterOrOverride(VesselCatalogEntry entry)
        {
            if (entry.SceneIndex <= 0 || entry.SceneIndex > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(entry), "SceneIndex must be in 1..65535.");
            lock (_lock)
            {
                _entries[entry.SceneIndex] = entry;
                // Explicit runtime registration is an operator/plugin-owned catalogue decision.
                _saleBlocked.Remove(entry.SceneIndex);
            }
        }

        private void LoadEmbeddedDefaults()
        {
            var asm = typeof(VesselCatalogService).Assembly;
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
                    _log?.Invoke("[VesselCatalog] Refused symlink/reparse override: " + overridePath);
                    return;
                }
                if (info.Length > 4L * 1024 * 1024)
                {
                    _log?.Invoke("[VesselCatalog] Refused oversized override: " + overridePath);
                    return;
                }
                byte[] rawBytes = File.ReadAllBytes(overridePath);
                string json = Encoding.UTF8.GetString(rawBytes);
                int applied = ApplyJson(json, isOverride: true);
                OverrideDigestHex = CatalogOverrideGuard.ComputeSha256Hex(rawBytes);
                _log?.Invoke("[VesselCatalog] Loaded " + applied + " vessel override(s) from " + overridePath);
            }
            catch (Exception ex)
            {
                _log?.Invoke("[VesselCatalog] Failed to load " + overridePath + ": " + ex.Message);
            }
        }

        private int ApplyJson(string json, bool isOverride)
        {
            Dictionary<string, object> root = SimpleJson.ParseObject(json);
            if (root == null) return 0;

            lock (_lock)
            {
                if (root.TryGetValue("defaults", out object defRaw) && defRaw is Dictionary<string, object> defObj)
                {
                    int shipDef = SimpleJson.GetInt(defObj, "defaultShipPriceGold", _defaultShipPriceGold);
                    if (shipDef > 0) _defaultShipPriceGold = shipDef;
                    int houseDef = SimpleJson.GetInt(defObj, "defaultHouseMinPriceGold", _defaultHouseMinPriceGold);
                    if (houseDef > 0) _defaultHouseMinPriceGold = houseDef;
                    float refundDef = ReadFloat(defObj, "defaultSellRefundRatio", _defaultSellRefundRatio);
                    if (refundDef >= 0f && refundDef <= 1f && !float.IsNaN(refundDef))
                        _defaultSellRefundRatio = refundDef;
                    float clearDef = ReadFloat(defObj, "defaultAnchorageClearanceMeters", _defaultAnchorageClearanceMeters);
                    if (clearDef >= 8f && clearDef <= 120f && !float.IsNaN(clearDef))
                        _defaultAnchorageClearanceMeters = clearDef;
                }

                if (root.TryGetValue("modHulls", out object hullsRaw) && hullsRaw is List<object> hulls)
                    foreach (object raw in hulls)
                        if (raw is Dictionary<string, object> hull)
                            _modHulls[SimpleJson.GetInt(hull, "sceneIndex", 0)] = new KeyValuePair<string, float>(
                                SimpleJson.GetString(hull, "name", ""),
                                ClampClearance(ReadFloat(hull, "anchorageClearanceMeters", 0f), _defaultAnchorageClearanceMeters));

                if (!root.TryGetValue("vessels", out object vesselsRaw) || !(vesselsRaw is List<object> list))
                {
                    if (!isOverride)
                        throw new InvalidDataException("Embedded vessels-catalog.json is missing 'vessels' array.");
                    return 0;
                }

                int count = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    if (!(list[i] is Dictionary<string, object> obj)) continue;
                    int sceneIndex = SimpleJson.GetInt(obj, "sceneIndex", -1);
                    if (sceneIndex <= 0 || sceneIndex > ushort.MaxValue) continue;

                    bool hasExisting = _entries.TryGetValue(sceneIndex, out VesselCatalogEntry prev);
                    string name = obj.ContainsKey("name")
                        ? SimpleJson.GetString(obj, "name", hasExisting ? prev.Name : DefaultName(sceneIndex))
                        : (hasExisting ? prev.Name : DefaultName(sceneIndex));
                    int region = obj.ContainsKey("region")
                        ? SimpleJson.GetInt(obj, "region", hasExisting ? prev.Region : 0)
                        : (hasExisting ? prev.Region : 0);
                    bool isStarter = obj.ContainsKey("isStarter")
                        ? SimpleJson.GetBool(obj, "isStarter", hasExisting && prev.IsStarter)
                        : (hasExisting && prev.IsStarter);
                    bool isHouse = obj.ContainsKey("isHouse")
                        ? SimpleJson.GetBool(obj, "isHouse", hasExisting && prev.IsHouse)
                        : (hasExisting && prev.IsHouse);
                    bool isPurchasable = obj.ContainsKey("isPurchasable")
                        ? SimpleJson.GetBool(obj, "isPurchasable", hasExisting ? prev.IsPurchasable : !isHouse)
                        : (hasExisting ? prev.IsPurchasable : !isHouse);
                    int priceGold = obj.ContainsKey("priceGold")
                        ? Math.Max(0, SimpleJson.GetInt(obj, "priceGold", hasExisting ? prev.PriceGold : 0))
                        : (hasExisting ? prev.PriceGold : (isHouse ? 0 : _defaultShipPriceGold));
                    int minPriceGold = obj.ContainsKey("minPriceGold")
                        ? Math.Max(0, SimpleJson.GetInt(obj, "minPriceGold", hasExisting ? prev.MinPriceGold : _defaultHouseMinPriceGold))
                        : (hasExisting ? prev.MinPriceGold : (isHouse ? _defaultHouseMinPriceGold : 0));
                    if (isOverride && isHouse && obj.ContainsKey("minPriceGold") && !obj.ContainsKey("priceGold"))
                        priceGold = Math.Max(priceGold, minPriceGold);
                    if (obj.ContainsKey("allowNewPurchases"))
                    {
                        if (SimpleJson.GetBool(obj, "allowNewPurchases", !_saleBlocked.Contains(sceneIndex)))
                            _saleBlocked.Remove(sceneIndex);
                        else _saleBlocked.Add(sceneIndex);
                    }
                    float sellRefundRatio = obj.ContainsKey("sellRefundRatio")
                        ? ClampRatio(ReadFloat(obj, "sellRefundRatio", hasExisting ? prev.SellRefundRatio : _defaultSellRefundRatio), _defaultSellRefundRatio)
                        : (hasExisting ? prev.SellRefundRatio : _defaultSellRefundRatio);
                    float clearance = obj.ContainsKey("anchorageClearanceMeters")
                        ? ClampClearance(ReadFloat(obj, "anchorageClearanceMeters", hasExisting ? prev.AnchorageClearanceMeters : DefaultClearance(sceneIndex)), _defaultAnchorageClearanceMeters)
                        : (hasExisting ? prev.AnchorageClearanceMeters : DefaultClearance(sceneIndex));

                    _entries[sceneIndex] = new VesselCatalogEntry(
                        sceneIndex,
                        name,
                        region,
                        isStarter,
                        isPurchasable,
                        isHouse,
                        priceGold,
                        minPriceGold,
                        sellRefundRatio,
                        clearance);
                    count++;
                }
                return count;
            }
        }

        private static float ReadFloat(Dictionary<string, object> obj, string key, float fallback)
        {
            if (obj == null || !obj.TryGetValue(key, out object raw) || raw == null)
                return fallback;
            if (raw is double d) return (float)d;
            if (raw is float f) return f;
            if (raw is long l) return l;
            if (raw is int i) return i;
            return fallback;
        }

        private static float ClampRatio(float val, float fallback)
            => float.IsNaN(val) || float.IsInfinity(val) || val < 0f || val > 1f ? fallback : val;

        private static float ClampClearance(float val, float fallback)
            => float.IsNaN(val) || float.IsInfinity(val) || val < 8f || val > 120f ? fallback : val;
    }
}
