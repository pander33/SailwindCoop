using System;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static class MooringLineFixCompat
    {
        internal const string Guid = "DogEggz.Moorlinefix";
        private static bool _ready;

        internal static void Install(Harmony harmony)
        {
            _ready = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) || plugin.Instance == null)
                return;

            var lines = plugin.Instance.GetType().Assembly.GetType("MooringLineFix.Lines");
            var keep = Resolve(lines, "KeepLength", typeof(void), typeof(PickupableBoatMooringRope));
            var rejoin = Resolve(lines, "Rejoin", typeof(void));
            var loaded = Resolve(lines, "Loaded", typeof(void), typeof(PickupableBoatMooringRope));
            var tie = Resolve(lines, "TieWaiting", typeof(int));

            var allowWorldMutation = new HarmonyMethod(typeof(MooringLineFixCompat), nameof(AllowWorldMutation));
            harmony.Patch(keep, prefix: allowWorldMutation);
            harmony.Patch(rejoin, prefix: allowWorldMutation);
            harmony.Patch(loaded, prefix: allowWorldMutation);
            harmony.Patch(tie, prefix: new HarmonyMethod(typeof(MooringLineFixCompat), nameof(BeforeTieWaiting)));
            _ready = true;
        }

        private static MethodInfo Resolve(Type type, string name, Type result, params Type[] args)
        {
            var method = type?.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, args, null);
            if (method == null || method.ReturnType != result)
                throw new MissingMethodException("MooringLineFix.Lines", name);
            return method;
        }

        // Guest save loading runs before PlayingCoop becomes true. Let MooringSync restore the
        // host's rope and cleat once the boat is registered; the upstream cache must not retie it.
        private static bool AllowWorldMutation()
        {
            var net = CoopBehaviour.Instance?.Net;
            if (!_ready) return true;
            if (SessionGateway.IsClientOrBubbleMember(net)) return false;
            if (SessionGateway.IsHostOrBubbleLeader(net)) return true;
            return !SessionGateway.IsAwaitingWorldSync(net) &&
                   !SessionGateway.IsDedicatedActive &&
                   !SessionGateway.IsGuestWorld(net);
        }

        private static bool BeforeTieWaiting(ref int __result)
        {
            if (AllowWorldMutation()) return true;
            __result = 0;
            return false;
        }
    }
}
