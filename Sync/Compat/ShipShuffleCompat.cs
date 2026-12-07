using System;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static class ShipShuffleCompat
    {
        internal const string SaveKey = "ShipShuffle";
        internal const string Section = "General";
        internal const string Key = "Enabled";

        private static SaveLoadManager _world;
        private static bool? _enabledAtLoad;

        internal static bool? Enabled
        {
            get
            {
                if (!Chainloader.PluginInfos.TryGetValue(ModCatalog.ShipShuffleGuid, out var info) || info?.Instance == null)
                    return false;
                return info.Instance.Config.TryGetEntry(new ConfigDefinition(Section, Key), out ConfigEntry<bool> enabled)
                    ? enabled.Value : (bool?)null;
            }
        }

        internal static bool? HostEnabled => _world != null && _world == SaveLoadManager.instance ? _enabledAtLoad : Enabled;

        internal static void Apply(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.ContainsKey(ModCatalog.ShipShuffleGuid)) return;
            var hooks = new PatchHookCatalog();
            var prefix = new HarmonyMethod(typeof(ShipShuffleCompat), nameof(RecordWorldSetting));
            hooks.Install(typeof(SaveLoadManager), "LoadModData", Type.EmptyTypes, m => harmony.Patch(m, prefix: prefix));
            hooks.Install(typeof(StartMenu), "StartNewGame", Type.EmptyTypes, m => harmony.Patch(m, prefix: prefix));
            PatchHealth.Report("Ship Shuffle", hooks);
        }

        private static void RecordWorldSetting()
        {
            try
            {
                _world = SaveLoadManager.instance;
                _enabledAtLoad = Enabled;
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[Ship Shuffle] RecordWorldSetting failed: " + error.Message);
            }
        }
    }
}
