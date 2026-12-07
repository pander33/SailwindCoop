using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class ShatteredSeasCompat
    {
        private const int ShbaIndex = 160;
        private const int SloopIndex = 163;
        private static readonly FieldInfo CachedItemsField =
            AccessTools.Field(typeof(BoatLocalItems), "cachedItems");

        private sealed class LoadedBundle
        {
            internal AssetBundle Asset;
            internal byte[] Hash;
        }

        private static readonly Dictionary<string, LoadedBundle> Bundles =
            new Dictionary<string, LoadedBundle>(StringComparer.OrdinalIgnoreCase);

        private readonly struct BoatPackage
        {
            internal readonly int SceneIndex;
            internal readonly string Name;
            internal readonly string Guid;
            internal readonly string SceneObject;

            internal BoatPackage(int sceneIndex, string name, string guid, string sceneObject)
            {
                SceneIndex = sceneIndex;
                Name = name;
                Guid = guid;
                SceneObject = sceneObject;
            }
        }

        private static readonly BoatPackage[] BoatPackages =
        {
            new BoatPackage(153, "Veil Piercer", ModCatalog.ShatteredSeasGuid, "BOAT Shroud Large(Clone)"),
            new BoatPackage(ShbaIndex, "Sh'ba", ModCatalog.ShatteredSeasSmallGuid, "BOAT Shroud Small (160)(Clone)"),
            new BoatPackage(SloopIndex, "Sloop", ModCatalog.ShatteredSeasSmallGuid, "BOAT Shroud Small (163)(Clone)"),
        };

        internal static void CaptureWorldBoats(JoinWorldManifest manifest)
        {
            foreach (var boat in BoatPackages)
            {
                if (!Chainloader.PluginInfos.TryGetValue(boat.Guid, out var plugin) || plugin?.Instance == null ||
                    !Registered(boat)) continue;

                string problem = ReadBundle(boat, out byte[] bundleHash);
                if (problem != null) throw new InvalidDataException(problem + " on the host");
                manifest.Boats.Add(boat.SceneIndex,
                    new JoinWorldManifest.BoatRequirement(plugin.Metadata.Version.ToString(), bundleHash));
            }
        }

        private static string RequiredBoatProblem(JoinWorldManifest manifest, out bool waiting)
        {
            waiting = false;
            foreach (var requirement in manifest.Boats)
            {
                var boat = Array.Find(BoatPackages, candidate => candidate.SceneIndex == requirement.Key);
                if (boat.SceneIndex == 0) return "the host requires an unknown shared boat at scene index " + requirement.Key;
                if (!Chainloader.PluginInfos.TryGetValue(boat.Guid, out var plugin) || plugin?.Instance == null)
                    return "the host's world requires Shattered Seas with " + boat.Name + ". Install the host's package and restart";
                if (!string.Equals(plugin.Metadata.Version.ToString(), requirement.Value.Version, StringComparison.Ordinal))
                    return "the host's world requires " + boat.Name + " (Shattered Seas plugin " + requirement.Value.Version +
                        "). Install the host's package and restart";
                if (!Registered(boat))
                {
                    string bundleProblem = BundlePath(boat, out _);
                    if (bundleProblem != null) return bundleProblem;
                    waiting = true;
                    return boat.Name + " is installed but its boat has not registered in the scene";
                }
                string hashProblem = ReadBundle(boat, out byte[] localHash);
                if (hashProblem != null) return hashProblem;
                if (!ModCatalog.Equal(requirement.Value.Hash, localHash))
                    return "the " + boat.Name + " bundle differs from the host's bundle. Install the same package and restart";
            }
            return null;
        }

        internal static string WorldBoatProblem(JoinWorldManifest manifest, SaveContainer world, out bool waiting)
        {
            string required = RequiredBoatProblem(manifest, out waiting);
            if (required != null) return required;

            foreach (var boat in BoatPackages)
            {
                if (!manifest.Boats.ContainsKey(boat.SceneIndex) &&
                    (world.savedObjects?.Exists(saved => saved != null && saved.sceneIndex == boat.SceneIndex &&
                        !IsShbaMooring(manifest, saved)) == true ||
                     world.savedPrefabs?.Exists(item => item != null && item.itemParentObject == boat.SceneIndex) == true))
                    return "the save refers to boat scene index " + boat.SceneIndex + " (" + boat.Name +
                        "), but the host did not verify its registered package. Save the world again with the correct boat installed";
            }
            return null;
        }

        internal static string LiveWorldBoatProblem(JoinWorldManifest manifest, out bool localDivergence)
        {
            localDivergence = false;
            string required = RequiredBoatProblem(manifest, out _);
            if (required != null) return required;

            var objects = SaveLoadManager.instance != null ? SaveLoadManager.instance.GetCurrentObjects() : null;
            foreach (var boat in BoatPackages)
            {
                if (manifest.Boats.ContainsKey(boat.SceneIndex)) continue;
                var so = objects != null && boat.SceneIndex >= 0 && boat.SceneIndex < objects.Length
                    ? objects[boat.SceneIndex]
                    : null;
                if (so != null && Registered(boat) && LocalWorldUsesBoat(so))
                {
                    localDivergence = true;
                    return "the local world uses boat scene index " + boat.SceneIndex + " (" + boat.Name +
                        "), which the host did not verify";
                }
            }
            return null;
        }

        private static bool LocalWorldUsesBoat(SaveableObject so)
        {
            if (so == null) return false;
            if (so.extraSetting) return true;
            if (GameState.currentBoat != null && GameState.currentBoat.IsChildOf(so.transform)) return true;
            var prefabs = so.GetComponentsInChildren<SaveablePrefab>(true);
            if (prefabs != null && prefabs.Length > 0) return true;
            if (CachedItemsField != null)
            {
                foreach (var localItems in so.GetComponentsInChildren<BoatLocalItems>(true))
                {
                    if (localItems == null) continue;
                    if (CachedItemsField.GetValue(localItems) is List<SavePrefabData> list &&
                        list.Exists(item => item != null))
                        return true;
                }
            }
            return false;
        }

        private static bool Registered(BoatPackage boat)
        {
            var manager = SaveLoadManager.instance;
            var entry = manager != null ? manager.GetObject(boat.SceneIndex) : null;
            return entry != null && entry.name == boat.SceneObject && BoatLocator.FindByIndex((ushort)boat.SceneIndex) != null;
        }

        private static bool IsShbaMooring(JoinWorldManifest manifest, SaveObjectData saved)
        {
            // A Sh'ba mooring line uses slot 163, the same slot as the Sloop's hull.
            if (saved.sceneIndex != SloopIndex || saved.customization != null || !manifest.Boats.ContainsKey(ShbaIndex))
                return false;
            var manager = SaveLoadManager.instance;
            var entry = manager != null ? manager.GetObject(SloopIndex) : null;
            return entry != null && entry.name == "mooring_rope_back_right";
        }

        private static string ReadBundle(BoatPackage boat, out byte[] hash)
        {
            hash = null;
            string problem = BundlePath(boat, out string path);
            if (problem != null) return problem;
            try
            {
                hash = ModCatalog.HashFile(path);
                if (Bundles.TryGetValue(CanonicalPath(path), out var loaded) && loaded.Asset != null &&
                    (loaded.Hash == null || !ModCatalog.Equal(loaded.Hash, hash)))
                    return "the " + boat.Name + " bundle at its install path does not match the loaded bundle. Restart the game";
                return null;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ShatteredSeas] Cannot read " + path + ": " + e.Message);
                return "could not read the " + boat.Name + " bundle";
            }
        }

        private static string BundlePath(BoatPackage boat, out string path)
        {
            path = null;
            string pluginsRoot = BepInEx.Paths.PluginPath;
            if (boat.Guid == ModCatalog.ShatteredSeasGuid && File.Exists(Path.Combine(pluginsRoot, "ClipperSaveCleaner.dll")))
                return "ClipperSaveCleaner.dll prevents " + boat.Name + " from spawning. Remove it and restart";
            if (!ModCatalog.TryBoatPackage(boat.Guid, out string folder, out string bundle))
                return "unknown Shattered Seas package for " + boat.Name;
            path = Path.Combine(pluginsRoot, folder, bundle);
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length == 0) return "missing " + boat.Name + " bundle at " + folder + "/" + bundle;
                return null;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ShatteredSeas] Cannot read " + path + ": " + e.Message);
                return "could not read the " + boat.Name + " bundle at " + folder + "/" + bundle;
            }
        }

        internal static void Apply(Harmony harmony, string domain, string guid, string patchType)
        {
            if (!Chainloader.PluginInfos.TryGetValue(guid, out var info) || info?.Instance == null) return;
            var loader = info.Instance.GetType().Assembly.GetType(patchType);
            var setup = loader == null ? null : AccessTools.DeclaredMethod(loader, "ShipSetup", Type.EmptyTypes);
            if (setup == null || !setup.IsStatic || setup.ReturnType != typeof(void))
                throw new MissingMethodException(patchType, "ShipSetup");

            harmony.Patch(setup, transpiler: new HarmonyMethod(typeof(ShatteredSeasCompat), nameof(ReuseBundle)));
            PatchHealth.Report(domain, 1, 1);
        }

        private static IEnumerable<CodeInstruction> ReuseBundle(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var original = AccessTools.DeclaredMethod(typeof(AssetBundle), nameof(AssetBundle.LoadFromFile), new[] { typeof(string) });
            if (original == null) throw new MissingMethodException(typeof(AssetBundle).FullName, nameof(AssetBundle.LoadFromFile));
            var calls = code.Where(instruction => instruction.Calls(original)).ToArray();
            if (calls.Length != 1) throw new InvalidOperationException("Shattered Seas bundle load call was not found exactly once");
            calls[0].operand = AccessTools.DeclaredMethod(typeof(ShatteredSeasCompat), nameof(LoadBundle));
            return code;
        }

        // The mod runs ShipSetup on every scene load and leaves the bundle open. Reuse it on
        // Save and Join and other scene reloads so Unity does not try to open the same bundle twice.
        private static AssetBundle LoadBundle(string path)
        {
            string key = CanonicalPath(path);
            if (Bundles.TryGetValue(key, out var cached) && cached.Asset != null) return cached.Asset;

            var bundle = AssetBundle.LoadFromFile(path);
            if (bundle != null)
            {
                byte[] hash = null;
                try { hash = ModCatalog.HashFile(path); }
                catch (Exception e) { Plugin.Logger.LogWarning("[ShatteredSeas] Cannot fingerprint " + path + ": " + e.Message); }
                Bundles[key] = new LoadedBundle { Asset = bundle, Hash = hash };
            }
            return bundle;
        }

        private static string CanonicalPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }
    }
}
