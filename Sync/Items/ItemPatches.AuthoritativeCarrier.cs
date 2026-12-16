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

        private static void InstallAuthoritativeCarrier(Harmony harmony, PatchHookCatalog hooks)
        {
            bool Hook(Type type, string name, Type[] args, string prefix = null, string postfix = null)
                => hooks.Install(type, name, args, m => harmony.Patch(m,
                    prefix: prefix == null ? null : new HarmonyMethod(typeof(ItemPatches), prefix) { priority = Priority.First },
                    postfix: postfix == null ? null : new HarmonyMethod(typeof(ItemPatches), postfix) { priority = Priority.Last }));

            bool insert = Hook(typeof(CargoCarrier), "InsertItem", new[] { typeof(ShipItem) }, prefix: nameof(GuardManagedCarrierStore));
            bool withdraw = Hook(typeof(CargoCarrier), "WithdrawItem", new[] { typeof(GoPointer), typeof(int) }, prefix: nameof(GuardManagedCarrierWithdraw));
            bool pickup = Hook(typeof(GoPointer), "PickUpItem", new[] { typeof(PickupableItem) }, prefix: nameof(GuardCarrierPendingPickup));
            AuthoritativeCargoCarrierReady = insert && withdraw && pickup &&
                (!EconomyOverhaulCompat.Present || EconomyOverhaulCompat.ManagedCarrierTradeGuardReady);
            _managedCarrierUiCarrier = AccessTools.Field(typeof(CargoStorageUI), "currentCarrier");
            _managedCarrierUiButtons = AccessTools.Field(typeof(CargoStorageUI), "buttons");
            _managedCarrierPage = AccessTools.Field(typeof(CargoStorageUI), "currentPage");
            _managedCargoControls = AccessTools.Field(typeof(LookUI), "controlsText");
            Hook(typeof(CargoStorageUI), "UpdateButtons", Type.EmptyTypes, postfix: nameof(LabelManagedCarrierButtons));
            Hook(typeof(LookUI), "ShowLookText", new[] { typeof(GoPointerButton) }, postfix: nameof(LabelManagedCarrierLook));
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
            var managed = CurrentCarrierModule;
            if (managed == null) return true;
            if (!ItemSync.ApplyingCargo && !InteractionContext.Suppressed)
                managed.Select(__instance, __0, null, withdraw: false);
            return false; // Never run the native debit, including a failed quote.
        }

        private static bool GuardManagedCarrierWithdraw(CargoCarrier __instance, GoPointer __0, int __1)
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

        private static bool GuardCarrierPendingPickup()
        {
            if (InteractionContext.Suppressed) return true;
            return CurrentCarrierModule?.BlocksLocalPickup != true;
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
