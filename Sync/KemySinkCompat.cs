using System;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class KemySinkCompat
    {
        private static readonly Guid ReleasedModule = new Guid("07812805-e3c9-4420-80f5-02015afd2d15");
        private static Type _sinkLogic;
        private static FieldInfo _pointedButton;
        private static AccessTools.FieldRef<CookableFood, float> _heat;
        internal static bool Ready { get; private set; }
        internal static void SetHeat(CookableFood cook, float value) => _heat(cook) = value;

        internal static void Apply(Harmony harmony)
        {
            Ready = false;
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

            // Intercept the installed click/poll hooks even when unqualified, so known sink
            // interactions can decline instead of predicting half a transfer. Solo is untouched.
            bool bottleHook = TryPatch(harmony, bottle, nameof(BeforeClick));
            bool baseHook = TryPatch(harmony, baseItem, nameof(BeforeClick));
            bool pollHook = poll?.IsStatic == true && TryPatch(harmony, poll, nameof(BeforeKettlePoll));
            Ready = bottleHook && baseHook && pollHook && _heat != null &&
                nativeClick?.ReturnType == typeof(bool) && _pointedButton?.FieldType == typeof(GoPointerButton) &&
                ReferenceEquals(assembly, KemyFurnitureProtocol.Published180Assembly) &&
                assembly.ManifestModule.ModuleVersionId == ReleasedModule;
            Plugin.Logger.LogInfo("[KemySink] " + (Ready ? "Kemy 1.8.0 sink adapter ready." : "Sink adapter unavailable for this build."));
        }

        private static bool TryPatch(Harmony harmony, MethodInfo target, string prefix)
        {
            if (target?.ReturnType != typeof(bool)) return false;
            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(KemySinkCompat), prefix) { priority = Priority.First + 100 });
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemySink] " + target.Name + ": " + e.Message);
                return false;
            }
        }

        internal static bool IsSink(ShipItem item, int prefab) =>
            _sinkLogic != null && item is ShipItemBottle && KemySinkTransfer.IsSinkPrefab(prefab) &&
            item.GetComponent(_sinkLogic) != null;

        private static ShipItemBottle FindSink(ShipItem item)
        {
            if (_sinkLogic == null || item == null) return null;
            var logic = item.GetComponent(_sinkLogic) ?? item.GetComponentInParent(_sinkLogic) ??
                item.GetComponentInChildren(_sinkLogic);
            if (logic == null) return null;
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

        private static bool BeforeClick(ShipItem __instance, PickupableItem __0, ref bool __result)
        {
            if (CoopBehaviour.Instance?.PlayingCoop != true) return true;
            var sink = FindSink(__instance);
            var held = FindHeld(__0);
            if (sink == null || held == null) return true; // not the Kemy water interaction
            __result = false;
            if (!InteractionContext.Suppressed)
                Process(sink, held, KemySinkInput.Click);
            return false;
        }

        private static bool BeforeKettlePoll(ref bool __result)
        {
            if (CoopBehaviour.Instance?.PlayingCoop != true) return true;
            // Match the exact alternate input's pointed-item + button fallback. Never replace
            // AutoLeveler's Update, placement methods or unrelated keyboard shortcuts.
            foreach (var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
            {
                if (pointer == null || !(pointer.GetHeldItem() is ShipItemKettle held) || !held.sold) continue;
                var target = pointer.GetPointedAtItem();
                if (target == null && _pointedButton?.GetValue(pointer) is GoPointerButton button && button != null)
                    target = button.GetComponent<ShipItem>() ?? button.GetComponentInParent<ShipItem>();
                var sink = FindSink(target);
                if (sink == null) continue;
                __result = true;
                if (!InteractionContext.Suppressed)
                    Process(sink, held, KemySinkInput.LookedKettle);
                return false;
            }
            return true;
        }

        private static void Process(ShipItemBottle sink, ShipItem held, KemySinkInput input)
        {
            try { ItemSync.Instance?.TryUseKemySink(sink, held, input); }
            catch (Exception e)
            {
                // A failed bridge cannot fall through to a local-only Kemy transfer.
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
