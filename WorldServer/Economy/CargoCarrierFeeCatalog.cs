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
    // Operator-owned, pinned observations for Sailwind 1.0.2. The managed
    // checkout never takes a client price, multiplier, item value, or FX rate.
    internal sealed class CargoCarrierFeeCatalog
    {
        internal const string FileName = "cargo-carrier-fees-v1.json";
        internal const string PinKey = "carrier.v1.fee_profile";
        internal const string GameVersion = "1.0.2", GameBuild = "27229928";
        private const int FeeLimit = 100000000;
        internal const int MaxCarrierId = 49; // installed native CargoCarrier.carriers has 50 slots

        internal sealed class Carrier
        {
            public Vector3 Position;
            public float Reach;
            public byte Currency;
            internal float TransportMultiplier, StorageMultiplier;
            internal readonly Dictionary<int, ItemPrice> Items = new Dictionary<int, ItemPrice>();
        }

        internal sealed class ItemPrice
        {
            public int Value;
            public float Mass, Amount, Health;
            public int StoreFee, SaturatedWithdrawFee;
            public bool ExactNativeCrate;
        }

        private readonly Dictionary<int, Carrier> _carriers = new Dictionary<int, Carrier>();
        private readonly SailwindBuildProfile _buildProfile;
        private float[] _rates;
        private int _maximumDays;
        private string _eoAssembly = "", _eoSettings = "";
        internal string Digest { get; private set; }

        private CargoCarrierFeeCatalog(SailwindBuildProfile buildProfile) => _buildProfile = buildProfile;

        internal bool TryCarrier(int id, out Carrier carrier) => _carriers.TryGetValue(id, out carrier);

        internal bool TryGetAnchor(int id, out Vector3 anchor)
        {
            if (_carriers.TryGetValue(id, out var carrier)) { anchor = carrier.Position; return true; }
            anchor = default;
            return false;
        }

        internal bool ContainsCarrier(int id) => _carriers.ContainsKey(id);
        internal bool IsEconomyOverhaul => _eoAssembly.Length != 0;

        internal bool IsEligible(int carrierId, ItemRecord item, bool withdraw = false) =>
            item != null && item.IsSold && item.MissionIndex < 0 && item.Placement != ItemPlacementKind.Tombstone &&
            _carriers.TryGetValue(carrierId, out var carrier) && carrier.Items.TryGetValue(item.PrefabIndex, out var row) &&
            item.Amount == row.Amount && item.Health == row.Health &&
            (withdraw || !row.ExactNativeCrate || row.Amount > 0f);

        internal bool TryQuote(int carrierId, int prefabId, int daysInStorage, bool withdraw, out byte currency, out int coins)
        {
            currency = 0;
            coins = 0;
            if (!_carriers.TryGetValue(carrierId, out var carrier) || !carrier.Items.TryGetValue(prefabId, out var item))
                return false;
            currency = carrier.Currency;
            // The native insert entry point refuses an unsealed base crate
            // before charging; withdrawal does not have this restriction.
            if (!withdraw)
            {
                if (item.ExactNativeCrate && item.Amount <= 0f) return false;
                coins = item.StoreFee;
                return true;
            }
            if (daysInStorage < 0) return false;
            // Each accepted row has already reached its final rounded native
            // fee at the proof age. Advancing the calendar cannot raise it.
            if (daysInStorage >= _maximumDays) { coins = item.SaturatedWithdrawFee; return true; }
            return TryWithdraw(item.StoreFee, daysInStorage, carrier.StorageMultiplier, item.Value, _rates[currency], out coins);
        }

        // Verified IL shape: mass and the carrier multiplier produce a
        // Single amount, then CurrencyMarket performs ToEven coin conversion.
        internal static bool TryStore(float mass, float multiplier, float rate, out int coins)
        {
            float baseFare = (121f + mass) * multiplier;
            baseFare *= 0.016f;
            return TryCoins(baseFare, rate, out coins);
        }

        // Storage uses the already rounded transport fare, charges only days
        // beyond the first, caps at the live item's native value, then applies
        // the currency conversion once more. Do not combine the two roundings.
        internal static bool TryWithdraw(int storeFee, int days, float multiplier, int value, float rate, out int coins)
        {
            if (storeFee < 0 || days < 0 || value < 0 || !CargoTradeCatalog.IsFinite(multiplier) || multiplier < 0f)
            { coins = 0; return false; }
            float amount = (float)storeFee * (days - 1);
            amount *= multiplier;
            amount *= 2.5f;
            return TryCoins(Math.Min(amount, (float)value), rate, out coins);
        }

        private static bool TrySaturatedWithdrawFee(int storeFee, int proofAge, float multiplier, int value, float rate, out int coins)
        {
            coins = 0;
            if (!TryWithdraw(storeFee, proofAge, multiplier, value, rate, out int atProofAge)) return false;
            // Flat-zero curves are valid even when the ordinary value cap
            // would be positive. Otherwise all factors are nonnegative: the
            // rounded fee can only rise until the rounded native value cap.
            if (storeFee == 0 || multiplier == 0f) return atProofAge == 0;
            return TryCoins((float)value, rate, out coins) && atProofAge == coins;
        }

        private static bool TryCoins(float amount, float rate, out int coins)
        {
            coins = 0;
            if (!CargoTradeCatalog.IsFinite(amount) || !CargoTradeCatalog.IsFinite(rate) || rate <= 0f) return false;
            if (amount <= 0f) return true;
            float native = amount * rate;
            if (!CargoTradeCatalog.IsFinite(native) || native < 0f || native > FeeLimit) return false;
            coins = (int)Math.Round((double)native, MidpointRounding.ToEven);
            return true;
        }

        internal bool MatchesClient(HelloExtMsg hello)
        {
            if (hello == null || (hello.CoreFeatures & (HelloExtClientFeatures.AuthoritativeCargoCarrierFees |
                    HelloExtClientFeatures.CargoStorageAge)) !=
                (HelloExtClientFeatures.AuthoritativeCargoCarrierFees | HelloExtClientFeatures.CargoStorageAge) ||
                !ReferenceEquals(SailwindBuildProfile.FindClient(hello.GameBuild, hello.CarrierGameAssembly), _buildProfile) ||
                !string.Equals(hello.CarrierEoAssembly, _eoAssembly, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(hello.CarrierEoSettings, _eoSettings, StringComparison.OrdinalIgnoreCase)) return false;
            bool declaredEo = false;
            foreach (var cap in hello.Capabilities ?? Array.Empty<ModCapabilityEntry>())
            {
                if (cap == null || !string.Equals(cap.Guid, CargoPriceGridProvider.EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (declaredEo || cap.Version != CargoPriceGridProvider.EconomyOverhaulVersion) return false;
                declaredEo = true;
            }
            return declaredEo == IsEconomyOverhaul;
        }

        internal static CargoCarrierFeeCatalog Read(string path)
        {
            if (!File.Exists(path)) throw new InvalidDataException("Managed carriers require " + FileName + ".");
            long length = new FileInfo(path).Length;
            if (length <= 0 || length > 2 * 1024 * 1024) throw new InvalidDataException("Carrier fee profile size is invalid.");
            return Parse(File.ReadAllBytes(path));
        }

        internal static CargoCarrierFeeCatalog Parse(byte[] raw)
        {
            if (raw == null || raw.Length == 0 || raw.Length > 2 * 1024 * 1024)
                throw new InvalidDataException("Carrier fee profile size is invalid.");
            var root = SimpleJson.ParseObject(new UTF8Encoding(false, true).GetString(raw));
            // Format 1 remains pinned to the historical tariff inputs. A known
            // build or the vanilla cart capability alone does not certify tariffs.
            if (SimpleJson.GetInt(root, "Format", -1) != 1)
                throw new InvalidDataException("Carrier profile format is not supported.");
            var profile = SailwindBuildProfile.FindCatalog(SimpleJson.GetString(root, "GameVersion", ""),
                SimpleJson.GetString(root, "GameBuild", ""), ReadHash(root, "GameAssemblySha256"));
            if (profile?.Supports(SailwindBuildCapability.CarrierFees) != true ||
                profile.GameVersion != GameVersion || profile.SteamBuild != GameBuild)
                throw new InvalidDataException("Carrier profile must match the verified Sailwind 1.0.2 native assembly.");
            var result = new CargoCarrierFeeCatalog(profile);
            result._maximumDays = Integer(root, "MaximumDays", 2, 3660);
            _ = Integer(root, "FxDay", 1, 1000000);
            result._rates = ReadRates(root, "Rates").ConvertAll(v => (float)v).ToArray();
            string mode = SimpleJson.GetString(root, "FxMode", "");
            if (mode == "EconomyOverhaul124")
            {
                result._eoAssembly = ReadHash(root, "EoAssemblySha256");
                if (result._eoAssembly != CargoPriceGridProvider.ReleasedEoDigest)
                    throw new InvalidDataException("Carrier fee profile requires the verified EO 1.2.4 assembly.");
                result._eoSettings = ReadHash(root, "EoSettingsSha256");
                var smooth = ReadRates(root, "SmoothFx");
                for (int i = 0; i < smooth.Count; i++)
                    if ((float)smooth[i] != result._rates[i])
                        throw new InvalidDataException("EO smooth FX does not match the observed native prices.");
            }
            else if (mode != "Vanilla" || root.ContainsKey("SmoothFx") ||
                root.ContainsKey("EoAssemblySha256") || root.ContainsKey("EoSettingsSha256"))
                throw new InvalidDataException("Carrier FX source must be exactly vanilla or verified EO 1.2.4.");

            var carriers = SimpleJson.GetObjectList(root, "Carriers");
            if (carriers.Count == 0 || carriers.Count > MaxCarrierId + 1) throw new InvalidDataException("Invalid carrier count.");
            int totalItems = 0;
            foreach (var input in carriers)
            {
                int id = Integer(input, "CarrierId", 0, MaxCarrierId);
                if (result._carriers.ContainsKey(id)) throw new InvalidDataException("Duplicate carrier id.");
                var row = new Carrier
                {
                    Position = new Vector3(Number(input, "X", -4000000f, 4000000f),
                        Number(input, "Y", -4000f, 4000f), Number(input, "Z", -4000000f, 4000000f)),
                    Currency = (byte)Integer(input, "Currency", 0, 3),
                    Reach = Number(input, "Reach", 1f, 25f),
                    TransportMultiplier = Number(input, "TransportMultiplier", 0f, 100f),
                    StorageMultiplier = Number(input, "StorageMultiplier", 0f, 100f),
                };
                if (row.Position == Vector3.zero) throw new InvalidDataException("Carrier requires a measured world position.");
                float rate = result._rates[row.Currency];
                var items = SimpleJson.GetObjectList(input, "Items");
                totalItems += items.Count;
                if (items.Count == 0 || totalItems > 4096) throw new InvalidDataException("Invalid carrier item count.");
                foreach (var observed in items)
                {
                    int prefab = Integer(observed, "Prefab", 1, ushort.MaxValue);
                    var item = new ItemPrice { Mass = Number(observed, "Mass", 0, 100000),
                        Value = Integer(observed, "Value", 0, FeeLimit),
                        Amount = Number(observed, "Amount", 0, 1000000),
                        Health = Number(observed, "Health", 0, 1000000) };
                    if (!observed.TryGetValue("ExactNativeCrate", out object rawCrate) || !(rawCrate is bool exactCrate))
                        throw new InvalidDataException("A verified exact native crate type marker is required.");
                    item.ExactNativeCrate = exactCrate;
                    if (row.Items.ContainsKey(prefab) || !TryStore(item.Mass, row.TransportMultiplier, rate, out item.StoreFee) ||
                        item.StoreFee != Integer(observed, "ObservedStoreFee", 0, FeeLimit))
                        throw new InvalidDataException("Duplicate prefab or carrier store observation does not match native formula.");
                    if (!observed.TryGetValue("ObservedWithdrawFees", out var fees) ||
                        !(fees is Dictionary<string, object> proof) || proof.Count > result._maximumDays + 1)
                        throw new InvalidDataException("Carrier withdrawal requires bounded observations.");
                    foreach (int required in new[] { 0, 1, 2, result._maximumDays })
                        if (!proof.ContainsKey(required.ToString(CultureInfo.InvariantCulture)))
                            throw new InvalidDataException("Carrier withdrawal is missing an age observation.");
                    foreach (var sample in proof)
                    {
                        if (!int.TryParse(sample.Key, NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
                            day < 0 || day > result._maximumDays ||
                            sample.Key != day.ToString(CultureInfo.InvariantCulture) ||
                            !(sample.Value is long observedFee) ||
                            !TryWithdraw(item.StoreFee, day, row.StorageMultiplier, item.Value, rate, out int expected) ||
                            observedFee != expected)
                            throw new InvalidDataException("Carrier withdrawal observation does not match native formula.");
                    }
                    if (!TrySaturatedWithdrawFee(item.StoreFee, result._maximumDays, row.StorageMultiplier, item.Value,
                        rate, out item.SaturatedWithdrawFee))
                        throw new InvalidDataException("Carrier withdrawal must prove its final native fee at MaximumDays; " +
                            "capture a later proof age or exclude the unsupported item before activation.");
                    row.Items.Add(prefab, item);
                }
                result._carriers.Add(id, row);
            }

            using var sha = SHA256.Create();
            result.Digest = IdentityCrypto.ToHex(sha.ComputeHash(raw));
            return result;
        }

        private static string ReadHash(Dictionary<string, object> fields, string key)
        {
            string value = SimpleJson.GetString(fields, key, "");
            if (value.Length != 64 || !CargoTradeCatalog.IsHex(value) || value == new string('0', 64))
                throw new InvalidDataException("Missing verified SHA-256: " + key);
            return value.ToLowerInvariant();
        }

        private static int Integer(Dictionary<string, object> row, string key, int least, int most)
        {
            if (row.TryGetValue(key, out var raw) && raw is long n && n >= least && n <= most) return (int)n;
            throw new InvalidDataException("Invalid carrier integer: " + key);
        }

        private static float Number(Dictionary<string, object> row, string key, float least, float most)
        {
            if (row.TryGetValue(key, out var raw)) return (float)Numeric(raw, least, most, key);
            throw new InvalidDataException("Missing carrier value: " + key);
        }

        private static double Numeric(object raw, double least, double most, string key)
        {
            double n = raw is double d ? d : raw is long l ? l : double.NaN;
            if (n >= least && n <= most) return n;
            throw new InvalidDataException("Invalid carrier value: " + key);
        }

        private static List<double> ReadRates(Dictionary<string, object> row, string key)
        {
            if (!row.TryGetValue(key, out var raw) || !(raw is System.Collections.IEnumerable values) || raw is string)
                throw new InvalidDataException("Missing four captured FX rates: " + key);
            var result = new List<double>(4);
            foreach (var value in values)
            {
                if (result.Count >= 4) throw new InvalidDataException("Invalid carrier FX array: " + key);
                result.Add(Numeric(value, 0.00001, 10000, key));
            }
            if (result.Count != 4) throw new InvalidDataException("Invalid carrier FX array: " + key);
            return result;
        }
    }
}
