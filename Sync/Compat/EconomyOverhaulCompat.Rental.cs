using System;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    // Keep EO's local wallet/hull mutation out of a server world. The server checkout
    // has its own catalog, custody, settlement and receipts; these guards do not enable it.
    internal static partial class EconomyOverhaulCompat
    {
        private static void GuardNativeRentals(Harmony harmony)
        {
            if (_assembly == null) return;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) ||
                    info?.Instance == null || info.Instance.GetType().Assembly != _assembly) return;
                RegisterReleasedRentalGuards(_assembly.GetName().Version,
                    (method, guard) => Patch(harmony, "Rentals", method, prefix: guard));
            }
            catch (Exception e) { Fault("bind native rental guards", e); }
        }

        private static void RegisterReleasedRentalGuards(Version version, Action<string, string> bind)
        {
            if (version == null || version < new Version(1, 2, 4)) return;
            // Rentals.Loaded clears EO's transient home cache, then reads Current. With a copied
            // solo lease it would otherwise mark the private hull owned or erase the solo lease
            // if that ship did not load. Hide the private model instead of clearing it: every
            // reader uses the same getter, Loaded can still discard its scene references, and
            // returning to true solo automatically exposes the untouched native model.
            bind("get_Current", nameof(GuardNativeRentalChange));
            foreach (string action in new[] { "Rent", "Return" })
                bind(action, nameof(GuardNativeRentalAction));
            foreach (string ending in new[] { "ForcedEnd", "Bankruptcy", "Sank", "SinkAndCharge", "TakenByLender", "EndForUninstall" })
                bind(ending, nameof(GuardNativeRentalChange));
        }

        // An idle/failed link may still own the copied scene; it is not the player's solo world.
        private static bool RentalInServerScene => Runtime.CoopBehaviour.Instance?.HasDedicatedSceneOrTransition == true;

        private static bool GuardNativeRentalAction()
        {
            if (!AdapterOn) return true;
            try
            {
                if (!RentalInServerScene) return !IsClient;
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
                if (!RentalInServerScene && !IsClient) return true;
                __result = RentalInServerScene ? "Native rentals are not available on Dedicated worlds." : HostOnlyText;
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
            try { return !IsClient && !RentalInServerScene; }
            catch (Exception e) { Fault("guard native rental change", e); return false; }
        }
    }
}
