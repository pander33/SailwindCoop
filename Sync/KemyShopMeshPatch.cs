using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class KemyShopMeshPatch
    {
        private const string SpawnerType = "KemyFurniture.ShopStallInjection";
        private static bool _applied;

        // Return the verified loaded assembly even when the optional shop
        // transpiler cannot apply. Other adapters can share this startup proof.
        internal static void TryInstall(Harmony harmony, PluginInfo plugin, out Assembly releasedAssembly)
        {
            releasedAssembly = null;
            if (plugin == null) return;
            MethodInfo target = null;
            MethodInfo patch = null;
            bool attemptedInstall = false;
            try
            {
                var assembly = plugin.Instance?.GetType().Assembly;
                if (assembly == null || assembly.GetName().Name != "KemyFurniture" ||
                    string.IsNullOrEmpty(plugin.Location) || string.IsNullOrEmpty(assembly.Location) ||
                    !string.Equals(Path.GetFullPath(plugin.Location), Path.GetFullPath(assembly.Location),
                        StringComparison.OrdinalIgnoreCase) ||
                    !KemyShopMeshContract.IsReleasedBuild(plugin.Metadata.Version, assembly.ManifestModule.ModuleVersionId, plugin.Location))
                {
                    Warn("the loaded Furniture plugin is not the verified 1.8.0 build");
                    return;
                }
                releasedAssembly = assembly;

                patch = AccessTools.DeclaredMethod(typeof(KemyShopMeshPatch), nameof(UseSharedPreviewMesh));
                var type = assembly.GetType(SpawnerType);
                target = type?.GetMethod("CreateShopItemSpawner",
                    BindingFlags.DeclaredOnly | BindingFlags.NonPublic | BindingFlags.Static, null,
                    new[] { typeof(Transform), typeof(string), typeof(Vector3), typeof(Quaternion), typeof(GameObject) }, null);
                if (target == null || target.ReturnType != typeof(void) || target.ContainsGenericParameters || patch == null)
                {
                    Warn("the expected shop spawner method was not found");
                    return;
                }

                if (Harmony.GetPatchInfo(target)?.Transpilers.Any(x => x.PatchMethod == patch) == true) return;
                if (!KemyShopMeshContract.TryUseSharedMesh(PatchProcessor.GetOriginalInstructions(target),
                    typeof(GameObject), typeof(MeshFilter), out _))
                {
                    Warn("the original shop mesh copy differs from the verified layout");
                    return;
                }

                _applied = false;
                attemptedInstall = true;
                harmony.Patch(target, transpiler: new HarmonyMethod(patch) { priority = Priority.Last });
                if (_applied)
                {
                    Plugin.Logger.LogInfo("[KemyFurnitureCompat] Shop displays now use shared meshes without changing registered furniture.");
                    return;
                }
                Warn("the shop mesh copy changed while patching");
            }
            catch (Exception e)
            {
                _applied = false;
                Warn(e.GetType().Name + ": " + e.Message);
            }

            // Do not leave an ineffective transpiler registered if another patch changed the shape.
            if (attemptedInstall)
            {
                try { harmony.Unpatch(target, patch); }
                catch (Exception e) { Warn("could not remove the inactive shop patch: " + e.GetType().Name); }
            }
        }

        private static IEnumerable<CodeInstruction> UseSharedPreviewMesh(IEnumerable<CodeInstruction> instructions)
        {
            var body = new List<CodeInstruction>(instructions);
            bool previouslyApplied = _applied;
            _applied = KemyShopMeshContract.TryUseSharedMesh(body, typeof(GameObject), typeof(MeshFilter), out var rewritten);
            if (!_applied && previouslyApplied) Warn("another runtime patch changed the shop mesh copy");
            return _applied ? rewritten : body;
        }

        private static void Warn(string reason)
            => Plugin.Logger.LogWarning("[KemyFurnitureCompat] Optional shared-mesh fix was not applied: " + reason +
                ". Other compatibility checks are unchanged.");
    }
}