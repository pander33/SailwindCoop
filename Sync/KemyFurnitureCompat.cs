using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// KemyFurnitureMod (com.kemy.kemyfurniture) levels nailed furniture via AutoLeveler.ExecuteLevel
    /// by mutating transform/ItemRigidbody directly. Relay the resulting pose through ItemSync.
    /// </summary>
    public static class KemyFurnitureCompat
    {
        public const string Guid = "com.kemy.kemyfurniture";
        private const string AssemblyName = "KemyFurniture";

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get; private set; }

        private static MethodInfo _executeLevel;
        private static BepInEx.PluginInfo _plugin;
        private static float _nextUnavailableNotice;

        public static void Init()
        {
            IsInstalled = false;
            SyncEnabled = false;
            _executeLevel = null;
            _plugin = null;
            _nextUnavailableNotice = 0f;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                _plugin = info;
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
                var type = asm?.GetType("KemyFurniture.Core.AutoLeveler");
                _executeLevel = type != null ? AccessTools.Method(type, "ExecuteLevel", new[] { typeof(ShipItem) }) : null;
                SyncEnabled = _executeLevel?.ReturnType == typeof(bool);
                if (!SyncEnabled)
                    Plugin.Logger.LogWarning("[KemyFurnitureCompat] KemyFurnitureMod detected, but no supported AutoLeveler.ExecuteLevel was found.");
            }
            catch (Exception e)
            {
                SyncEnabled = false;
                Plugin.Logger.LogWarning("[KemyFurnitureCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            // Share the shop patch's startup version/MVID/file check, not its
            // spawner availability or transpiler result.
            KemyShopMeshPatch.TryInstall(harmony, _plugin, out var releasedAssembly);
            if (!SyncEnabled || _executeLevel == null) return;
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
                // Kemy 1.8.0's own BroadcastCoopState looks up the obsolete
                // com.sailwindcoop.mod / ItemSyncManager bridge. Our normal
                // ItemState works on both Classic versions; don't resurrect
                // that old bridge or install this relay twice.
                // Keep the installed variant for this process if a later
                // discovery checks a file that has changed on disk.
                if (patches?.Postfixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, alternate)) == true)
                    return;
                bool hasPrefix = prefix == null || patches?.Prefixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, prefix)) == true;
                bool hasPostfix = patches?.Postfixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, postfix)) == true;
                if (hasPrefix && hasPostfix) return;
                harmony.Patch(_executeLevel, prefix: hasPrefix ? null : new HarmonyMethod(prefix),
                    postfix: hasPostfix ? null : new HarmonyMethod(postfix));
                Plugin.Logger.LogInfo(qualified
                    ? "[KemyFurnitureCompat] Published KemyFurniture 1.8.0 detected; guarded AutoLeveler sync enabled."
                    : "[KemyFurnitureCompat] Unverified KemyFurniture build; keeping the existing Classic leveling relay.");
            }
            catch (Exception e)
            {
                SyncEnabled = false;
                Plugin.Logger.LogWarning("[KemyFurnitureCompat] Patching threw: " + e.Message);
            }
        }

        private static bool PreExecuteLevel(ShipItem __0, ref bool __result, out LevelPose __state)
        {
            __state = default;
            var coop = Runtime.CoopBehaviour.Instance;
            if (coop?.PlayingCoop != true) return true; // Leave the native Solo tool alone.
            if (InteractionContext.Suppressed)
            {
                __result = false;
                return false;
            }
            bool paused = coop.WorldGameplayPaused;
            try
            {
                // Refuse only the optional interaction, before Kemy moves
                // transforms/the physics twin. No late local edit that cannot
                // reach the host, no admission or prefab policy change.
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
            // The published native tool returns true when already level (it
            // only plays feedback). Treat that as success locally, but do
            // not publish another pose for unchanged geometry.
            if (__runOriginal && __result && __state.Changed(__0)) RelayLevelPose(__0);
        }

        private static void PostUnverifiedExecuteLevel(ShipItem __0, bool __result, bool __runOriginal)
        {
            // Preserve the pre-existing relay on other Kemy builds, without
            // applying the 1.8.0 guard or assumptions about their return value.
            if (__runOriginal && __result) RelayLevelPose(__0);
        }

        private static void RelayLevelPose(ShipItem item)
        {
            try
            {
                if (item == null || InteractionContext.Suppressed) return;
                if (Runtime.CoopBehaviour.Instance?.PlayingCoop != true) return;
                ItemSync.Instance?.NotifyItemStateChanged(item, "kemy-autolevel");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemyFurnitureCompat] PostExecuteLevel: " + e.Message);
            }
        }
    }
}
