using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts.Atomics;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // One immutable, operator-supplied catalog per world (schema v1 consumables + schema v2 items/cargo/shelf sites).
    // Client registration never adds offers.
    internal sealed partial class WorldContentCatalog
    {
        internal const string FileName = "world-content.v1.json";
        internal const string PinKey = "world.content.v1.sha256";
        internal const int MaxDocumentBytes = 256 * 1024;
        private const int MaxMods = 16, MaxProducts = 128, MaxOffers = 64;

        internal enum ProductKind : byte
        {
            ConsumableBox = 0,
            SingleItem = 1,
            Cargo = 2,
        }

        internal sealed class Product
        {
            internal string Key;
            internal ModPackage Mod;
            internal ProductKind Kind;
            internal int Box, Unit, Capacity;
            internal float Weight;
            internal bool StarterBelt;
            internal bool IsHeraldScroll => Mod.Registration.ModGuid == ModConsumable.HeraldContentGuid &&
                Key == ModConsumable.HeraldScrollKey;
            internal string Category = "misc";
        }

        internal sealed class Offer
        {
            internal string Key;
            internal Product Product;
            internal int Port, Currency, Price, RestockMs;
            internal int NativeSite = -1;
            internal Vector3 Position;
            internal string StockKey => "world.content.v1.stock." + Product.Mod.Registration.ModId.ToString("x8", CultureInfo.InvariantCulture) + "." + Key;
        }

        internal sealed class ModPackage
        {
            internal ModRegistrationRecord Registration;
            internal HeldItemRepair Repair;
            internal readonly Dictionary<string, Offer> Offers = new Dictionary<string, Offer>(StringComparer.Ordinal);

            internal bool Matches(ModRegistrationRecord row) =>
                row != null && row.ModId == Registration.ModId &&
                string.Equals(row.ModGuid, Registration.ModGuid, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(row.ModVersion, Registration.ModVersion, StringComparison.Ordinal) &&
                row.Requirement == ModRequirementPolicy.WorldCritical && row.SchemaVersion == Registration.SchemaVersion &&
                (row.Flags & ModConsumable.WorldContentRegistrationFlag) != 0 &&
                row.ConfigFingerprint == Registration.ConfigFingerprint && row.PrefabFingerprint == Registration.PrefabFingerprint;
        }

        internal readonly Dictionary<uint, ModPackage> Mods = new Dictionary<uint, ModPackage>();
        internal readonly Dictionary<int, Product> Prefabs = new Dictionary<int, Product>();
        internal readonly List<Offer> Offers = new List<Offer>();
        internal int SchemaVersion = 1;
        internal byte[] Digest;

        internal bool TryResolve(uint modId, ModConsumable.Request request, out Product product, out Offer offer)
        {
            product = null;
            offer = null;
            if (request == null || !Mods.TryGetValue(modId, out var mod) ||
                !Prefabs.TryGetValue(request.PrefabIndex, out product) || product.Mod != mod) return false;
            if (request.Op == 1)
                return mod.Offers.TryGetValue(request.OfferKey, out offer) && offer.Product == product &&
                    request.PrefabIndex == product.Box && request.ExpectedAmount == product.Capacity;
            if (product.Kind != ProductKind.ConsumableBox)
                return false;
            return request.Op == 2 ? request.PrefabIndex == product.Box && request.ExpectedAmount <= product.Capacity :
                request.Op == 3 && request.PrefabIndex == product.Unit;
        }

        /// <summary>
        /// Projects this WorldContent catalog into deterministic <see cref="AtomicProviderPack"/> definitions
        /// compatible with <see cref="AtomicCatalogManifestV1.Compile"/>.
        /// </summary>
        internal List<AtomicProviderPack> ToAtomicProviderPacks(string gameBuild = "1.0.5")
        {
            var packs = new List<AtomicProviderPack>(Mods.Count);
            var usedSites = new HashSet<int>();
            for (int i = 0; i < Offers.Count; i++)
                if (Offers[i].NativeSite >= 0) usedSites.Add(Offers[i].NativeSite);
            int syntheticSiteBase = 50000;
            foreach (ModPackage pkg in Mods.Values)
            {
                string owner = pkg.Registration.ModGuid;
                var items = new List<AtomicItemDefinition>();
                var seenPrefabs = new HashSet<int>();
                var itemKeyByProduct = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (Product prod in Prefabs.Values)
                {
                    if (prod.Mod != pkg || !seenPrefabs.Add(prod.Box)) continue;
                    string itemKey = owner + ":item." + prod.Key;
                    itemKeyByProduct[prod.Key] = itemKey;
                    items.Add(new AtomicItemDefinition(
                        itemKey,
                        revision: 1,
                        stateSchemaRevision: 1,
                        nativePrefab: prod.Box,
                        projectionKey: owner + ":projection." + prod.Kind.ToString().ToLowerInvariant()));
                }

                string ruleKey = owner + ":price.fixed";
                var rules = new[]
                {
                    new AtomicPriceRuleDefinition(ruleKey, revision: 1, AtomicPriceInputs.BaseValue),
                };

                var offers = new List<AtomicShelfOfferDefinition>(pkg.Offers.Count);
                foreach (Offer off in pkg.Offers.Values)
                {
                    if (!itemKeyByProduct.TryGetValue(off.Product.Key, out string itemKey)) continue;
                    int site;
                    if (off.NativeSite >= 0)
                    {
                        site = off.NativeSite;
                    }
                    else
                    {
                        while (usedSites.Contains(syntheticSiteBase)) syntheticSiteBase++;
                        site = syntheticSiteBase++;
                        usedSites.Add(site);
                    }
                    offers.Add(new AtomicShelfOfferDefinition(
                        owner + ":offer." + off.Key,
                        revision: 1,
                        itemKey: itemKey,
                        nativeSite: site,
                        basePriceRuleKey: ruleKey,
                        availableInputs: AtomicPriceInputs.BaseValue));
                }

                packs.Add(new AtomicProviderPack(
                    providerId: owner,
                    revision: Math.Max(1, (int)pkg.Registration.SchemaVersion),
                    gameBuild: gameBuild,
                    items: items.ToArray(),
                    offers: offers.ToArray(),
                    rules: rules));
            }
            return packs;
        }

        internal static WorldContentCatalog Read(string path, ItemCatalogService items)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 2 || info.Length > MaxDocumentBytes ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("World content catalog is missing, linked or too large.");
            return Parse(File.ReadAllBytes(path), items);
        }

        // Staging receives the exact immutable bytes verified against the local registration.
        // Do not reopen an untrusted authoring path between validation and genesis.
        internal static WorldContentCatalog Parse(byte[] raw, ItemCatalogService items)
        {
            if (raw == null || raw.Length < 2 || raw.Length > MaxDocumentBytes || items == null)
                throw new InvalidDataException("World content catalog is missing or too large.");
            var root = SimpleJson.ParseObject(new UTF8Encoding(false, true).GetString(raw));
            int schema = Integer(root, "schema", 1, 3);
            var result = new WorldContentCatalog { SchemaVersion = schema };
            using (var sha = SHA256.Create()) result.Digest = sha.ComputeHash(raw);
            var modRows = SimpleJson.GetObjectList(root, "mods");
            Require(modRows.Count > 0 && modRows.Count <= MaxMods, "invalid mod count");
            var usedNativeSites = new HashSet<int>();
            foreach (var row in modRows)
            {
                string guid = SimpleJson.GetString(row, "guid", "");
                string version = SimpleJson.GetString(row, "version", "");
                Require(ModIdHasher.IsValidModGuid(guid) && guid == guid.ToLowerInvariant() &&
                    guid != ModConsumable.ModGuid, "invalid or reserved GUID");
                Require(version.Length > 0 && version == ModIdHasher.SanitizeToken(version, ModIdHasher.MaxModVersionChars), "invalid version");
                uint modId = ModIdHasher.ComputeModId(guid);
                Require(modId != 0 && modId != ModConsumable.ModId && modId != ModIdHasher.SystemPeerDirectoryModId &&
                    !result.Mods.ContainsKey(modId), "duplicate/reserved mod ID");
                var package = new ModPackage
                {
                    Registration = new ModRegistrationRecord
                    {
                        ModGuid = guid, DisplayName = ModIdHasher.SanitizeToken(guid, ModIdHasher.MaxDisplayNameChars),
                        ModId = modId, ModVersion = version, SchemaVersion = (ushort)Integer(row, "schema", 1, ushort.MaxValue),
                        Requirement = ModRequirementPolicy.WorldCritical,
                        Flags = ModConsumable.WorldContentRegistrationFlag,
                        ConfigFingerprint = Fingerprint(row, "configFingerprint"),
                        PrefabFingerprint = Fingerprint(row, "prefabFingerprint"),
                    },
                };
                result.Mods.Add(modId, package);
                var products = new Dictionary<string, Product>(StringComparer.Ordinal);
                foreach (var desc in SimpleJson.GetObjectList(row, "products"))
                {
                    string key = Key(desc, "key");
                    ProductKind kind = ProductKind.ConsumableBox;
                    if (schema >= 2 && desc.ContainsKey("kind"))
                    {
                        string rawKind = SimpleJson.GetString(desc, "kind", "consumable").Trim().ToLowerInvariant();
                        if (rawKind == "consumable") kind = ProductKind.ConsumableBox;
                        else if (rawKind == "item") kind = ProductKind.SingleItem;
                        else if (rawKind == "cargo") kind = ProductKind.Cargo;
                        else Require(false, "unknown product kind '" + rawKind + "'");
                    }

                    int box = Integer(desc, "boxPrefab", ModConsumable.FirstWorldContentPrefab, short.MaxValue);
                    int unit = kind == ProductKind.ConsumableBox || desc.ContainsKey("unitPrefab")
                        ? Integer(desc, "unitPrefab", ModConsumable.FirstWorldContentPrefab, short.MaxValue)
                        : box;
                    bool distinctUnit = kind == ProductKind.ConsumableBox;
                    Require((!distinctUnit || box != unit) &&
                        !result.Prefabs.ContainsKey(box) && (!distinctUnit || !result.Prefabs.ContainsKey(unit)) &&
                        !products.ContainsKey(key) && products.Count < MaxProducts && result.Prefabs.Count < 2 * MaxProducts &&
                        !items.TryGetItem(box, out _) && (!distinctUnit || !items.TryGetItem(unit, out _)),
                        "duplicate or reserved product key/prefab");
                    int capacity = kind == ProductKind.SingleItem && !desc.ContainsKey("capacity")
                        ? 1
                        : Integer(desc, "capacity", 1, ModConsumable.MaxWorldContentCapacity);
                    bool starterBelt = false;
                    if (desc.TryGetValue("starterBelt", out var rawStarter))
                    {
                        Require(schema >= 3 && rawStarter is bool, "starterBelt requires a boolean in schema 3");
                        starterBelt = (bool)rawStarter;
                        Require(!starterBelt || kind == ProductKind.SingleItem && box == unit && capacity == 1,
                            "starterBelt requires one durable single-item prefab");
                    }
                    float weight = desc.ContainsKey("weight") ? Math.Max(0f, Number(desc, "weight")) : 0f;
                    string category = SimpleJson.GetString(desc, "category", kind == ProductKind.Cargo ? "cargo" : "misc");
                    if (category.Length > 32) category = category.Substring(0, 32);
                    var item = new Product
                    {
                        Mod = package,
                        Key = key,
                        Kind = kind,
                        Box = box,
                        Unit = unit,
                        Capacity = capacity,
                        Weight = weight,
                        Category = category,
                        StarterBelt = starterBelt,
                    };
                    products.Add(key, item);
                    result.Prefabs.Add(box, item);
                    if (unit != box) result.Prefabs.Add(unit, item);
                }
                Require(products.Count > 0, "missing products");
                if (schema == 3) package.Repair = ReadHeldItemRepair(row, products);
                var fingerprintRows = new List<string>(products.Count);
                foreach (var product in products.Values)
                    fingerprintRows.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}", product.Key,
                        product.Box, product.Unit, product.Capacity));
                Require(package.Registration.PrefabFingerprint == ModConsumable.WorldContentPrefabFingerprint(fingerprintRows),
                    "product fingerprint disagrees with catalog for " + guid);
                foreach (var desc in SimpleJson.GetObjectList(row, "offers"))
                {
                    string key = Key(desc, "key");
                    Require(!package.Offers.ContainsKey(key) && result.Offers.Count < MaxOffers, "duplicate offer/offer limit");
                    products.TryGetValue(Key(desc, "product"), out var product);
                    Require(product != null, "unknown offered product");
                    int portId = Integer(desc, "port", 0, short.MaxValue);
                    Require(WorldPortCatalog.TryGetPort(portId, out var port), "unknown port");
                    var pos = new Vector3(Number(desc, "x"), Number(desc, "y"), Number(desc, "z"));
                    Require((new Vector3(port.X, 0, port.Z) - pos).sqrMagnitude <= 450f * 450f, "shelf is not at its port");
                    foreach (var prior in result.Offers)
                        Require(prior.Product.Box != product.Box || (prior.Position - pos).sqrMagnitude >= 1f,
                            "ambiguous shelf for the same product");
                    int nativeSite = schema >= 2 && desc.ContainsKey("nativeSite")
                        ? Integer(desc, "nativeSite", 0, int.MaxValue)
                        : -1;
                    Require(nativeSite < 0 || usedNativeSites.Add(nativeSite), "duplicate nativeSite across world content offers");
                    var offer = new Offer { Key = key, Product = product, Position = pos, Port = portId,
                        Currency = Integer(desc, "currency", 0, 3), Price = Integer(desc, "price", 1, 10_000_000),
                        RestockMs = Integer(desc, "restockMs", 1000, ShopTakenMsg.RespawnMs),
                        NativeSite = nativeSite };
                    package.Offers.Add(key, offer);
                    result.Offers.Add(offer);
                }
                Require(package.Offers.Count > 0 || products.Values.Any(p => p.StarterBelt), "mod has no offers or starter belt items");
                var offerRows = new List<string>(package.Offers.Count);
                foreach (var offer in package.Offers.Values)
                    offerRows.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}:{4}:{5}", offer.Key,
                        offer.Product.Key, offer.Port, offer.Currency, offer.Price, offer.RestockMs));
                foreach (var product in products.Values)
                    if (product.StarterBelt) offerRows.Add("starter-belt:" + product.Key);
                if (package.Repair != null) offerRows.Add(package.Repair.FingerprintRow);
                Require(package.Registration.ConfigFingerprint == ModConsumable.WorldContentFingerprint(offerRows),
                    "offer fingerprint disagrees with catalog for " + guid);
            }
            return result;
        }

        private static string Key(Dictionary<string, object> row, string field)
        {
            string key = SimpleJson.GetString(row, field, "");
            Require(ModConsumable.IsWorldContentKey(key), "invalid key field " + field);
            return key;
        }

        private static uint Fingerprint(Dictionary<string, object> row, string field)
        {
            string raw = SimpleJson.GetString(row, field, "");
            uint.TryParse(raw, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint value);
            Require(raw.Length == 8 && value != 0, "invalid hex fingerprint " + field);
            return value;
        }

        private static int Integer(Dictionary<string, object> row, string field, int min, int max)
        {
            double value = ReadNumber(row, field);
            Require(value >= min && value <= max && value == Math.Truncate(value), "invalid integer " + field);
            return (int)value;
        }

        private static float Number(Dictionary<string, object> row, string field)
        {
            double value = ReadNumber(row, field);
            Require(value >= -1_000_000 && value <= 1_000_000, "invalid coordinate " + field);
            return (float)value;
        }

        private static double ReadNumber(Dictionary<string, object> row, string field)
        {
            if (!row.TryGetValue(field, out var value)) throw new InvalidDataException("Missing world content field " + field + ".");
            if (value is double d) return d;
            if (value is int i) return i;
            if (value is long l) return l;
            throw new InvalidDataException("Invalid world content number " + field + ".");
        }

        private static void Require(bool valid, string detail)
        {
            if (!valid) throw new InvalidDataException("World content catalog: " + detail + ".");
        }
    }
}
