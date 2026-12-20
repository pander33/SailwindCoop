using System;
using System.IO;
using System.Reflection;
using BepInEx.Bootstrap;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Optional wire capability, not a condition of Classic admission. Each
    // concrete interaction must additionally qualify its own native entry points.
    internal static class KemyFurnitureProtocol
    {
        private static Assembly _inspected;
        internal static Assembly Published180Assembly { get; private set; }
        internal static bool Published180ContentReady { get; private set; }

        // Called from normal patch startup. All use sites, including pump Update,
        // only read cached material identity and exact adapter readiness.
        internal static void Initialize()
        {
            if (!Chainloader.PluginInfos.TryGetValue(KemyFurnitureCompat.Guid, out var info) ||
                info?.Instance == null) return;
            var assembly = info.Instance.GetType().Assembly;
            if (ReferenceEquals(_inspected, assembly)) return;
            _inspected = assembly;
            Published180Assembly = null;
            Published180ContentReady = false;
            try
            {
                if (assembly.GetName().Name == "KemyFurniture" &&
                    !string.IsNullOrEmpty(assembly.Location) && !string.IsNullOrEmpty(info.Location) &&
                    string.Equals(Path.GetFullPath(assembly.Location), Path.GetFullPath(info.Location),
                        StringComparison.OrdinalIgnoreCase) &&
                    KemyShopMeshContract.IsReleasedBuild(info.Metadata.Version,
                        assembly.ManifestModule.ModuleVersionId, info.Location))
                {
                    Published180Assembly = assembly;
                    bool publishedBundle = KemyPublishedContent.MatchesSiblingBundle(info.Location);
                    Published180ContentReady = publishedBundle && HasLoadedNativeAssets(assembly);
                    if (publishedBundle && !Published180ContentReady)
                        Plugin.Logger.LogWarning("[KemyFurnitureProtocol] Kemy's runtime did not load the expected sink and pump assets; optional sync stays off.");
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemyFurnitureProtocol] Could not verify installed release files: " + e.Message);
            }
            if (!Published180ContentReady)
                Plugin.Logger.LogInfo("[KemyFurnitureProtocol] Optional interactions require the published Kemy 1.8.0 DLL and asset bundle.");
        }

        // Kemy's Awake loads and configures these four authored prefab roots before Co-op
        // (a soft dependency). Do not wait for, change, or require the world's prefab directory.
        private static bool HasLoadedNativeAssets(Assembly assembly)
        {
            const BindingFlags staticProperty = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
            var plugin = assembly.GetType("KemyFurniture.FurniturePlugin", false);
            var bundle = plugin?.GetProperty("MainAssetBundle", staticProperty);
            var prefabs = plugin?.GetProperty("LoadedPrefabs", staticProperty);
            if (bundle?.PropertyType != typeof(AssetBundle) || prefabs?.PropertyType != typeof(GameObject[]) ||
                !(bundle.GetValue(null, null) is AssetBundle loaded) || loaded == null ||
                !(prefabs.GetValue(null, null) is GameObject[] entries)) return false;

            var sinkType = assembly.GetType("KemyFurniture.Items.SinkCabinet.SinkCabinetLogic", false);
            var pumpType = assembly.GetType("KemyFurniture.Items.BilgePumpItem.BilgePumpItemLogic", false);
            if (sinkType == null || pumpType == null) return false;
            int mask = 0;
            foreach (var entry in entries)
            {
                if (entry == null) continue;
                var identity = entry.GetComponent<SaveablePrefab>();
                if (identity == null) continue;
                int bit = KemyPublishedContent.PrefabBit(identity.prefabIndex);
                if (bit == 0) continue;
                if ((mask & bit) != 0) return false;
                if (identity.prefabIndex == PortablePumpTarget.Prefab)
                {
                    if (entry.GetComponent<ShipItem>() == null || entry.GetComponent(pumpType) == null ||
                        entry.GetComponentInChildren<BilgePump>(true) == null) return false;
                }
                else if (entry.GetComponent<ShipItemBottle>() == null || entry.GetComponent(sinkType) == null)
                    return false;
                mask |= bit;
            }
            return mask == KemyPublishedContent.AllPrefabBits;
        }

        internal static ModFeatures LocalFeature =>
            KemyPublishedContent.CanAdvertise(Published180ContentReady, KemySinkCompat.Ready, KemyPortableBilgePump.Ready)
                ? ModFeatures.KemyFurnitureInteractions : ModFeatures.None;

        internal static bool CanExchange(ModFeatures peer) =>
            (LocalFeature & peer & ModFeatures.KemyFurnitureInteractions) != 0;
    }
}
