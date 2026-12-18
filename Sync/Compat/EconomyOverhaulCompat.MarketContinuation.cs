using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static FieldInfo _pickedGoods, _pickedPorts, _demandHeard, _demandNext;
        private static FieldInfo _productionClock, _warehouseClock, _warehouseSlot, _warehousePending, _warehouseBlocked;
        private static bool _nativeContinuationHooks;
        private static bool? _nativeContinuationBinary;
        private static string _boundMarketSettings;
        private static volatile bool _marketSettingsChanged;
        private static BepInEx.Configuration.ConfigFile _marketConfig;

        internal static bool TryBindMarketSettings(out string settings)
        {
            settings = _boundMarketSettings = "";
            _marketSettingsChanged = false;
            if (!NativeMarketContinuationReady ||
                !BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info?.Instance == null)
                return false;
            var config = info.Instance.Config;
            if (!ReferenceEquals(config, _marketConfig))
            {
                if (_marketConfig != null) _marketConfig.SettingChanged -= MarketSettingsChanged;
                _marketConfig = config;
                _marketConfig.SettingChanged += MarketSettingsChanged;
            }
            if (!TryEconomyOverhaulFingerprint(out string assembly, out string hash) ||
                assembly != CargoPriceGridProvider.ReleasedEoDigest || !EoMarketContinuation.ValidSettings(hash) ||
                _marketSettingsChanged) return false;
            settings = _boundMarketSettings = hash;
            return true;
        }

        // Do not hash the entire configuration on every per-port Unity Update.
        private static void MarketSettingsChanged(object sender, BepInEx.Configuration.SettingChangedEventArgs args)
        {
            _marketSettingsChanged = true;
        }

        internal static void ReportMarketSettingsChange() =>
            Notify("Economy Overhaul settings changed. Restore the original settings and reconnect to resume shared markets.");

        internal static bool BoundMarketSettingsReady =>
            !_marketSettingsChanged && !string.IsNullOrEmpty(_boundMarketSettings) && NativeMarketContinuationReady;

        internal static bool NativeMarketContinuationReady
        {
            get
            {
                if (!MarketsOn || !_nativeContinuationHooks) return false;
                if (_nativeContinuationBinary.HasValue) return _nativeContinuationBinary.Value;
                try
                {
                    _nativeContinuationBinary = TryEconomyOverhaulFingerprint(out string assembly, out _) &&
                        assembly == CargoPriceGridProvider.ReleasedEoDigest &&
                        Sha256File(typeof(EconomyUI).Assembly.Location) == CargoPriceGridProvider.GameAssemblyDigest;
                }
                catch (Exception ex) { _nativeContinuationBinary = false; Fault("native market fingerprint", ex); }
                return _nativeContinuationBinary.Value;
            }
        }

        private static void ApplyMarketContinuation(Harmony harmony, Type demand, Type market)
        {
            if (demand == null || market == null) return;
            _pickedGoods = AccessTools.Field(demand, "pickedGoods");
            _pickedPorts = AccessTools.Field(demand, "pickedPorts");
            _demandHeard = AccessTools.Field(demand, "heard");
            _demandNext = AccessTools.Field(demand, "nextId");
            _productionClock = AccessTools.Field(market, "timer");
            _warehouseClock = AccessTools.Field(market, "warehouseTimer");
            _warehouseSlot = AccessTools.Field(market, "slot");
            _warehousePending = AccessTools.Field(market, "pending");
            _warehouseBlocked = AccessTools.Field(market, "blocked");
            if (_pickedGoods?.FieldType != typeof(List<int>) || _pickedPorts?.FieldType != typeof(List<int>) ||
                _demandHeard?.FieldType != typeof(List<int>) || _demandNext?.FieldType != typeof(int) ||
                _productionClock?.FieldType != typeof(double) || _warehouseClock?.FieldType != typeof(double) ||
                _warehouseSlot?.FieldType != typeof(int) || _warehousePending?.FieldType != typeof(int) ||
                _warehouseBlocked?.FieldType != typeof(bool)) return;
            // Cycle's own guard does not stop EO's elapsed timer from stepping.
            // Pause the native production clock too, until the elected peer
            // has the persisted clocks and corresponding stock.
            _nativeContinuationHooks = Patch(harmony, "Economy", "AdvanceMarket", prefix: nameof(GuardMarketAdvance));
        }

        private static bool GuardMarketAdvance(IslandMarket __0)
        {
            try
            {
                if (!SkipWhenMirrored()) return false;
                var sync = MarketSync.Instance;
                return sync == null || sync.CanAdvanceLiveMarket(__0);
            }
            catch (Exception e) { Fault("guard market advance", e); return !SessionGateway.IsDedicatedPlaying; }
        }

        internal static EoMarketContinuation ReadMarketContinuation()
        {
            if (!BoundMarketSettingsReady) return null;
            try
            {
                var history = _demandState.GetValue(null, null);
                var fx = FxState();
                if (history == null || fx == null || _worldMarkets.GetValue(null) is not IDictionary markets) return null;
                var clocks = new List<EoMarketContinuation.Clock>(markets.Count);
                foreach (DictionaryEntry item in markets)
                {
                    if (item.Key is not int port || port < 0 || port > short.MaxValue || item.Value == null) return null;
                    clocks.Add(new EoMarketContinuation.Clock
                    {
                        Port = (short)port, Production = (double)_productionClock.GetValue(item.Value),
                        Warehouse = (double)_warehouseClock.GetValue(item.Value), Slot = (int)_warehouseSlot.GetValue(item.Value),
                        Pending = (int)_warehousePending.GetValue(item.Value), Blocked = (bool)_warehouseBlocked.GetValue(item.Value),
                    });
                }
                clocks.Sort((a, b) => a.Port.CompareTo(b.Port));
                return new EoMarketContinuation
                {
                    SettingsSha256 = _boundMarketSettings,
                    NextEventId = (int)_demandNext.GetValue(history),
                    PickedGoods = ((List<int>)_pickedGoods.GetValue(history)).ToArray(),
                    PickedPorts = ((List<int>)_pickedPorts.GetValue(history)).ToArray(),
                    Heard = ((List<int>)_demandHeard.GetValue(history)).ToArray(),
                    NpcPressure = (double[])Doubles(_fxNpc, fx).Clone(),
                    Clocks = clocks.ToArray(),
                };
            }
            catch (Exception ex) { Fault("capture native market continuation", ex); return null; }
        }

        internal static bool RestoreMarketContinuation(EoMarketContinuation state, int day, MarketEvent[] events)
        {
            if (state == null || !BoundMarketSettingsReady || state.SettingsSha256 != _boundMarketSettings) return false;
            try
            {
                var history = _demandState.GetValue(null, null);
                var fx = FxState();
                if (history == null || fx == null || (int)_fxDay.GetValue(fx) != day) return false;
                var ports = new object[state.Clocks.Length];
                foreach (var row in state.Clocks)
                    if (row.Port < 0) return false;
                for (int i = 0; i < ports.Length; i++)
                {
                    ports[i] = _marketData.Invoke(null, new object[] { (int)state.Clocks[i].Port });
                    if (ports[i] == null) return false;
                }
                double[] npc = Doubles(_fxNpc, fx);
                if (npc.Length != state.NpcPressure.Length) return false;
                var goods = new List<int>(state.PickedGoods);
                var picked = new List<int>(state.PickedPorts);
                var heard = new List<int>(state.Heard);
                if (!WriteDemand(events)) return false;
                _pickedGoods.SetValue(history, goods);
                _pickedPorts.SetValue(history, picked);
                _demandHeard.SetValue(history, heard);
                _demandNext.SetValue(history, state.NextEventId);
                Array.Copy(state.NpcPressure, npc, npc.Length);
                for (int i = 0; i < ports.Length; i++)
                {
                    var clock = state.Clocks[i];
                    _productionClock.SetValue(ports[i], clock.Production);
                    _warehouseClock.SetValue(ports[i], clock.Warehouse);
                    _warehouseSlot.SetValue(ports[i], clock.Slot);
                    _warehousePending.SetValue(ports[i], clock.Pending);
                    _warehouseBlocked.SetValue(ports[i], clock.Blocked);
                }
                return true;
            }
            catch (Exception ex) { Fault("restore native market continuation", ex); return false; }
        }
    }
}
