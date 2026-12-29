using System;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class VirtualCrewCompat
    {
        internal const string PluginGuid = "com.zorkinian.virtualcrew";
        private static bool _bailReady, _salesReady;
        private static bool AdapterOn => ModApi.ModSyncOwnership.AdapterMayRun(PluginGuid);
        private static bool ProfileReady => _profileReady && AdapterOn;
        internal static bool IsInstalled => (_bailReady || _salesReady || _profileReady || _vcHandle!=null) && AdapterOn;
        private static FieldInfo _bailBoat, _phaseStart, _phaseDuration, _pickingUp;
        private static PropertyInfo _status, _units;

        private struct BailStroke
        {
            public BoatDamage Boat;
            public float Previous, Requested;
        }

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(PluginGuid, out var info) || info.Instance == null) return;
            var assembly = info.Instance.GetType().Assembly;
            PatchGuard.Run(() => { if(info.Metadata.Version.ToString()==VirtualCrewPayrollWire.Version) InstallBail043(harmony,assembly); else InstallBail(harmony, assembly); }, Report);
            PatchGuard.Run(() => InstallSales(harmony, assembly), Report);
            bool modern=string.Equals(info.Metadata.Version.ToString(),VirtualCrewPayrollWire.Version,StringComparison.Ordinal);
            PatchGuard.Run(() => { if(modern)InstallOpenWorldCrew(harmony,assembly);else InstallProfile(harmony, assembly); }, Report);
            int readyCount = (_bailReady ? 1 : 0) + (_salesReady ? 1 : 0) + (_profileReady || _vcHandle!=null ? 1 : 0);
            PatchHealth.Report("Virtual Crew", readyCount, 3, $"bail={_bailReady}, sales={_salesReady}, profile={_profileReady || _vcHandle!=null}");
            Plugin.Logger.LogInfo($"[Virtual Crew] bailing={_bailReady}, sales={_salesReady}, profile={_profileReady || _vcHandle!=null}");
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(VirtualCrewCompat), name);
        private static void Report(Exception error) => Plugin.Logger.LogWarning("[Virtual Crew] " + error.Message);

        private static void InstallBail(Harmony harmony, Assembly assembly)
        {
            var bail = assembly.GetType("SailwindVirtualCrew.BailRequest", true);
            var tick = AccessTools.DeclaredMethod(bail, "Tick", Type.EmptyTypes);
            _bailBoat = AccessTools.Field(bail, "boatDamage");
            _phaseStart = AccessTools.Field(bail, "phaseStart");
            _phaseDuration = AccessTools.Field(bail, "phaseDuration");
            _pickingUp = AccessTools.Field(bail, "inPickupPhase");
            _status = AccessTools.Property(bail, "Status");
            _units = AccessTools.Property(bail, "UnitsPerScoop");
            if (tick?.ReturnType != typeof(void) || _bailBoat == null || _phaseStart == null || _phaseDuration == null ||
                _pickingUp == null || _status == null || _units == null)
                throw new MissingMemberException("BailRequest bindings");
            harmony.Patch(tick, prefix: Hook(nameof(BeforeBail)), postfix: Hook(nameof(AfterBail)));
            _bailReady = true;
        }

        private static void InstallBail043(Harmony harmony,Assembly assembly)
        {
            var task=assembly.GetType("SailwindVirtualCrew.BailTask",true);
            var tick=AccessTools.DeclaredMethod(task,"OnTick",new[]{typeof(double)});
            _bailBoat=AccessTools.Field(task,"boatDamage");
            if(tick?.ReturnType!=typeof(void)||_bailBoat?.FieldType!=typeof(BoatDamage))throw new MissingMemberException("0.4.3 BailTask bindings");
            harmony.Patch(tick,prefix:Hook(nameof(BeforeBail043)),postfix:Hook(nameof(AfterBail043)));_bailReady=true;
        }
        private static void BeforeBail043(object __instance,out BailStroke __state)
        {
            __state=default;if(!_bailReady||!AdapterOn||InteractionContext.Suppressed||ItemSync.Instance?.IsClientSession!=true)return;
            var boat=_bailBoat.GetValue(__instance) as BoatDamage;if(boat!=null)__state=new BailStroke{Boat=boat,Previous=boat.waterLevel};
        }
        private static void AfterBail043(BailStroke __state)
        {
            if(__state.Boat==null)return;
            float amount=__state.Previous-__state.Boat.waterLevel;
            if(amount>0)PatchGuard.Run(()=>BoatDamageSync.Instance?.NotifyLocalDamageAction(DamageAction.BailWater,amount,__state.Boat),Report);
        }

        private static void BeforeBail(object __instance, out BailStroke __state)
        {
            __state = default;
            if (!_bailReady || !AdapterOn || InteractionContext.Suppressed || ItemSync.Instance?.IsClientSession != true) return;
            try
            {
                if (!(bool)_pickingUp.GetValue(__instance) ||
                    Time.time < (float)_phaseStart.GetValue(__instance) + (float)_phaseDuration.GetValue(__instance) ||
                    !string.Equals(_status.GetValue(__instance)?.ToString(), "InProgress", StringComparison.Ordinal)) return;
                var boat = _bailBoat.GetValue(__instance) as BoatDamage;
                if (boat == null || boat.waterUnitsCapacity <= 0f) return;
                __state = new BailStroke
                {
                    Boat = boat, Previous = boat.waterLevel,
                    Requested = (float)_units.GetValue(__instance) / boat.waterUnitsCapacity,
                };
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void AfterBail(BailStroke __state)
        {
            if (__state.Boat == null || __state.Boat.waterLevel >= __state.Previous) return;
            PatchGuard.Run(() => BoatDamageSync.Instance?.NotifyLocalDamageAction(
                DamageAction.BailWater, __state.Requested, __state.Boat), Report);
        }

        private static void InstallSales(Harmony harmony, Assembly assembly)
        {
            var service = assembly.GetType("SailwindVirtualCrew.SupercargoTradeService", true);
            var sell = AccessTools.DeclaredMethod(service, "TrySellCargoAtPort",
                new[] { typeof(ShipItem), typeof(IslandMarket), typeof(int) });
            if (sell?.ReturnType != typeof(bool)) throw new MissingMethodException("SupercargoTradeService.TrySellCargoAtPort");
            CargoTradeCapture.Install(harmony);
            harmony.Patch(sell, prefix: Hook(nameof(BeforeSale)), finalizer: Hook(nameof(AfterSale)));
            _salesReady = true;
        }

        private static bool BeforeSale(ref bool __result, out CargoTradeCapture __state)
        {
            __state = null;
            try
            {
                var items = ItemSync.Instance;
                if (!_salesReady || !AdapterOn || InteractionContext.Suppressed || CargoTradeCapture.Active) return true;
                if (AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo)
                {
                    __result = false;
                    return false;
                }
                if (SessionGateway.IsHostOrBubbleLeader())
                {
                    if (!EconomyOverhaulCompat.MarketsOn)
                        __state = CargoTradeCapture.Begin(false, false, hosting: true);
                    return true;
                }
                if (items?.IsClientSession != true) return true;
                if (MarketSync.Instance?.TradeInProgress == true) return true;
                if (!items.CanQueueCargoTrade)
                {
                    NotificationUi.instance?.ShowNotification("Waiting for the trading session to sync.");
                    __result = false;
                    return false;
                }
                __state = CargoTradeCapture.Begin(false, false,
                    EconomyOverhaulCompat.MarketsOn && MarketSync.Instance?.Mirrors == true);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
            return true;
        }

        private static void AfterSale(CargoTradeCapture __state, Exception __exception)
        {
            if (__state != null) PatchGuard.Run(() => __state.Finish(revertedSale: __exception != null), Report);
        }
    }
}
