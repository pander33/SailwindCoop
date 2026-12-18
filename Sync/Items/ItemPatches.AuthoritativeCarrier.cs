using System;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public static partial class ItemPatches
    {
        private static System.Reflection.FieldInfo _managedCarrierUiCarrier, _managedCarrierUiButtons, _managedCarrierPage;
        private static System.Reflection.FieldInfo _managedCargoControls;

        private static void InstallAuthoritativeCarrier(Harmony harmony)
        {
            // The ordinary item catalog already registers all three native debit/pickup targets.
            // Its cached Ready entry does not run our separate installer. Require actual
            // Harmony registration of each managed prefix before advertising this mode.
            var hooks = new PatchHookCatalog();
            bool Hook(Type type, string name, Type[] args, string prefix = null, string postfix = null)
            {
                var prefixMethod = prefix == null ? null : AccessTools.DeclaredMethod(typeof(ItemPatches), prefix);
                var postfixMethod = postfix == null ? null : AccessTools.DeclaredMethod(typeof(ItemPatches), postfix);
                if ((prefix != null && prefixMethod == null) || (postfix != null && postfixMethod == null)) return false;
                return hooks.Install(type, name, args, m =>
                {
                    harmony.Patch(m,
                        prefix: prefixMethod == null ? null : new HarmonyMethod(prefixMethod) { priority = Priority.First },
                        postfix: postfixMethod == null ? null : new HarmonyMethod(postfixMethod) { priority = Priority.Last });
                    if (prefixMethod != null && !HasAuthoritativeCarrierPrefix(harmony, m, prefixMethod))
                        throw new InvalidOperationException("Managed carrier guard registration not found: " + prefix);
                });
            }

            bool insert = Hook(typeof(CargoCarrier), "InsertItem", new[] { typeof(ShipItem) }, prefix: nameof(GuardManagedCarrierStore));
            bool withdraw = Hook(typeof(CargoCarrier), "WithdrawItem", new[] { typeof(GoPointer), typeof(int) }, prefix: nameof(GuardManagedCarrierWithdraw));
            bool pickup = Hook(typeof(GoPointer), "PickUpItem", new[] { typeof(PickupableItem) }, prefix: nameof(GuardCarrierPendingPickup));
            // EO installs its additional native guard later, in CoopBehaviour.Start.
            _authoritativeCarrierBaseReady = insert && withdraw && pickup;
            _managedCarrierUiCarrier = AccessTools.Field(typeof(CargoStorageUI), "currentCarrier");
            _managedCarrierUiButtons = AccessTools.Field(typeof(CargoStorageUI), "buttons");
            _managedCarrierPage = AccessTools.Field(typeof(CargoStorageUI), "currentPage");
            _managedCargoControls = AccessTools.Field(typeof(LookUI), "controlsText");
            Hook(typeof(CargoStorageUI), "UpdateButtons", Type.EmptyTypes, postfix: nameof(LabelManagedCarrierButtons));
            Hook(typeof(LookUI), "ShowLookText", new[] { typeof(GoPointerButton) }, postfix: nameof(LabelManagedCarrierLook));
        }

        internal static bool HasAuthoritativeCarrierPrefix(Harmony harmony, System.Reflection.MethodBase target,
            System.Reflection.MethodInfo prefix)
        {
            var patches = Harmony.GetPatchInfo(target);
            if (patches == null) return false;
            foreach (var patch in patches.Prefixes)
                if (patch.owner == harmony.Id && patch.PatchMethod == prefix && patch.priority == Priority.First) return true;
            return false;
        }

        private static DedicatedCarrierModule CurrentCarrierModule
        {
            get
            {
                var dedicated = CoopBehaviour.Instance?.Dedicated;
                return dedicated != null && dedicated.IsActive && dedicated.SupportsAuthoritativeCargoCarrierFees ? dedicated.Carrier : null;
            }
        }

        private static bool GuardManagedCarrierStore(CargoCarrier __instance, ShipItem __0)
        {
            try
            {
                var managed = CurrentCarrierModule;
                if (managed == null) return true;
                if (!ItemSync.ApplyingCargo && !InteractionContext.Suppressed)
                    managed.Select(__instance, __0, null, withdraw: false);
                return false; // Never run the native debit, including a failed quote.
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Carrier] GuardManagedCarrierStore: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
        }

        private static bool GuardManagedCarrierWithdraw(CargoCarrier __instance, GoPointer __0, int __1)
        {
            try
            {
                var managed = CurrentCarrierModule;
                if (managed == null) return true;
                if (!ItemSync.ApplyingCargo && !InteractionContext.Suppressed)
                {
                    var list = __instance != null ? __instance.cargo : null;
                    var item = list != null && __1 >= 0 && __1 < list.Count ? list[__1] : null;
                    managed.Select(__instance, item, __0, withdraw: true);
                }
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Carrier] GuardManagedCarrierWithdraw: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
        }

        private static bool GuardCarrierPendingPickup()
        {
            try
            {
                if (InteractionContext.Suppressed) return true;
                return CurrentCarrierModule?.BlocksLocalPickup != true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Carrier] GuardCarrierPendingPickup: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
        }

        private static void LabelManagedCarrierButtons(CargoStorageUI __instance)
        {
            var managed = CurrentCarrierModule;
            if (managed == null || __instance == null) return;
            try
            {
                var carrier = _managedCarrierUiCarrier?.GetValue(__instance) as CargoCarrier;
                if (carrier == null || carrier.cargo == null ||
                    !(_managedCarrierUiButtons?.GetValue(__instance) is CargoStorageUIButton[] buttons)) return;
                int page = _managedCarrierPage?.GetValue(__instance) is int p ? p : 0;
                for (int i = 0; i < buttons.Length; i++)
                {
                    int index = page * buttons.Length + i;
                    var button = buttons[i];
                    if (button != null && button.gameObject.activeSelf && index >= 0 && index < carrier.cargo.Count)
                        button.SetPriceString(managed.FeeHint(carrier, carrier.cargo[index], withdraw: true));
                }
            }
            catch (Exception ex) { WarnPatch("[Items] Managed carrier button label: " + ex.Message); }
        }

        private static void LabelManagedCarrierLook(LookUI __instance, GoPointerButton __0)
        {
            var managed = CurrentCarrierModule;
            if (managed == null || __instance == null || __0 == null || CargoStorageUI.instance == null) return;
            try
            {
                var controls = _managedCargoControls?.GetValue(__instance) as TextMesh;
                // Only replace the game's native carrier hint; keep the other
                // control/ownership/text lines and vanilla screens untouched.
                string text = controls != null ? controls.text : null;
                if (text == null || (!text.StartsWith("pick up\nload ", StringComparison.Ordinal) &&
                    !text.StartsWith("pick up\ntransport for ", StringComparison.Ordinal))) return;
                var carrier = _managedCarrierUiCarrier?.GetValue(CargoStorageUI.instance) as CargoCarrier;
                var item = __0.GetComponent<ShipItem>();
                if (carrier != null && item != null)
                    controls.text = "pick up\n" + managed.FeeHint(carrier, item, withdraw: false);
            }
            catch (Exception ex) { WarnPatch("[Items] Managed carrier look label: " + ex.Message); }
        }
    }
}
