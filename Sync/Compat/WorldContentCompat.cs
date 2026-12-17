using System;
using System.IO;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class WorldContentCompat
    {
        internal const string GaffPackGuid = "com.TheOriginOfAllEvil.S_Topsail1";
        internal const string BetterPortsGuid = MissionPortPolicy.BetterPortsGuid;
        private const string CustomIslandApiGuid = "com.winter.customislandapi";
        private const string ShipyardExpansionGuid = "com.nandbrew.shipyardexpansion";
        private const int GaffSlot = 135;

        internal static ModFeatures Features =>
            (Loaded(GaffPackGuid) ? ModFeatures.CrystalIslesGaff : ModFeatures.None) |
            (BetterPortsDockSync.Ready && Loaded(BetterPortsGuid) ? ModFeatures.BetterPorts : ModFeatures.None);

        // Scene authority is invalidated by presence, not successful dock synchronization.
        internal static bool HasBetterPorts => Chainloader.PluginInfos.ContainsKey(BetterPortsGuid);

        private static bool Loaded(string guid) =>
            Chainloader.PluginInfos.TryGetValue(guid, out var info) && info?.Instance != null && info.Instance.enabled;

        internal static string BuildSignature(PluginInfo plugin)
        {
            switch (plugin.Metadata.GUID)
            {
                case GaffPackGuid:
                    var sails = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.sails : null;
                    var patch = plugin.Instance.GetType().Assembly.GetType("S_Topsail1_Patcher.GaffPatches+Patches");
                    var expected = patch != null ? AccessTools.Field(patch, "TopGaffMid")?.GetValue(null) as GameObject : null;
                    if (expected == null || sails == null || sails.Length <= GaffSlot || sails[GaffSlot] != expected)
                        throw new InvalidDataException("Crystal Isles' gaff is missing or overwritten in sail slot " + GaffSlot);
                    return AssetHash("Crystal Isles Sail Pack", "s_topsail_gaff_135") + "/" +
                        DependencyHash(ShipyardExpansionGuid);
                case BetterPortsGuid:
                    return AssetHash("Better Ports", "betterports") + "/" +
                        AssetHash("Better Ports", "betterportsscenery") + "/" + DependencyHash(CustomIslandApiGuid);
                case BetterStovesCompat.VittlesGuid:
                    string vittlesBundle = Path.Combine(Path.GetDirectoryName(plugin.Location), "vittles");
                    if (!File.Exists(vittlesBundle))
                        throw new InvalidDataException("Missing Vittles asset bundle next to Vittles.dll");
                    return HexHash(vittlesBundle) + "/" +
                        DependencyHash(BetterStovesCompat.Guid);
                default:
                    return null;
            }
        }

        private static string AssetHash(string folder, string file)
        {
            string path = Path.Combine(Paths.PluginPath, folder, file);
            if (!File.Exists(path))
                throw new InvalidDataException("Missing asset bundle BepInEx/plugins/" + folder + "/" + file);
            return HexHash(path);
        }

        private static string DependencyHash(string guid)
        {
            if (!Loaded(guid) || !Chainloader.PluginInfos.TryGetValue(guid, out var dependency))
                throw new InvalidDataException("Required plugin " + guid + " is not active");
            return HexHash(dependency.Location);
        }

        private static string HexHash(string path) => BitConverter.ToString(ModCatalog.HashFile(path)).Replace("-", "");
    }
}
