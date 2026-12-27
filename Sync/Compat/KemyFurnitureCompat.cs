using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// KemyFurnitureMod (com.kemy.kemyfurniture):
    /// - Shared shop display mesh transpiler for published 1.8.0 and 1.8.1 (KemyShopMeshPatch);
    /// - Guarded AutoLeveler.ExecuteLevel pose relay (refuses leveling while paused or unsynced);
    /// - SinkCabinet (KemySinkCompat) and Portable Bilge Pump (KemyPortableBilgePump) coordination.
    /// </summary>
    public static class KemyFurnitureCompat
    {
        public const string Guid = "com.kemy.kemyfurniture";
        private const string AssemblyName = "KemyFurniture";

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private static MethodInfo _executeLevel;
        private static BepInEx.PluginInfo _plugin;
        private static float _nextUnavailableNotice;

        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            _executeLevel = null;
            _plugin = null;
            _nextUnavailableNotice = 0f;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                _plugin = info;
                KemyFurnitureProtocol.Initialize();
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
                var type = asm?.GetType("KemyFurniture.Core.AutoLeveler");
                _executeLevel = type != null ? AccessTools.Method(type, "ExecuteLevel", new[] { typeof(ShipItem) }) : null;
                _syncEnabled = _executeLevel?.ReturnType == typeof(bool);
                if (!_syncEnabled)
                    Plugin.Logger.LogWarning("[KemyFurnitureCompat] KemyFurnitureMod detected, but no supported AutoLeveler.ExecuteLevel was found.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[KemyFurnitureCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            KemyShopMeshPatch.TryInstall(harmony, _plugin, out var releasedAssembly);
            KemySinkCompat.Apply(harmony);
            if (!_syncEnabled || _executeLevel == null) return;
            try
            {
                bool qualified = _executeLevel.IsStatic && releasedAssembly != null &&
                    ReferenceEquals(_executeLevel.DeclaringType?.Assembly, releasedAssembly);
                var prefix = qualified ? AccessTools.DeclaredMethod(typeof(KemyFurnitureCompat), nameof(PreExecuteLevel)) : null;
                var guarded = AccessTools.DeclaredMethod(typeof(KemyFurnitureCompat), nameof(PostExecuteLevel));
                var unverified = AccessTools.DeclaredMethod(typeof(KemyFurnitureCompat), nameof(PostUnverifiedExecuteLevel));
                var postfix = qualified ? guarded : unverified;
                var alternate = qualified ? unverified : guarded;
                var patches = Harmony.GetPatchInfo(_executeLevel);
                if (patches?.Postfixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, alternate)) == true)
                    return;
                bool hasPrefix = prefix == null || patches?.Prefixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, prefix)) == true;
                bool hasPostfix = patches?.Postfixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, postfix)) == true;
                if (hasPrefix && hasPostfix) return;
                harmony.Patch(_executeLevel, prefix: hasPrefix ? null : new HarmonyMethod(prefix),
                    postfix: hasPostfix ? null : new HarmonyMethod(postfix));
                Plugin.Logger.LogInfo(qualified
                    ? "[KemyFurnitureCompat] Published KemyFurniture release detected; guarded AutoLeveler sync enabled."
                    : "[KemyFurnitureCompat] Unverified KemyFurniture build; keeping baseline leveling relay.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[KemyFurnitureCompat] Patching threw: " + e.Message);
            }
        }

        private static bool PreExecuteLevel(ShipItem __0, ref bool __result, out LevelPose __state)
        {
            __state = default;
            var coop = Runtime.CoopBehaviour.Instance;
            bool inNetworkWorld = SessionGateway.IsGuestWorld();
            bool live = SessionGateway.IsGameplayConnected();
            if (coop == null || (!live && !inNetworkWorld) || !ModApi.ModSyncOwnership.AdapterMayRun(Guid)) return true;
            if (!live || InteractionContext.Suppressed)
            {
                __result = false;
                return false;
            }
            bool paused = coop.WorldGameplayPaused;
            try
            {
                if (!paused && ItemSync.Instance?.CanRelayKemyAutoLevel(__0) == true)
                {
                    __state = new LevelPose(__0);
                    return true;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemyFurnitureCompat] PreExecuteLevel: " + e.Message);
            }
            __result = false;
            if (Time.unscaledTime >= _nextUnavailableNotice)
            {
                _nextUnavailableNotice = Time.unscaledTime + 2f;
                coop.ShowToast(paused
                    ? "Resume the co-op world before levelling furniture."
                    : "Furniture is not ready to level in co-op. Nail it in place, let it sync, then try again.");
            }
            return false;
        }

        private readonly struct LevelPose
        {
            private readonly ShipItem _item;
            private readonly Vector3 _position;
            private readonly Quaternion _rotation;

            internal LevelPose(ShipItem item)
            {
                _item = item;
                _position = item.transform.position;
                _rotation = item.transform.rotation;
            }

            internal bool Changed(ShipItem item) => item != null && ReferenceEquals(_item, item) &&
                (!_position.Equals(item.transform.position) || !_rotation.Equals(item.transform.rotation));
        }

        private static void PostExecuteLevel(ShipItem __0, bool __result, bool __runOriginal, LevelPose __state)
        {
            if (__runOriginal && __result && __state.Changed(__0)) RelayLevelPose(__0);
        }

        private static void PostUnverifiedExecuteLevel(ShipItem __0, bool __result, bool __runOriginal)
        {
            if (__runOriginal && __result) RelayLevelPose(__0);
        }

        private static void RelayLevelPose(ShipItem item)
        {
            try
            {
                if (item == null || InteractionContext.Suppressed || !ModApi.ModSyncOwnership.AdapterMayRun(Guid)) return;
                if (!SessionGateway.IsGameplayConnected()) return;
                ItemSync.Instance?.NotifyItemStateChanged(item, "kemy-autolevel");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemyFurnitureCompat] PostExecuteLevel: " + e.Message);
            }
        }
    }
}
