using System;
using HarmonyLib;
using SailwindCoop.ModApi;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Owns the <see cref="PrefabsDirectory.Start"/> lifecycle for mod prefab registration.
    /// Mods may register custom/WorldContent/consumable prefabs at any time before joining
    /// (Awake, PrefabsDirectory.Start prefix, or postfix); this hook tracks the starting
    /// directory during prefixes and binds/verifies all registered catalogs once
    /// <see cref="PrefabsDirectory.instance"/> and <c>shipItems</c> are populated.
    /// </summary>
    internal static class PrefabsDirectoryPatches
    {
        private const int StartPrefixPriority = Priority.First + 100;
        private const int StartPostfixPriority = Priority.Last - 100;

        internal static void Apply(Harmony harmony)
        {
            var start = AccessTools.Method(typeof(PrefabsDirectory), "Start");
            if (start == null)
                throw new MissingMethodException(nameof(PrefabsDirectory), "Start");

            harmony.Patch(
                start,
                prefix: new HarmonyMethod(typeof(PrefabsDirectoryPatches), nameof(OnDirectoryStartPrefix))
                {
                    priority = StartPrefixPriority,
                },
                postfix: new HarmonyMethod(typeof(PrefabsDirectoryPatches), nameof(OnDirectoryStartPostfix))
                {
                    priority = StartPostfixPriority,
                },
                finalizer: new HarmonyMethod(typeof(PrefabsDirectoryPatches), nameof(OnDirectoryStartFinalizer))
                {
                    priority = StartPostfixPriority,
                });

            var live = PrefabsDirectory.instance;
            if (live != null && live.directory != null && live.shipItems != null)
                ModApiRuntime.OnPrefabsDirectoryReady(live);
        }

        private static void OnDirectoryStartPrefix(PrefabsDirectory __instance, out PrefabsDirectory __state)
        {
            __state = SharedPrefabRegistry.BeginPrefabsDirectoryStart(__instance);
        }

        private static void OnDirectoryStartPostfix(PrefabsDirectory __instance, PrefabsDirectory __state, bool __runOriginal)
        {
            SharedPrefabRegistry.EndPrefabsDirectoryStart(__instance, __state);
            if (!__runOriginal)
            {
                SharedPrefabRegistry.InvalidateDirectory(__instance);
                return;
            }
            try
            {
                ModApiRuntime.OnPrefabsDirectoryReady(__instance);
            }
            catch (Exception ex)
            {
                SharedPrefabRegistry.InvalidateDirectory(__instance);
                Plugin.Logger?.LogWarning("[ModApi] PrefabsDirectory.Start postfix failed: " + ex.Message);
            }
        }

        private static Exception OnDirectoryStartFinalizer(PrefabsDirectory __instance, PrefabsDirectory __state, Exception __exception)
        {
            // Always unwind _startingDirectory even if an earlier Harmony finalizer swallowed an exception
            // and caused OnDirectoryStartPostfix to be skipped.
            SharedPrefabRegistry.EndPrefabsDirectoryStart(__instance, __state);
            if (__exception != null)
                SharedPrefabRegistry.InvalidateDirectory(__instance);
            return __exception;
        }
    }
}
