using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.ModApi
{
    // Author only the existing, unambiguous no-offers/all-starters policy. The
    // rendering declaration is not permission to invent prices, shelves, recipes,
    // or a subset of starter grants. The registered configuration fingerprint
    // must describe exactly every generated starter row. No game types or file IO.
    internal static class HostThisGameContentCatalog
    {
        internal sealed class Product
        {
            internal readonly string Key;
            internal readonly int Box, Unit, Capacity;
            internal Product(string key, int box, int unit, int capacity)
            { Key = key; Box = box; Unit = unit; Capacity = capacity; }
        }

        internal sealed class Package
        {
            internal readonly string Guid, Version;
            internal readonly ushort Schema;
            internal readonly uint ConfigFingerprint, PrefabFingerprint;
            internal readonly Product[] Products;
            internal Package(string guid, string version, ushort schema, uint configFingerprint,
                uint prefabFingerprint, Product[] products)
            {
                Guid = guid; Version = version; Schema = schema;
                ConfigFingerprint = configFingerprint; PrefabFingerprint = prefabFingerprint;
                Products = products == null ? null : (Product[])products.Clone();
            }
        }

        // Flags are public registration input. A module which advertises World Content
        // without completing DeclareWorldContent must not disappear from the catalog.
        internal static void RequireAnnouncedPackages(ModRegistrationRecord[] registrations, uint[] bound)
        {
            if (registrations == null || bound == null) Refuse();
            var seen = new HashSet<uint>();
            var announced = new HashSet<uint>();
            var proven = new HashSet<uint>();
            foreach (var row in registrations)
            {
                if (row == null || row.ModId == 0 || !seen.Add(row.ModId)) Refuse();
                if ((row.Flags & ModConsumable.WorldContentRegistrationFlag) != 0) announced.Add(row.ModId);
            }
            foreach (uint id in bound)
                if (id == 0 || !proven.Add(id)) Refuse();
            if (!proven.SetEquals(announced))
                throw new InvalidDataException("A World Content mod advertises an incomplete or changed registration. Finish binding its exact templates before hosting.");
        }

        // The native loader indexes every retained savedPrefabs row; zero, negatives
        // and null rows are not deletion records in that list. Check each positive ID
        // against the actual loaded template, not a hardcoded vanilla/catalog range.
        internal static void RequireNativePrefabBindings(IEnumerable<int?> rows, Func<int, int?> resolve)
        {
            if (rows == null || resolve == null)
                throw new InvalidDataException("The native save has no verified item list.");
            var checkedIds = new HashSet<int>();
            foreach (int? row in rows)
            {
                if (!row.HasValue || row.Value <= 0)
                    throw new InvalidDataException("The native save contains an invalid retained item. Hosting was stopped without discarding it.");
                int id = row.Value;
                if (checkedIds.Add(id) && resolve(id) != id)
                    throw new InvalidDataException("The native item prefab " + id.ToString(CultureInfo.InvariantCulture) +
                        " is missing or bound to a different template. Load the exact mods before hosting.");
            }
        }

        internal static byte[] Build(Package[] packages)
        {
            if (packages == null) throw new ArgumentNullException(nameof(packages));
            if (packages.Length == 0) return null;
            if (packages.Length > 16 || packages.Any(p => p == null)) Refuse();

            var mods = new List<object>();
            var ids = new HashSet<uint>();
            var prefabs = new HashSet<int>();
            foreach (var package in packages.OrderBy(p => p.Guid, StringComparer.Ordinal))
            {
                if (!ModIdHasher.IsValidModGuid(package.Guid) || package.Guid != package.Guid.ToLowerInvariant() ||
                    string.IsNullOrEmpty(package.Version) || package.Version != ModIdHasher.SanitizeToken(package.Version, ModIdHasher.MaxModVersionChars) ||
                    package.Schema == 0 || package.ConfigFingerprint == 0 || package.PrefabFingerprint == 0 ||
                    package.Products == null || package.Products.Length == 0 || package.Products.Any(p => p == null)) Refuse();
                uint id = ModIdHasher.ComputeModId(package.Guid);
                if (id == 0 || id == ModConsumable.ModId || id == ModIdHasher.SystemPeerDirectoryModId ||
                    package.Guid == ModConsumable.ModGuid || !ids.Add(id)) Refuse();

                var keys = new HashSet<string>(StringComparer.Ordinal);
                var rows = new List<string>();
                var policy = new List<string>();
                var products = new List<object>();
                foreach (var product in package.Products.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!ModConsumable.IsWorldContentKey(product.Key) || !keys.Add(product.Key) ||
                        product.Box < ModConsumable.FirstWorldContentPrefab || product.Box > short.MaxValue ||
                        product.Unit != product.Box || product.Capacity != 1 || !prefabs.Add(product.Box) || prefabs.Count > 128)
                        Refuse();
                    rows.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}", product.Key,
                        product.Box, product.Unit, product.Capacity));
                    policy.Add("starter-belt:" + product.Key);
                    products.Add(new SortedDictionary<string, object>(StringComparer.Ordinal) {
                        ["kind"] = "item", ["key"] = product.Key, ["boxPrefab"] = product.Box,
                        ["unitPrefab"] = product.Unit, ["capacity"] = product.Capacity, ["starterBelt"] = true
                    });
                }
                if (ModConsumable.WorldContentPrefabFingerprint(rows) != package.PrefabFingerprint ||
                    ModConsumable.WorldContentFingerprint(policy) != package.ConfigFingerprint) Refuse();
                mods.Add(new SortedDictionary<string, object>(StringComparer.Ordinal) {
                    ["guid"] = package.Guid, ["version"] = package.Version, ["schema"] = (int)package.Schema,
                    ["configFingerprint"] = package.ConfigFingerprint.ToString("x8", CultureInfo.InvariantCulture),
                    ["prefabFingerprint"] = package.PrefabFingerprint.ToString("x8", CultureInfo.InvariantCulture),
                    ["products"] = products, ["offers"] = Array.Empty<object>()
                });
            }
            byte[] raw = new UTF8Encoding(false, true).GetBytes(SimpleJson.SerializeObject(
                new SortedDictionary<string, object>(StringComparer.Ordinal) { ["schema"] = 3, ["mods"] = mods }, pretty: false));
            // Exactly the same validation, vanilla prefab collision rules and digest as
            // the actual host's parser. Never return bytes only our authoring code accepts.
            var parsed = WorldContentCatalog.Parse(raw, ItemCatalogService.Default);
            if (parsed.Mods.Count != mods.Count || parsed.Prefabs.Count != prefabs.Count || parsed.Offers.Count != 0 ||
                parsed.Prefabs.Values.Any(p => !p.StarterBelt || p.Kind != WorldContentCatalog.ProductKind.SingleItem)) Refuse();
            return raw;
        }

        private static void Refuse() => throw new InvalidDataException(
            "The declared World Content policy cannot be hosted automatically. Its exact starter-only catalog is not verified; no items were changed.");
    }
}
