using System;
using System.IO;
using System.Reflection;
using BepInEx.Bootstrap;
using SailwindCoop.Net;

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
                    Published180ContentReady = KemyPublishedContent.MatchesSiblingBundle(info.Location);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[KemyFurnitureProtocol] Could not verify installed release files: " + e.Message);
            }
            if (!Published180ContentReady)
                Plugin.Logger.LogInfo("[KemyFurnitureProtocol] Optional interactions require the published Kemy 1.8.0 DLL and asset bundle.");
        }

        internal static ModFeatures LocalFeature =>
            KemyPublishedContent.CanAdvertise(Published180ContentReady, KemySinkCompat.Ready, KemyPortableBilgePump.Ready)
                ? ModFeatures.KemyFurnitureInteractions : ModFeatures.None;

        internal static bool CanExchange(ModFeatures peer) =>
            (LocalFeature & peer & ModFeatures.KemyFurnitureInteractions) != 0;
    }
}
