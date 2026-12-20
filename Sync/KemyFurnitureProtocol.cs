using System;
using System.Reflection;
using BepInEx.Bootstrap;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Optional wire capability, not a condition of Classic admission. Each
    // concrete interaction must additionally qualify its own native entry points.
    internal static class KemyFurnitureProtocol
    {
        internal static Assembly Published180Assembly
        {
            get
            {
                if (!Chainloader.PluginInfos.TryGetValue(KemyFurnitureCompat.Guid, out var info) ||
                    info?.Instance == null ||
                    !string.Equals(info.Metadata.Version.ToString(), "1.8.0", StringComparison.Ordinal)) return null;
                var asm = info.Instance.GetType().Assembly;
                return asm.GetName().Name == "KemyFurniture" ? asm : null;
            }
        }

        internal static ModFeatures LocalFeature => Published180Assembly != null
            ? ModFeatures.KemyFurnitureInteractions : ModFeatures.None;
    }
}
