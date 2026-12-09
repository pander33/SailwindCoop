using System;
using HarmonyLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static class DiegeticChatPatches
    {
        public static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();

            hooks.Install(typeof(ShipItemScroll), "OnPickup", Type.EmptyTypes, m =>
                harmony.Patch(m, postfix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PostScrollPickup))));
            hooks.Install(typeof(ShipItemScroll), "OnDrop", Type.EmptyTypes, m =>
                harmony.Patch(m, postfix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PostScrollDrop))));
            hooks.Install(typeof(ShipItemScroll), "OnScroll", new[] { typeof(float) }, m =>
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PreScrollWheel))));
            hooks.Install(typeof(ShipItem), "OnAltActivate", Type.EmptyTypes, m =>
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PreShipItemAltActivate))));
            hooks.Install(typeof(ShipItemInkSet), "AllowOnItemClick", new[] { typeof(GoPointerButton) }, m =>
                harmony.Patch(m, postfix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PostInkSetAllowOnItemClick))));
            hooks.Install(typeof(ShipItem), "OnItemClick", new[] { typeof(PickupableItem) }, m =>
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PreShipItemOnItemClick))));

            Type keys = typeof(GameInput);
            hooks.Install(keys, "GetKey", new[] { typeof(InputName) }, m =>
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PreGameInputBool))));
            hooks.Install(keys, "GetKeyDown", new[] { typeof(InputName) }, m =>
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PreGameInputBool))));
            hooks.Install(keys, "GetKeyUp", new[] { typeof(InputName) }, m =>
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PreGameInputBool))));
            hooks.Install(typeof(InventoryHotkeys), "Update", Type.EmptyTypes, m =>
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(DiegeticChatPatches), nameof(PreInventoryHotkeysUpdate))));

            PatchHealth.Report("HeraldChat", hooks);
            Plugin.Logger.LogInfo("[HeraldChat] " + hooks.Detail);
        }

        private static void PostScrollPickup(ShipItemScroll __instance)
        {
            try
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                if (coop != null && coop.Chat != null) coop.Chat.OnScrollPickup(__instance);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[HeraldChat] PostScrollPickup: " + e.Message); }
        }

        private static void PostScrollDrop(ShipItemScroll __instance)
        {
            try
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                if (coop != null && coop.Chat != null) coop.Chat.OnScrollDrop(__instance);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[HeraldChat] PostScrollDrop: " + e.Message); }
        }

        private static bool PreScrollWheel(ShipItemScroll __instance, float __0)
        {
            try
            {
                DiegeticChatSync chat = CoopBehaviour.Instance != null ? CoopBehaviour.Instance.Chat : null;
                if (chat != null && chat.TryHandleScrollWheel(__instance, __0))
                    return false;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[HeraldChat] PreScrollWheel: " + e.Message); }
            return true;
        }

        private static bool PreShipItemAltActivate(ShipItem __instance)
        {
            try
            {
                DiegeticChatSync chat = CoopBehaviour.Instance != null ? CoopBehaviour.Instance.Chat : null;
                if (chat == null) return true;
                if (__instance is ShipItemScroll scroll && chat.TryHandleScrollAltActivate(scroll))
                    return false;
                if (__instance is ShipItemInkSet && chat.TryHandleInkAltActivate())
                    return false;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[HeraldChat] PreShipItemAltActivate: " + e.Message); }
            return true;
        }

        private static void PostInkSetAllowOnItemClick(GoPointerButton __0, ref bool __result)
        {
            if (__result) return;
            try
            {
                if (__0 is ShipItemScroll scroll && scroll.sold)
                {
                    CoopBehaviour coop = CoopBehaviour.Instance;
                    if (coop != null && coop.PlayingCoop && coop.Chat != null &&
                        (coop.Chat.Model.ChatEnabled || coop.Chat.Model.EntryCount > 0))
                    {
                        __result = true;
                    }
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[HeraldChat] PostInkSetAllowOnItemClick: " + e.Message); }
        }

        private static bool PreShipItemOnItemClick(ShipItem __instance, PickupableItem __0, ref bool __result)
        {
            if (!(__instance is ShipItemScroll scroll) || !(__0 is ShipItemInkSet ink))
                return true;
            try
            {
                DiegeticChatSync chat = CoopBehaviour.Instance != null ? CoopBehaviour.Instance.Chat : null;
                if (chat != null && chat.TryHandleInkClickOnScroll(scroll, ink))
                {
                    __result = false;
                    return false;
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[HeraldChat] PreShipItemOnItemClick: " + e.Message); }
            return true;
        }

        private static bool PreGameInputBool(ref bool __result)
        {
            if (!DiegeticChatSync.IsComposingFast) return true;
            __result = false;
            return false;
        }

        private static bool PreInventoryHotkeysUpdate()
        {
            if (DiegeticChatSync.IsComposingFast) return false;
            try
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                if (coop != null && coop.MenuTypingText)
                    return false;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[HeraldChat] PreInventoryHotkeysUpdate: " + e.Message); }
            return true;
        }
    }
}
