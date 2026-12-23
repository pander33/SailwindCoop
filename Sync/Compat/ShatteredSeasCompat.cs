using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class ShatteredSeasCompat
    {
        private static readonly Dictionary<string, AssetBundle> Bundles =
            new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);

        internal static void Apply(Harmony harmony, string domain, string guid, string patchType)
        {
            if (!Chainloader.PluginInfos.TryGetValue(guid, out var info) || info?.Instance == null) return;
            var loader = info.Instance.GetType().Assembly.GetType(patchType);
            var setup = loader == null ? null : AccessTools.DeclaredMethod(loader, "ShipSetup", Type.EmptyTypes);
            if (setup == null || !setup.IsStatic || setup.ReturnType != typeof(void))
                throw new MissingMethodException(patchType, "ShipSetup");

            harmony.Patch(setup, transpiler: new HarmonyMethod(typeof(ShatteredSeasCompat), nameof(ReuseBundle)));
            PatchHealth.Report(domain, 1, 1);
        }

        private static IEnumerable<CodeInstruction> ReuseBundle(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var original = AccessTools.DeclaredMethod(typeof(AssetBundle), nameof(AssetBundle.LoadFromFile), new[] { typeof(string) });
            if (original == null) throw new MissingMethodException(typeof(AssetBundle).FullName, nameof(AssetBundle.LoadFromFile));
            var calls = code.Where(instruction => instruction.Calls(original)).ToArray();
            if (calls.Length != 1) throw new InvalidOperationException("Shattered Seas bundle load call was not found exactly once");
            calls[0].operand = AccessTools.DeclaredMethod(typeof(ShatteredSeasCompat), nameof(LoadBundle));
            return code;
        }

        // The mod runs ShipSetup on every scene load and leaves the bundle open. Reuse it on
        // Save and Join and other scene reloads so Unity does not try to open the same bundle twice.
        private static AssetBundle LoadBundle(string path)
        {
            string key = CanonicalPath(path);
            if (Bundles.TryGetValue(key, out var cached) && cached != null) return cached;

            var bundle = AssetBundle.LoadFromFile(path);
            if (bundle != null) Bundles[key] = bundle;
            return bundle;
        }

        private static string CanonicalPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }
    }
}
