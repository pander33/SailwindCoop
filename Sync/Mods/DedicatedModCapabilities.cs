using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Bootstrap;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Collects local BepInEx plugin capabilities as bounded <see cref="ModCapabilityEntry"/> arrays
    /// for <see cref="HelloExtMsg.Capabilities"/>, with headless-safe pure helpers for tests.
    /// </summary>
    public static class DedicatedModCapabilities
    {
        public const string CoopPluginGuid = "com.sailwind.coop";
        public const string DevConsolePluginGuid = "com.sailwind.coop.devconsole";
        public const int MaxVersionChars = 64;

        private static readonly string[] BuiltInExcludes =
        {
            CoopPluginGuid,
            DevConsolePluginGuid,
            // Keep the installed HelmVR GUID in the inventory for existing world pins
            // and explicit server requirements. New server pins treat it as optional.
            ModCapabilityMap.LegacyHelmVrGuid,
            "raicuparta.uuvr-legacy",
            "com.skeptic043.sailwind.dropsafety",
            "com.skeptic043.sailwind.easysweeper",
            "skeptic043.sailwind.receiptalert",
            "com.skeptic043.sailwind.voyagerecorder",
            "com.skeptic043.sailwind.newbeginnings",
        };

        public static ModFeatures FeatureFlagsForGuid(string guid) => ModCapabilityMap.FeatureFlagsForGuid(guid);

        public static bool IsBuiltInExcluded(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid))
                return true;
            string trimmed = guid.Trim();
            for (int i = 0; i < BuiltInExcludes.Length; i++)
            {
                if (string.Equals(BuiltInExcludes[i], trimmed, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static ModCapabilityEntry[] CollectLocalCapabilities(
            IEnumerable<string> excludedGuids = null,
            Func<string, ulong, ulong> extraFlagsResolver = null)
        {
            List<LoadedPlugin> plugins = TryReadLoadedPlugins();
            return FromPlugins(plugins, excludedGuids, extraFlagsResolver);
        }

        public static ModCapabilityEntry[] FromPlugins(
            IEnumerable<LoadedPlugin> plugins,
            IEnumerable<string> excludedGuids = null,
            Func<string, ulong, ulong> extraFlagsResolver = null)
        {
            if (plugins == null)
                return Array.Empty<ModCapabilityEntry>();

            HashSet<string> excludes = BuildExcludeSet(excludedGuids);
            var byGuid = new Dictionary<string, ModCapabilityEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (LoadedPlugin plugin in plugins)
            {
                if (plugin == null || string.IsNullOrWhiteSpace(plugin.Guid))
                    continue;

                string guid = Clip(plugin.Guid.Trim(), BubbleWire.MaxSmallStringChars);
                if (guid.Length == 0 || excludes.Contains(guid))
                    continue;

                if (byGuid.ContainsKey(guid))
                    continue;

                // Keep exact loaded identity even when a patch-only mod has no enabled
                // Unity Behaviour. Only an explicit live adapter probe may revive
                // features for such a row; never infer them from its GUID alone.
                ulong baseFlags = plugin.BehaviourEnabled ? (ulong)FeatureFlagsForGuid(guid) : 0UL;
                ulong resolvedFlags = extraFlagsResolver != null ? extraFlagsResolver(guid, baseFlags) : baseFlags;
                // Asked while joining: such a mod registers after Sailwind Co-op installed its adapter.
                if (ModApi.ModSyncOwnership.SynchronizesItself(guid)) resolvedFlags = 0UL;
                string version = Clip((plugin.Version ?? "").Trim(), MaxVersionChars);

                byGuid[guid] = new ModCapabilityEntry
                {
                    Guid = guid,
                    Version = version,
                    FeatureFlags = resolvedFlags,
                };
            }

            return SortedInventory(byGuid);
        }

        public static ModCapabilityEntry[] FromGuids(
            IEnumerable<string> guids,
            IEnumerable<string> excludedGuids = null,
            Func<string, ulong, ulong> extraFlagsResolver = null)
        {
            if (guids == null)
                return Array.Empty<ModCapabilityEntry>();

            var synthetic = new List<LoadedPlugin>();
            foreach (string guid in guids)
            {
                if (string.IsNullOrWhiteSpace(guid))
                    continue;
                synthetic.Add(new LoadedPlugin { Guid = guid.Trim(), Version = "" });
            }

            return FromPlugins(synthetic, excludedGuids, extraFlagsResolver);
        }

        public static ulong AggregateFeatures(IEnumerable<ModCapabilityEntry> capabilities)
        {
            if (capabilities == null)
                return 0UL;
            ulong mask = 0UL;
            foreach (ModCapabilityEntry entry in capabilities)
            {
                if (entry != null)
                    mask |= entry.FeatureFlags;
            }
            return mask;
        }

        private static HashSet<string> BuildExcludeSet(IEnumerable<string> excludedGuids)
        {
            var set = new HashSet<string>(BuiltInExcludes, StringComparer.OrdinalIgnoreCase);
            if (excludedGuids != null)
            {
                foreach (string raw in excludedGuids)
                {
                    if (!string.IsNullOrWhiteSpace(raw))
                        set.Add(raw.Trim());
                }
            }
            return set;
        }

        private static ModCapabilityEntry[] SortedInventory(Dictionary<string, ModCapabilityEntry> byGuid)
        {
            if (byGuid.Count == 0)
                return Array.Empty<ModCapabilityEntry>();

            var list = new List<ModCapabilityEntry>(byGuid.Values);
            list.Sort((a, b) =>
            {
                bool aKnown = a.FeatureFlags != 0UL;
                bool bKnown = b.FeatureFlags != 0UL;
                if (aKnown != bKnown) return aKnown ? -1 : 1;
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Guid, b.Guid);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Guid, b.Guid);
            });

            return list.ToArray();
        }

        private static List<LoadedPlugin> TryReadLoadedPlugins()
        {
            try
            {
                return ReadChainloaderPluginsCore();
            }
            catch
            {
                return new List<LoadedPlugin>();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static List<LoadedPlugin> ReadChainloaderPluginsCore()
        {
            var list = new List<LoadedPlugin>();
            Dictionary<string, PluginInfo> infos = Chainloader.PluginInfos;
            if (infos == null || infos.Count == 0)
                return list;

            foreach (KeyValuePair<string, PluginInfo> pair in infos)
            {
                PluginInfo info = pair.Value;
                if (info == null || info.Metadata == null || string.IsNullOrEmpty(info.Location))
                    continue;
                // Chainloader.PluginInfos records loaded plugins; failed loads are
                // removed by BepInEx. Component state only controls Unity callbacks,
                // not the plugin's Harmony patches or its required version identity.
                bool enabled = false;
                try { enabled = info.Instance != null && info.Instance.enabled; }
                catch { } // An unavailable Behaviour must not erase the loaded metadata.

                list.Add(new LoadedPlugin
                {
                    Guid = info.Metadata.GUID ?? "",
                    Name = info.Metadata.Name ?? "",
                    Version = info.Metadata.Version != null ? info.Metadata.Version.ToString() : "",
                    Location = info.Location,
                    BehaviourEnabled = enabled,
                });
            }
            return list;
        }

        private static string Clip(string value, int maxChars)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            return value.Length <= maxChars ? value : value.Substring(0, maxChars);
        }
    }
}
