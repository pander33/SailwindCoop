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
    // item bindings from verify-vanilla-compass-shelves.py --check-bindings104
    // can produce an offer. This table is available in both hosting products.
    internal static class NativeCompassShelfBindings104
    {
        // Combined build-audit + normalized table fingerprint, verified by the extractor.
        internal const string SourcePin = "de242eb8a0261551cfe299c63f8afcc470a39f68454ade7846a16604120d5acb";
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
            using var sha = SHA256.Create();
            string actual = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(normalized.ToString())))
                .Replace("-", "").ToLowerInvariant();
            if (sites.Count == 0 || !string.Equals(actual, TablePin, StringComparison.Ordinal)) throw Invalid();
            Sites = sites.AsReadOnly();
        }

        internal static bool TryGet(ushort site, out Binding row) => Rows.TryGetValue(site, out row);
        private static InvalidDataException Invalid() => new InvalidDataException("Invalid 1.0.4 native compass shelf bindings.");
    }
}
