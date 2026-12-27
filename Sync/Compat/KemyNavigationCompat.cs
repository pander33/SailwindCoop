using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using BepInEx.Bootstrap;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // No compile-time dependency on the external plugin; no download or native directory mutation.
    internal static class KemyNavigationCompat
    {
        private static readonly string[] Assets = { "Inclinometer", "BearingCompass", "Binnacle" };
        private static readonly string[] Properties = { "InclinometerPrefabRef", "CompassPrefabRef", "BinnaclePrefabRef" };
        internal static bool Ready()
        {
            try { return TryReadInstalled(); }
            catch (Exception) { return false; } // absent native runtime, incomplete installation or scene transition
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryReadInstalled()
        {
            if (!Chainloader.PluginInfos.TryGetValue(KemyNavigationWire.Guid, out var plugin) || plugin?.Instance == null) return false;
            var assembly = plugin.Instance.GetType().Assembly;
            var bundle = plugin.Instance.GetType().GetField("MainAssetBundle",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as AssetBundle;
            if (bundle == null) return false;
            var directory = PrefabsDirectory.instance;
            if (!SharedPrefabRegistry.IsReady(directory) || directory.directory.Length <= KemyNavigationWire.LastPrefab)
                return false;
            var source = assembly.GetType("KemyNavTools.PreloadDirectoryPatch");
            if (source == null) return false;
            var owned = new GameObject[Properties.Length];
            for (int i = 0; i < owned.Length; i++)
                owned[i] = source.GetProperty(Properties[i], BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                    ?.GetValue(null, null) as GameObject;
            if (!NativeContentBindings.Navigation(directory, owned, assembly)) return false;
            for (int i = 0; i < owned.Length; ++i)
                if (bundle.LoadAsset<GameObject>(Assets[i]) != owned[i]) return false;
            return !string.IsNullOrEmpty(assembly.Location);
        }
    }
}
