using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static class NandCommandCompat
    {
        internal const string Guid = "com.nandbrew.nandcommand";
        private static readonly string[] SharedCommands =
        {
            "AddMoney", "BringToMe", "BringToPort", "BringToShipyard", "CheatSpeed", "CleanBoat",
            "CookFood", "MoveBoat", "SetDamage", "SetLevel", "SetOwned", "SetTimescale", "SetWater",
            "SetWeather", "SetWindKnots", "SmallItems", "SmokeFood", "SpawnItem", "ToggleDamage",
        };

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null)
                return;
            var assembly = info.Instance.GetType().Assembly;
            var prefix = new HarmonyMethod(typeof(NandCommandCompat), nameof(BeforeSharedCommand));
            var missing = new List<string>();
            foreach (string command in SharedCommands)
            {
                var type = assembly.GetType("NANDCommand.Commands." + command + "Command");
                var run = type?.GetMethod("OnRun", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null, new[] { typeof(List<string>) }, null);
                if (run == null || run.ReturnType != typeof(void))
                {
                    missing.Add(command);
                    continue;
                }
                harmony.Patch(run, prefix: prefix);
            }
            PatchHealth.Report("NANDCommand", SharedCommands.Length - missing.Count, SharedCommands.Length,
                missing.Count == 0 ? null : "Unresolved commands: " + string.Join(", ", missing));
        }

        private static bool BeforeSharedCommand()
        {
            if (SessionGateway.IsDedicatedActive)
            {
                var coop = CoopBehaviour.Instance;
                bool isAdmin = coop != null && (coop.IsBubbleHosting || coop.Dedicated?.LatestCrewRoster?.ViewerIsAdmin == true);
                if (isAdmin && !SessionGateway.IsAwaitingWorldSync())
                    return true;
                CoopBehaviour.Notice("This NANDCommand action changes the shared world. Server admin permission is required.");
                return false;
            }
            if (!SessionGateway.IsBubbleMember() && !SessionGateway.IsAwaitingWorldSync())
                return true;
            CoopBehaviour.Notice("This NANDCommand action changes the shared world. Run it on the host.");
            return false;
        }
    }
}
