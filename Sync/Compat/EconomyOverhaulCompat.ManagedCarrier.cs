using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static FieldInfo _managedBatchCarrier;
        internal static bool ManagedCarrierTradeGuardReady { get; private set; }

        private static void ApplyManagedCarrierTradeGuard(Harmony harmony, ref int ok, ref int total)
        {
            total++;
            try
            {
                if (_assembly.GetName().Version != new Version(1, 2, 4, 0) || _tradeQuote == null ||
                    _tradeUnits == null || _tradeCargo?.FieldType != typeof(Good)) return;
                _managedBatchCarrier = Field("TradeBatch", "Carrier");
                var action = T("TradeAction");
                if (_managedBatchCarrier?.FieldType != typeof(CargoCarrier) || action == null || !action.IsEnum) return;
                var args = new[] { typeof(EconomyUI), action, typeof(int) };
                var execute = AccessTools.DeclaredMethod(T("BulkTrade"), "Execute", args);
                var parameters = _tradeQuote.GetParameters();
                if (execute?.IsStatic != true || execute.ReturnType != typeof(void) || !_tradeQuote.IsStatic ||
                    _tradeQuote.ReturnType != _managedBatchCarrier.DeclaringType || parameters.Length != args.Length)
                    return;
                for (int i = 0; i < args.Length; i++)
                    if (parameters[i].ParameterType != args[i]) return;
                var guard = AccessTools.DeclaredMethod(typeof(EconomyOverhaulCompat), nameof(GuardManagedCarrierTrade));
                if (guard == null) return;
                harmony.Patch(execute, prefix: new HarmonyMethod(guard) { priority = Priority.First });
                ManagedCarrierTradeGuardReady = ItemPatches.HasAuthoritativeCarrierPrefix(harmony, execute, guard);
                if (!ManagedCarrierTradeGuardReady) return;
                ok++;
            }
            catch (Exception ex) { Fault("managed carrier bulk guard installation", ex); }
        }

        // EO's bulk order stages and detaches cart goods directly, before any
        // CargoCarrier.Insert/Withdraw hook sees them. Quote only to identify
        // that route, never to substitute a client's fee for a server decision.
        private static bool GuardManagedCarrierTrade(object[] __args)
        {
            var dedicated = CoopBehaviour.Instance?.Dedicated;
            if (dedicated == null || !dedicated.IsActive || !dedicated.SupportsAuthoritativeCargoCarrierFees) return true;
            try
            {
                if (ManagedCarrierTradeGuardReady && __args?.Length == 3)
                {
                    var quote = _tradeQuote.Invoke(null, __args);
                    if (quote != null && !UsesManagedCarrier(quote)) return true;
                }
            }
            catch (Exception ex) { Fault("managed carrier bulk guard", ex); }
            Notify("Use the cart controls for server-priced storage, or switch the trade book to the warehouse.");
            return false;
        }

        private static bool UsesManagedCarrier(object quote)
        {
            if (_managedBatchCarrier.GetValue(quote) is CargoCarrier carrier && carrier != null) return true;
            if (!(_tradeUnits.GetValue(quote) is IEnumerable units)) return true;
            foreach (var unit in units)
            {
                if (unit == null || !(_tradeCargo.GetValue(unit) is Good cargo) || cargo == null) continue;
                var item = cargo.GetComponent<ShipItem>();
                if (item != null && ItemComponents.Read<CargoCarrier>(item, "currentCargoCarrier") != null) return true;
            }
            return false;
        }
    }
}
