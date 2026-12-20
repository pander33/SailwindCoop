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
    // Geometry alone is not stock. Only the reviewed, build-pinned merchant and
    // item bindings from verify-vanilla-compass-shelves.py --check-shelf-contract
    // can produce an offer. This table is available in both hosting products.
    internal static class NativeCompassShelfBindings104
    {
        // Combined build-audit + normalized table fingerprint, verified by the extractor.
        internal const string SourcePin = "de242eb8a0261551cfe299c63f8afcc470a39f68454ade7846a16604120d5acb";
        // Unlike SourcePin (the historical 1.0.4 audit), this commits to the shop
        // geometry, compiled merchant rows and inspected native commerce methods,
        // not an unrelated Unity or Steam version. Never infer it from a version.
        internal static readonly string ContractPin;
        private const string TablePin = "b68aba4d89a9f14d287c8308441bc5e5a4622b6ab81485d1b0716d55da9d4dfe";
        internal const string PriceRule = "vanilla:shelf-price";
        private const string Header = "site,scene,spawner,area,keeper,regionScene,region,prefab,port,currency,baseValue,multiplier,qx,qy,qz,qw,sceneName";

        internal sealed class Binding
        {
            internal readonly ushort Site;
            internal readonly int SceneIndex, Spawner, ShopArea, Keeper, RegionScene, Region, Prefab, Port, Currency, BaseValue;
            internal readonly float Multiplier;
            internal readonly Quaternion Rotation;
            internal readonly string Scene, ItemKey, OfferKey;

            internal Binding(string line)
            {
                string[] c = line.Split(',');
                if (c.Length != 17) throw Invalid();
                var culture = CultureInfo.InvariantCulture;
                int I(int column) => int.Parse(c[column], NumberStyles.None, culture);
                float F(int column) => float.Parse(c[column], NumberStyles.Float, culture);
                Site = checked((ushort)I(0)); SceneIndex = I(1); Spawner = I(2); ShopArea = I(3);
                Keeper = I(4); RegionScene = I(5); Region = I(6); Prefab = I(7); Port = I(8);
                Currency = I(9); BaseValue = I(10); Multiplier = F(11);
                Rotation = new Quaternion(F(12), F(13), F(14), F(15)); Scene = c[16];
                ItemKey = Prefab == 80 ? "vanilla:compass-a" : Prefab == 82 ? "vanilla:compass-m" : null;
                OfferKey = "vanilla:shelf-" + Site.ToString(culture);
                if (Site == 0 || SceneIndex <= 0 || Spawner <= 0 || ShopArea <= 0 || Keeper <= 0 ||
                    RegionScene <= 0 || Region <= 0 || ItemKey == null || Currency > 3 || Port > ushort.MaxValue ||
                    string.IsNullOrWhiteSpace(Scene) || !NativeShelfOffer.ValidPose(default, Rotation) ||
                    !NativeShelfVanillaPrice104.TryPrice(BaseValue, Multiplier, 0, 1, out int nominal) || nominal < 1)
                    throw Invalid();
            }

            // The six audited native spawners are daytime only, with unfilled
            // compass condition/amount; neither policy applies to other families.
            internal NativeShelfOffer Resolve(Vector3 anchor, int reputation, float fx)
            {
                if (!NativeShelfVanillaPrice104.TryPrice(BaseValue, Multiplier, reputation, fx, out int coins) || coins <= 0)
                    return null;
                return new NativeShelfOffer(Site, Port, Prefab, Currency, coins, anchor, Rotation, Scene,
                    0f, 0f, dayOnly: true, reputation: reputation, fx: fx);
            }
        }

        private static readonly Dictionary<ushort, Binding> Rows = new Dictionary<ushort, Binding>();
        internal static readonly IReadOnlyList<ushort> Sites;

        static NativeCompassShelfBindings104()
        {
            var sites = new List<ushort>();
            using var stream = typeof(NativeCompassShelfBindings104).Assembly.GetManifestResourceStream(
                "SailwindCoop.WorldServer.Data.vanilla-compass-shelf-offers-27491577.csv") ?? throw Invalid();
            using var reader = new StreamReader(stream);
            if (reader.ReadLine() != Header) throw Invalid();
            var normalized = new StringBuilder(Header).Append('\n');
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                normalized.Append(line).Append('\n');
                var row = new Binding(line);
                if (sites.Count > 0 && row.Site <= sites[sites.Count - 1]) throw Invalid();
                Rows.Add(row.Site, row);
                sites.Add(row.Site);
            }
            string actual = Hash(normalized.ToString());
            if (sites.Count == 0 || !string.Equals(actual, TablePin, StringComparison.Ordinal)) throw Invalid();
            // The domain consumes its site's pose from a separate geometry index.
            // Never quote from a differently packaged index under an unchanged
            // merchant-table pin; a mismatch suppresses this pilot only.
            string spec = ResourceText("vanilla-compass-shelf-contract-v1.txt");
            string geometry = ResourceText("vanilla-shelves.csv");
            ContractPin = VerifyPackagedContract(spec, actual, geometry);
            if (ContractPin == null) { Rows.Clear(); sites.Clear(); }
            Sites = sites.AsReadOnly();
        }

        internal static string VerifyPackagedContract(string spec, string actualRows, string geometry)
        {
            var fields = spec?.Split('\n');
            if (fields?.Length != 5 || fields[0] != "compass-shelf-contract-v1" || fields[4] != "" ||
                !AtomicCatalogManifestV1.ValidPin(fields[3]) || fields[2] != actualRows ||
                geometry == null || fields[1] != Hash(geometry)) return null;
            return Hash(spec);
        }

        private static string ResourceText(string name)
        {
            using var stream = typeof(NativeCompassShelfBindings104).Assembly.GetManifestResourceStream(
                "SailwindCoop.WorldServer.Data." + name);
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Replace("\r\n", "\n");
        }

        private static string Hash(string text)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }

        internal static bool TryGet(ushort site, out Binding row) => Rows.TryGetValue(site, out row);
        private static InvalidDataException Invalid() => new InvalidDataException("Invalid native compass shelf bindings.");
    }
}
