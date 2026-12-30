using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Installed-game assets are exported offline by the operator and pinned at
    // activation. No seed data or client quotes are accepted as a pricing source.
    internal sealed class CargoTradeCatalog
    {
        internal const string PinKey = "cargo.v1.catalog";
        internal const string FileName = "cargo-market-v1.json";
        public string Digest;
        public string GameBuild;
        public string GameVersion;
        internal bool LiveWarehouse;
        public double[] Rates;
        internal CargoPriceGridProvider PriceGrid;
        internal CargoCreditSchedule Credit;
        public readonly Dictionary<int, Port> Ports = new Dictionary<int, Port>();

        internal sealed class Good
        {
            public int Id, Prefab;
            public float Production, PurchaseLimit, BasePrice, Variation, Health, Amount, MinHealth, MinAmount;
            public bool CanBuy;
            internal CargoPriceGridProvider.PriceSteps PriceGrid;
        }

        internal sealed class Port
        {
            public int Id;
            public int ReferenceReputation = -1;
            public byte Currency;
            public Vector3 Anchor, Warehouse, Spawn, TriggerCenter, TriggerHalfSize;
            public Quaternion Rotation;
            public float Rate, PriceCap, Positive, Negative;
            internal bool AllowsConversion;
            private bool _converted;

            // Never mutate the shared profile or infer a price from a client display.
            internal Port ForPayment(byte currency, float rate)
            {
                var priced = (Port)MemberwiseClone();
                priced.Currency = currency;
                priced.Rate = rate;
                priced._converted = Currency != currency;
                return priced;
            }
            public readonly Dictionary<int, Good> Goods = new Dictionary<int, Good>();
            public readonly Dictionary<int, Good> ByPrefab = new Dictionary<int, Good>();
            public bool TryGoodForPrefab(int prefab, out Good value) => ByPrefab.TryGetValue(prefab, out value);

            public bool ContainsSaleCargo(Vector3 position)
            {
                if ((Warehouse - position).sqrMagnitude > 20f * 20f) return false;
                Vector3 p = WorldPortCatalog.InverseOrIdentity(Rotation) * (position - TriggerCenter);
                const float networkTolerance = 0.1f;
                return Math.Abs(p.x) <= TriggerHalfSize.x + networkTolerance &&
                    Math.Abs(p.y) <= TriggerHalfSize.y + networkTolerance &&
                    Math.Abs(p.z) <= TriggerHalfSize.z + networkTolerance;
            }

            public bool TryPrice(Good good, float supply, bool buy, out int price)
            {
                price = 0;
                if (good.PriceGrid != null) return good.PriceGrid.CanTrade(supply, buy, out price);
                if (!IsFinite(supply) || Math.Abs(supply) > 1_000_000f) return false;
                float norm = supply >= 0f
                    ? Clamp01((supply - PriceCap) / -PriceCap)
                    : Clamp01((supply + PriceCap) / PriceCap);
                float sign = supply >= 0 ? 1f : -1f;
                float factor = (supply >= 0 ? Positive : Negative) * good.Variation * 1.15f;
                float raw = good.BasePrice - good.BasePrice * factor * sign * (1f - norm * norm);
                if (!IsFinite(raw) || raw < 0 || raw > 100_000_000f) return false;
                float rounded = (float)Math.Round(raw, MidpointRounding.ToEven);
                float spread = 0.005f + (0.0001f - 0.005f) * Clamp01((rounded - 1000f) / 29000f);
                float adjusted = rounded * (buy ? 1f + spread : 1f - spread);
                float unitPrice = (float)Math.Round(adjusted, MidpointRounding.ToEven);
                float localized = unitPrice * Rate;
                if (!IsFinite(localized) || localized < 0f || localized > 100_000_000f) return false;
                price = !_converted ? (int)Math.Round(localized, MidpointRounding.ToEven) :
                    buy ? (int)Math.Ceiling(localized * (1f + VanillaExchange.Fee)) :
                    (int)Math.Floor(localized * (1f - VanillaExchange.Fee));
                return true;
            }
        }

        public static CargoTradeCatalog Read(string path)
        {
            if (!File.Exists(path)) throw new InvalidDataException("Cargo trading requires " + FileName + ".");
            long length = new FileInfo(path).Length;
            if (length <= 0 || length > 4 * 1024 * 1024) throw new InvalidDataException("Cargo catalog size is invalid.");
            byte[] raw = File.ReadAllBytes(path);
            var root = SimpleJson.ParseObject(new UTF8Encoding(false, true).GetString(raw));
            if (SimpleJson.GetInt(root, "Format", -1) != 1)
                throw new InvalidDataException("Unsupported cargo catalog format.");
            string build = SimpleJson.GetString(root, "GameBuild", "");
            string gameVersion = SimpleJson.GetString(root, "GameVersion", "");
            string assemblyHash = SimpleJson.GetString(root, "AssemblySha256", "");
            if (build.Length == 0 || gameVersion.Length == 0 || assemblyHash.Length != 64 || !IsHex(assemblyHash))
                throw new InvalidDataException("Cargo catalog lacks the game build and assembly provenance.");
            var result = new CargoTradeCatalog { GameBuild = build, GameVersion = gameVersion };
            if (root.TryGetValue("Provider", out var descriptor)) result.PriceGrid = CargoPriceGridProvider.Read(descriptor);
            if (result.PriceGrid?.NativeQuotes == true)
            {
                var game = SailwindBuildProfile.FindCatalog(gameVersion, build, assemblyHash);
                if (result.PriceGrid.Witnessed107)
                {
                    if (game?.AssemblySha256 != SailwindBuildProfile.Assembly107)
                        throw new InvalidDataException("Witnessed native quotes require the exact Sailwind 1.0.7 market data.");
                }
                else if (game?.Supports(SailwindBuildCapability.EconomyNativeQuotes) != true)
                    throw new InvalidDataException("Native quotes require Sailwind 1.0.2 (build 27229928).");
            }
            using (var sha = SHA256.Create()) result.Digest = IdentityCrypto.ToHex(sha.ComputeHash(raw));
            float cap = RequiredNumber(root, "PriceCap", 0.001f, 100000f);
            float positive = RequiredNumber(root, "PositivePriceMult", 0f, 10f);
            float negative = RequiredNumber(root, "NegativePriceMult", 0f, 10f);
            var fx = new List<float>(4);
            var nativeFx = result.PriceGrid?.NativeQuotes == true ? new List<double>(4) : null;
            if (!(root.TryGetValue("FX", out var exchange) && exchange is System.Collections.IEnumerable rates && !(exchange is string)))
                throw new InvalidDataException("Cargo catalog needs four local currency rates.");
            foreach (var rate in rates)
            {
                fx.Add(RequiredNumber(rate, "FX", 0.00001f, 10000f));
                if (nativeFx != null) nativeFx.Add(rate is double d ? d : (double)(long)rate);
            }
            if (fx.Count != 4) throw new InvalidDataException("Cargo catalog needs four local currency rates.");
            // Native EO credit reserves in Double smooth FX, not in the
            // widened Single values used by the legacy price-grid provider.
            result.Rates = nativeFx?.ToArray() ?? fx.ConvertAll(x => (double)x).ToArray();
            foreach (var row in SimpleJson.GetObjectList(root, "Ports"))
            {
                int id = SimpleJson.GetInt(row, "PortId", -1);
                int currency = SimpleJson.GetInt(row, "Currency", -1);
                if (currency < 0 || currency > (result.PriceGrid == null ? 3 : 2) ||
                    !WorldPortCatalog.TryGetPort(id, out var island) ||
                    result.Ports.ContainsKey(id))
                    throw new InvalidDataException("Invalid or duplicate cargo port.");
                var anchor = ReadVec(row, "");
                var warehouse = ReadVec(row, "Warehouse");
                var spawn = ReadVec(row, "Spawn");
                var trigger = ReadVec(row, "Trigger");
                var halfSize = new Vector3(RequiredNumber(row, "TriggerSizeX", 0.1f, 160f) * 0.5f,
                    RequiredNumber(row, "TriggerSizeY", 0.1f, 160f) * 0.5f,
                    RequiredNumber(row, "TriggerSizeZ", 0.1f, 160f) * 0.5f);
                if ((anchor - new Vector3(island.X, anchor.y, island.Z)).sqrMagnitude > 1000f * 1000f ||
                    (anchor - spawn).sqrMagnitude > 25f || (anchor - warehouse).sqrMagnitude > 160f * 160f ||
                    (warehouse - trigger).sqrMagnitude > 160f * 160f)
                    throw new InvalidDataException("Cargo position does not belong to its port.");
                var rotation = new Quaternion(RequiredNumber(row, "Qx", -1f, 1f),
                    RequiredNumber(row, "Qy", -1f, 1f), RequiredNumber(row, "Qz", -1f, 1f), RequiredNumber(row, "Qw", -1f, 1f));
                float norm = rotation.x * rotation.x + rotation.y * rotation.y + rotation.z * rotation.z + rotation.w * rotation.w;
                if (Math.Abs(norm - 1f) > 0.02f) throw new InvalidDataException("Invalid cargo market rotation.");
                var port = new Port { Id = id, Currency = (byte)currency, Anchor = anchor,
                    AllowsConversion = SimpleJson.GetBool(row, "AllowsConversion", false),
                    ReferenceReputation = SimpleJson.GetInt(row, "ReferenceReputation", -1),
                    Warehouse = warehouse, Spawn = spawn, Rotation = WorldPortCatalog.NormalizeOrIdentity(rotation),
                    TriggerCenter = trigger, TriggerHalfSize = halfSize,
                    Rate = fx[currency], PriceCap = cap, Positive = positive, Negative = negative };
                foreach (var g in SimpleJson.GetObjectList(row, "Goods"))
                {
                    int good = SimpleJson.GetInt(g, "Good", -1), prefab = SimpleJson.GetInt(g, "Prefab", -1);
                    if (good <= 0 || good > 255 || prefab != (good > 30 ? good + 170 : good) ||
                        port.Goods.ContainsKey(good) || port.ByPrefab.ContainsKey(prefab))
                        throw new InvalidDataException("Invalid cargo prefab mapping.");
                    var offer = new Good { Id = good, Prefab = prefab,
                        BasePrice = RequiredNumber(g, "BasePrice", 0f, 1_000_000f),
                        Production = RequiredNumber(g, "Production", -1_000_000f, 1_000_000f),
                        Variation = RequiredNumber(g, "Variation", 0f, 100f),
                        PurchaseLimit = RequiredNumber(g, "PurchaseLimit", -1_000_000f, 1_000_000f),
                        Health = RequiredNumber(g, "Health", 0f, 1_000_000f),
                        Amount = RequiredNumber(g, "Amount", 0f, 1_000_000f),
                        MinHealth = RequiredNumber(g, "MinHealth", 0f, 1_000_000f),
                        MinAmount = RequiredNumber(g, "MinAmount", 0f, 1_000_000f),
                        CanBuy = SimpleJson.GetBool(g, "Buyable", false) };
                    if (result.PriceGrid != null) offer.PriceGrid = CargoPriceGridProvider.PriceSteps.Read(g, offer.Production);
                    if (offer.MinAmount > offer.Amount || offer.MinHealth > offer.Health ||
                        (result.PriceGrid == null && !port.TryPrice(offer, offer.Production, buy: true, out _)))
                        throw new InvalidDataException("Invalid condition or price in cargo catalog.");
                    port.Goods.Add(good, offer); port.ByPrefab.Add(prefab, offer);
                }
                if (port.Goods.Count == 0) throw new InvalidDataException("Empty cargo catalog port.");
                result.Ports.Add(id, port);
            }
            if (result.PriceGrid != null && !result.PriceGrid.MultiMarket)
            {
                if (result.Ports.Count != 1) throw new InvalidDataException("Price grid pilots require exactly one port.");
                foreach (var port in result.Ports.Values)
                    if (port.Goods.Count != 1) throw new InvalidDataException("Price grid pilots require exactly one good.");
            }
            if (result.Ports.Count == 0) throw new InvalidDataException("No cargo ports in the catalog.");
            if (root.TryGetValue("CargoCredit", out var credit))
                result.Credit = CargoCreditSchedule.Read(result, credit);
            return result;
        }

        private static Vector3 ReadVec(Dictionary<string, object> row, string prefix) =>
            new Vector3(RequiredNumber(row, prefix + "X", -4_000_000f, 4_000_000f),
                RequiredNumber(row, prefix + "Y", -10_000f, 10_000f),
                RequiredNumber(row, prefix + "Z", -4_000_000f, 4_000_000f));

        internal static float RequiredNumber(Dictionary<string, object> values, string key, float min, float max) =>
            RequiredNumber(values.TryGetValue(key, out var v) ? v : null, key, min, max);
        private static float RequiredNumber(object value, string key, float min, float max)
        {
            double number = value is long n ? n : (value is double d ? d : double.NaN);
            if (double.IsNaN(number) || number < min || number > max)
                throw new InvalidDataException("Invalid cargo catalog value: " + key + ".");
            return (float)number;
        }
        internal static bool IsHex(string value)
        {
            foreach (char ch in value)
                if (!(ch >= '0' && ch <= '9') && !(ch >= 'a' && ch <= 'f') && !(ch >= 'A' && ch <= 'F')) return false;
            return true;
        }
        private static float Clamp01(float x) => Math.Max(0f, Math.Min(1f, x));
        public static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
