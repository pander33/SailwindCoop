using System;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    // Economy Overhaul's own boat rental changes the wallet, the ownership of a hull and its state in one
    // local call. A server world has no such transaction, so the native rental is refused there.
    internal static partial class EconomyOverhaulCompat
    {
        // Only for the exact release these methods were checked against.
        private static void GuardNativeRentals(Harmony harmony)
        {
            if (_assembly?.GetName().Version != new Version(1, 2, 4, 0) || _state == null ||
                !TryCarrierFeeIdentity(out _, out _, out _)) return;
            foreach (string action in new[] { "Rent", "Return" })
                Patch(harmony, "Rentals", action, prefix: nameof(GuardNativeRentalAction));
            foreach (string ending in new[] { "ForcedEnd", "Bankruptcy", "Sank", "SinkAndCharge", "TakenByLender", "EndForUninstall" })
                Patch(harmony, "Rentals", ending, prefix: nameof(GuardNativeRentalChange));
        }

        private static bool GuardNativeRentalAction()
        {
            if (!AdapterOn) return true;
            try
            {
                if (!SessionGateway.IsDedicatedActive) return !IsClient;
                Notify("Native Economy Overhaul rentals are not available on Dedicated worlds.");
                return false;
            }
            catch (Exception e) { Fault("guard native rental action", e); return false; }
        }

        private static bool GuardRentalRefusal(ref string __result)
        {
            if (!AdapterOn) return true;
            try
            {
                if (!SessionGateway.IsDedicatedActive && !IsClient) return true;
                __result = SessionGateway.IsDedicatedActive ? "Native rentals are not available on Dedicated worlds." : HostOnlyText;
                return false;
            }
            catch (Exception e) { Fault("guard rental refusal", e); __result = HostOnlyText; return false; }
        }

        private static bool GuardRentalPledge(ref string __result)
        {
            if (!AdapterOn) return true;
            try { return RefuseText(ref __result); }
            catch (Exception e) { Fault("guard rental pledge", e); __result = HostOnlyText; return false; }
        }

        /// <summary>The daily charge and every ending of a rental that the player did not ask for.</summary>
        private static bool GuardNativeRentalChange()
        {
            if (!AdapterOn) return true;
            try { return !IsClient && !SessionGateway.IsDedicatedActive; }
            catch (Exception e) { Fault("guard native rental change", e); return false; }
        }
    }
}
