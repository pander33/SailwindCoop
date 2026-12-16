using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // One immutable, operator-supplied catalog per world. Client registration never adds offers.
    internal sealed class WorldContentCatalog
    {
        internal const string FileName = "world-content.v1.json";
        internal const string PinKey = "world.content.v1.sha256";
        private const int MaxMods = 16, MaxProducts = 128, MaxOffers = 64;

        internal sealed class Product
        {
            internal string Key;
            internal ModPackage Mod;
            internal int Box, Unit, Capacity;
        }

        internal sealed class Offer
        {
            internal string Key;
            internal Product Product;
            internal int Port, Currency, Price, RestockMs;
            internal Vector3 Position;
            internal string StockKey => "world.content.v1.stock." + Product.Mod.Registration.ModId.ToString("x8", CultureInfo.InvariantCulture) + "." + Key;
        }

        internal sealed class ModPackage
        {
            internal ModRegistrationRecord Registration;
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
            return request.Op == 2 ? request.PrefabIndex == product.Box && request.ExpectedAmount <= product.Capacity :
                request.Op == 3 && request.PrefabIndex == product.Unit;
        }

        internal static WorldContentCatalog Read(string path, ItemCatalogService items)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 2 || info.Length > 256 * 1024 ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("World content catalog is missing, linked or too large.");
            byte[] raw = File.ReadAllBytes(path);
            var root = SimpleJson.ParseObject(new UTF8Encoding(false, true).GetString(raw));
            Require(Integer(root, "schema", 1, 1) == 1, "unsupported schema");
            var result = new WorldContentCatalog();
            using (var sha = SHA256.Create()) result.Digest = sha.ComputeHash(raw);
            var modRows = SimpleJson.GetObjectList(root, "mods");
            Require(modRows.Count > 0 && modRows.Count <= MaxMods, "invalid mod count");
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
                    int box = Integer(desc, "boxPrefab", ModConsumable.FirstWorldContentPrefab, short.MaxValue);
                    int unit = Integer(desc, "unitPrefab", ModConsumable.FirstWorldContentPrefab, short.MaxValue);
                    Require(box != unit && !result.Prefabs.ContainsKey(box) && !result.Prefabs.ContainsKey(unit) &&
                        !products.ContainsKey(key) && products.Count < MaxProducts && result.Prefabs.Count < 2 * MaxProducts &&
                        !items.TryGetItem(box, out _) && !items.TryGetItem(unit, out _),
                        "duplicate or reserved product key/prefab");
                    var item = new Product { Mod = package, Key = key, Box = box, Unit = unit,
                        Capacity = Integer(desc, "capacity", 1, ModConsumable.MaxWorldContentCapacity) };
                    products.Add(key, item);
                    result.Prefabs.Add(box, item);
                    result.Prefabs.Add(unit, item);
                }
                Require(products.Count > 0, "missing products");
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
                    var offer = new Offer { Key = key, Product = product, Position = pos, Port = portId,
                        Currency = Integer(desc, "currency", 0, 3), Price = Integer(desc, "price", 1, 10_000_000),
                        RestockMs = Integer(desc, "restockMs", 1000, ShopTakenMsg.RespawnMs) };
                    package.Offers.Add(key, offer);
                    result.Offers.Add(offer);
                }
                Require(package.Offers.Count > 0, "mod has no offers");
                var offerRows = new List<string>(package.Offers.Count);
                foreach (var offer in package.Offers.Values)
                    offerRows.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}:{4}:{5}", offer.Key,
                        offer.Product.Key, offer.Port, offer.Currency, offer.Price, offer.RestockMs));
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
