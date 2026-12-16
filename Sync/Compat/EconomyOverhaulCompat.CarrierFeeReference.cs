using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private const string CarrierReferenceOption = "--sailwind-coop-carrier-fee-reference-directory";
        private static string _carrierReferenceDirectory;
        private static readonly HashSet<int> CarrierReferenceWritten = new HashSet<int>();
        private static readonly HashSet<int> CarrierReferenceFaulted = new HashSet<int>();
        private const int CarrierReferenceBound = 3660;

        internal static void InstallCarrierFeeReference(Harmony harmony)
        {
            string[] args = Environment.GetCommandLineArgs();
            int at = Array.IndexOf(args, CarrierReferenceOption);
            if (at < 0 || at + 1 >= args.Length) return;
            _carrierReferenceDirectory = ResolveReferenceOutput(args[at + 1]);
            var refresh = AccessTools.DeclaredMethod(typeof(CargoStorageUI), "UpdateButtons", Type.EmptyTypes);
            if (refresh == null) throw new MissingMethodException("CargoStorageUI.UpdateButtons");
            harmony.Patch(refresh, postfix: new HarmonyMethod(typeof(EconomyOverhaulCompat), nameof(CaptureCarrierFeeReference)));
        }

        // Opt-in and offline only. Reads a real stored item's current fields and native
        // fee return values. Hypothetical ages query only the native coin converter;
        // never modify the item, carrier list, FX table, wallet or calendar.
        private static void CaptureCarrierFeeReference(CargoStorageUI __instance)
        {
            var coop = CoopBehaviour.Instance;
            if (_carrierReferenceDirectory == null || coop == null || coop.IsDedicatedWorldContext ||
                coop.Net?.State != LinkState.Idle || !GameState.playing || GameState.currentlyLoading ||
                Application.version != CargoCarrierFeeCatalog.GameVersion || !CoordSpace.Ready || __instance == null ||
                __instance.UIParent == null || !__instance.UIParent.activeInHierarchy)
                return;
            var carrier = __instance.currentCarrier;
            if (carrier == null || carrier.cargo == null || carrier.portIndex < 0 || carrier.portIndex > CargoCarrierFeeCatalog.MaxCarrierId ||
                CarrierReferenceWritten.Contains(carrier.portIndex) || CarrierReferenceFaulted.Contains(carrier.portIndex))
                return;
            try
            {
                if (!TryCarrierFeeIdentity(out string game, out string eo, out string settings) ||
                    CurrencyMarket.instance == null || CurrencyMarket.instance.currentPrices == null ||
                    CurrencyMarket.instance.currentPrices.Length != 4) return;

                float[] rates = (float[])CurrencyMarket.instance.currentPrices.Clone();
                double[] smooth = null;
                int day = GameState.day, fxDay = day;
                if (eo.Length != 0)
                {
                    var world = Field("World", "State")?.GetValue(null);
                    var state = world == null ? null : AccessTools.Field(world.GetType(), "fx")?.GetValue(world);
                    if (state == null || AccessTools.Field(state.GetType(), "smooth")?.GetValue(state) is not double[] native ||
                        native.Length != 4 || !(AccessTools.Field(state.GetType(), "day")?.GetValue(state) is int observedDay)) return;
                    fxDay = observedDay;
                    smooth = (double[])native.Clone();
                    for (int i = 0; i < rates.Length; i++)
                        if ((float)smooth[i] != rates[i]) return; // avoid observing during a math/visual refresh
                }

                int currency = (int)carrier.currency;
                if (currency < 0 || currency >= rates.Length || fxDay < 1) return;
                Vector3 at = CoordSpace.LocalToReal(carrier.transform.position);
                var items = new SortedDictionary<int, Dictionary<string, object>>();
                for (int i = 0; i < carrier.cargo.Count; i++)
                {
                    var item = carrier.cargo[i];
                    var save = item != null ? item.GetComponent<SaveablePrefab>() : null;
                    var good = item != null ? item.GetComponent<Good>() : null;
                    if (item == null || !item.sold || save == null || save.prefabIndex <= 0 ||
                        save.currentCrateId != 0 || good == null || good.GetMissionIndex() >= 0 ||
                        item.daysInStorage < 0 || item.daysInStorage > CarrierReferenceBound) continue;
                    bool exactCrate = item.GetType() == typeof(ShipItemCrate);
                    if (items.TryGetValue(save.prefabIndex, out var previous))
                    {
                        if ((float)previous["Mass"] != item.mass || (int)previous["Value"] != item.value ||
                            (float)previous["Health"] != item.health || (float)previous["Amount"] != item.amount ||
                            (bool)previous["ExactNativeCrate"] != exactCrate)
                            throw new InvalidDataException("This prefab has differing native carrier values or condition.");
                        continue;
                    }
                    int paid = carrier.GetTransportPrice(item);
                    int liveWithdrawal = carrier.GetWithdrawPrice(i);
                    if (!CargoCarrierFeeCatalog.TryStore(item.mass, carrier.transportPriceMult, rates[currency], out int computed) || paid != computed ||
                        !CargoCarrierFeeCatalog.TryWithdraw(paid, item.daysInStorage, carrier.storagePriceMult, item.value, rates[currency], out computed) ||
                        liveWithdrawal != computed)
                        throw new InvalidDataException("The selected live carrier fees do not match the verified native contract.");

                    var ages = new Dictionary<string, object>();
                    foreach (int age in new[] { 0, 1, 2, CarrierReferenceBound, item.daysInStorage }.Distinct())
                    {
                        float preConversion = (float)paid * (age - 1);
                        preConversion *= carrier.storagePriceMult;
                        preConversion *= 2.5f;
                        preConversion = Mathf.Min(preConversion, item.value);
                        int quoted = preConversion > 0 ? CurrencyMarket.instance.GetBuyPriceInCurrency(carrier.currency, preConversion, false) : 0;
                        if (!CargoCarrierFeeCatalog.TryWithdraw(paid, age, carrier.storagePriceMult, item.value, rates[currency], out computed) ||
                            quoted != computed)
                            throw new InvalidDataException("The native currency converter disagrees with the verified fee contract.");
                        ages[age.ToString(CultureInfo.InvariantCulture)] = quoted;
                    }
                    items.Add(save.prefabIndex, new Dictionary<string, object>
                    {
                        ["Prefab"] = save.prefabIndex, ["Mass"] = item.mass, ["Value"] = item.value,
                        ["Health"] = item.health, ["Amount"] = item.amount, ["ExactNativeCrate"] = exactCrate,
                        ["ObservedStoreFee"] = paid,
                        ["ObservedWithdrawFees"] = ages, ["NativeReadBackAge"] = item.daysInStorage,
                        ["NativeReadBackFee"] = liveWithdrawal,
                    });
                }
                if (items.Count == 0 || day != GameState.day || !rates.SequenceEqual(CurrencyMarket.instance.currentPrices)) return;

                var profile = new Dictionary<string, object>
                {
                    ["Format"] = 1, ["GameBuild"] = CargoCarrierFeeCatalog.GameBuild,
                    ["GameVersion"] = CargoCarrierFeeCatalog.GameVersion, ["GameAssemblySha256"] = game,
                    ["FxMode"] = eo.Length == 0 ? "Vanilla" : "EconomyOverhaul124",
                    ["FxDay"] = fxDay, ["Rates"] = rates, ["MaximumDays"] = CarrierReferenceBound,
                    ["Carriers"] = new[] { new Dictionary<string, object>
                    {
                        ["CarrierId"] = carrier.portIndex, ["Currency"] = currency, ["X"] = at.x,
                        ["Y"] = at.y, ["Z"] = at.z, ["Reach"] = 10,
                        ["TransportMultiplier"] = carrier.transportPriceMult, ["StorageMultiplier"] = carrier.storagePriceMult,
                        ["Items"] = items.Values.ToArray(),
                    } },
                };
                if (smooth != null)
                {
                    profile["SmoothFx"] = smooth;
                    profile["EoAssemblySha256"] = eo;
                    profile["EoSettingsSha256"] = settings;
                }
                byte[] bytes = new UTF8Encoding(false).GetBytes(SimpleJson.SerializeObject(profile, false));
                CargoCarrierFeeCatalog.Parse(bytes);
                string name = "carrier-fee-" + carrier.portIndex.ToString(CultureInfo.InvariantCulture) + ".json";
                using (var stream = new FileStream(Path.Combine(_carrierReferenceDirectory, name), FileMode.CreateNew,
                           FileAccess.Write, FileShare.None)) stream.Write(bytes, 0, bytes.Length);
                CarrierReferenceWritten.Add(carrier.portIndex);
                Plugin.Logger.LogInfo("[Carrier] Recorded disposable reference " + name + ".");
            }
            catch (Exception ex)
            {
                CarrierReferenceFaulted.Add(carrier.portIndex);
                Fault("carrier fee observation", ex);
            }
        }
    }
}
