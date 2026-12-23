using BepInEx.Bootstrap;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static class WorldContentCompat
    {
        internal const string GaffPackGuid = "com.TheOriginOfAllEvil.S_Topsail1";
        internal const string BetterPortsGuid = MissionPortPolicy.BetterPortsGuid;

        internal static ModFeatures Features =>
            (Loaded(GaffPackGuid) ? ModFeatures.CrystalIslesGaff : ModFeatures.None) |
            (BetterPortsDockSync.Ready && Loaded(BetterPortsGuid) ? ModFeatures.BetterPorts : ModFeatures.None);

        // Scene authority is invalidated by presence, not successful dock synchronization.
        internal static bool HasBetterPorts => Chainloader.PluginInfos.ContainsKey(BetterPortsGuid);

        private static bool Loaded(string guid) =>
            Chainloader.PluginInfos.TryGetValue(guid, out var info) && info?.Instance != null && info.Instance.enabled;
    }
}
