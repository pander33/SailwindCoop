using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;
using SailwindCoop.Sync;

namespace SailwindCoop.Patcher
{
    /// <summary>
    /// BepInEx preloader patcher. It patches no assembly: it only runs before the plugins are loaded,
    /// the one moment when a mod manager has already restored its files and none of them is locked.
    /// </summary>
    public static class ServerModVersions
    {
        public static IEnumerable<string> TargetDLLs { get { yield break; } }

        public static void Patch(AssemblyDefinition assembly) { }

        public static void Initialize()
        {
            ManualLogSource log = Logger.CreateLogSource("SailwindCoop.Patcher");
            try
            {
                if (ManagedModOverrides.IsRestoringProfile(Paths.BepInExRootPath))
                    ManagedModOverrides.Apply(ManagedModOverrides.RootUnder(Paths.CachePath), Paths.PluginPath, log.LogInfo);
            }
            catch (Exception e) { log.LogWarning("Server mod versions were not restored: " + e.Message); }
        }
    }
}
