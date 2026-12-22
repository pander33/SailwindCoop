using System;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class KemySinkCompat
    {
        private static Type _sinkLogic;
        private static bool _bottleRoute;
        private static FieldInfo _pointedButton;
        private static AccessTools.FieldRef<CookableFood, float> _heat;
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(KemyFurnitureCompat.Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;
        internal static void SetHeat(CookableFood cook, float value) => _heat(cook) = value;

        internal static void Apply(Harmony harmony)
        {
            Ready = _bottleRoute = false;
            if (!Chainloader.PluginInfos.TryGetValue(KemyFurnitureCompat.Guid, out var info) || info.Instance == null)
                return;
            var assembly = info.Instance.GetType().Assembly;
            _sinkLogic = assembly.GetType("KemyFurniture.Items.SinkCabinet.SinkCabinetLogic", false);
            if (_sinkLogic == null || !typeof(MonoBehaviour).IsAssignableFrom(_sinkLogic)) return;

            var args = new[] { typeof(PickupableItem) };
            var bottle = AccessTools.DeclaredMethod(typeof(ShipItemBottle), "OnItemClick", args);
            var baseItem = AccessTools.DeclaredMethod(typeof(ShipItem), "OnItemClick", args);
            var leveler = assembly.GetType("KemyFurniture.Core.AutoLeveler", false);
            var poll = leveler == null ? null : AccessTools.DeclaredMethod(leveler,
                "TryFillHeldKettleFromLookedSink", Type.EmptyTypes);
            var nativeClick = AccessTools.DeclaredMethod(_sinkLogic, "OnItemClick", new[] { typeof(ShipItem), typeof(PickupableItem) });
            _pointedButton = AccessTools.Field(typeof(GoPointer), "pointedAtButton");
            try { _heat = AccessTools.FieldRefAccess<CookableFood, float>("currentHeat"); }
            catch (Exception e) { Plugin.Logger.LogWarning("[KemySink] Kettle heat: " + e.Message); }

            // HarmonyX visits remaining prefixes even after a prefix returns false.
            // Own the native callback boundary before claiming either stock click.
            bool vendorGuard = nativeClick?.IsStatic == false && TryPatch(harmony, nativeClick, nameof(BeforeVendorClick));
            _bottleRoute = vendorGuard && TryPatch(harmony, bottle, nameof(BeforeClick));
            bool baseHook = vendorGuard && TryPatch(harmony, baseItem, nameof(BeforeClick));
            bool pollHook = poll?.IsStatic == true && TryPatch(harmony, poll, nameof(BeforeKettlePoll));
            Ready = vendorGuard && _bottleRoute && baseHook && pollHook && _heat != null &&
                _pointedButton?.FieldType == typeof(GoPointerButton) &&
                ReferenceEquals(assembly, KemyFurnitureProtocol.Published180Assembly) && KemyFurnitureProtocol.Published180ContentReady;
            Plugin.Logger.LogInfo("[KemySink] " + (_adapterReady ? "Kemy 1.8.0 sink adapter ready." : "Sink adapter unavailable for this build."));
        }

        private static bool TryPatch(Harmony harmony, MethodInfo target, string prefix)
        {
            if (target?.ReturnType != typeof(bool)) return false;
            try
            {
                var callback = AccessTools.DeclaredMethod(typeof(KemySinkCompat), prefix);
                if (callback == null) return false;
                if (!HasPrefix(harmony, target, callback))
                    harmony.Patch(target, prefix: new HarmonyMethod(callback) { priority = Priority.First + 100 });
                return HasPrefix(harmony, target, callback);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemySink] " + target.Name + ": " + e.Message);
                return false;
            }
        }

        private static bool HasPrefix(Harmony harmony, MethodInfo target, MethodInfo callback) =>
            Harmony.GetPatchInfo(target)?.Prefixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, callback)) == true;

        internal static bool IsSink(ShipItem item, int prefab) =>
            _sinkLogic != null && item is ShipItemBottle && KemySinkTransfer.IsSinkPrefab(prefab) &&
            item.GetComponent(_sinkLogic) != null;

        private static ShipItemBottle FindSink(ShipItem item)
        {
            if (_sinkLogic == null || item == null) return null;
            var logic = item.GetComponent(_sinkLogic) ?? item.GetComponentInParent(_sinkLogic) ??
                item.GetComponentInChildren(_sinkLogic);
            return ResolveSink(logic);
        }

        private static ShipItemBottle ResolveSink(Component logic)
        {
            if (logic == null || !ModApi.ModSyncOwnership.AdapterMayRun(KemyFurnitureCompat.Guid)) return null;
            var bottle = logic.GetComponent<ShipItemBottle>();
            var identity = logic.GetComponent<SaveablePrefab>();
            return identity != null && IsSink(bottle, identity.prefabIndex) ? bottle : null;
        }

        private static ShipItem FindHeld(PickupableItem item)
        {
            if (item == null) return null;
            if (item is ShipItemBottle || item is ShipItemKettle || item is ShipItemSoup) return (ShipItem)item;
            return FindHeld<ShipItemBottle>(item) ?? FindHeld<ShipItemKettle>(item) ?? FindHeld<ShipItemSoup>(item);
        }

        private static ShipItem FindHeld<T>(PickupableItem item) where T : ShipItem =>
            item.GetComponent<T>() ?? item.GetComponentInParent<T>() ?? item.GetComponentInChildren<T>();

        internal static bool OwnsBottleClick(ShipItemBottle target, PickupableItem held) =>
            _bottleRoute && (SessionGateway.IsGameplayConnected() || SessionGateway.IsGuestWorld()) &&
            FindSink(target) != null && FindHeld(held) != null;

        private static bool BeforeClick(ShipItem __instance, PickupableItem __0, ref bool __result, bool __runOriginal)
        {
            try
            {
                bool live = SessionGateway.IsGameplayConnected();
                if (!__runOriginal || (!live && !SessionGateway.IsGuestWorld())) return true;
                var sink = FindSink(__instance);
                var held = FindHeld(__0);
                if (sink == null || held == null) return true;
                __result = false;
                if (live && !InteractionContext.Suppressed && !ItemOperationCapture.Absorb())
                    Process(sink, held, KemySinkInput.Click);
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemySink] BeforeClick: " + e.Message);
                return true;
            }
        }

        private static bool BeforeVendorClick(Component __instance, PickupableItem __1, ref bool __result)
        {
            try
            {
                if ((!SessionGateway.IsGameplayConnected() && !SessionGateway.IsGuestWorld()) ||
                    ResolveSink(__instance) == null || FindHeld(__1) == null)
                    return true;
                __result = true;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemySink] BeforeVendorClick: " + e.Message);
                return true;
            }
        }

        private static bool BeforeKettlePoll(ref bool __result, bool __runOriginal)
        {
            try
            {
                bool live = SessionGateway.IsGameplayConnected();
                if (!__runOriginal || (!live && !SessionGateway.IsGuestWorld())) return true;
                foreach (var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
                {
                    if (pointer == null) continue;
                    var pickup = pointer.GetHeldItem();
                    var held = pickup != null ? pickup.GetComponent<ShipItemKettle>() : null;
                    if (held == null || !held.sold) continue;
                    var target = pointer.GetPointedAtItem();
                    if (target == null && _pointedButton?.GetValue(pointer) is GoPointerButton button && button != null)
                        target = button.GetComponent<ShipItem>() ?? button.GetComponentInParent<ShipItem>();
                    var sink = FindSink(target);
                    if (sink == null) continue;
                    __result = true;
                    if (live && !InteractionContext.Suppressed && !ItemOperationCapture.Absorb())
                        Process(sink, held, KemySinkInput.LookedKettle);
                    return false;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemySink] BeforeKettlePoll: " + e.Message);
            }
            return true;
        }

        private static void Process(ShipItemBottle sink, ShipItem held, KemySinkInput input)
        {
            try { ItemSync.Instance?.TryUseKemySink(sink, held, input); }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemySink] " + e);
                Notify("Sink interaction is unavailable.");
            }
        }

        internal static void Notify(string text)
        {
            try { NotificationUi.instance?.ShowNotification(text); } catch { }
        }
    }
}
