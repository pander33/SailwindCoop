using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    /// <summary>World rule ShopsOpenAtNight: shops and shipyards see noon instead of the local solar hour.
    /// The clock itself is not touched, so light, sleep and everything else keep the real time.</summary>
    public static class NightShops
    {
        private const float Noon = 12f;

        public static void Apply(Harmony harmony)
        {
            int ready = 0;
            foreach (var type in new[] { typeof(ShopArea), typeof(ShopItemSpawner), typeof(ShipyardDocuments) })
            {
                try
                {
                    harmony.Patch(AccessTools.Method(type, "Update", Type.EmptyTypes),
                        transpiler: new HarmonyMethod(typeof(NightShops), nameof(UseShopHour)));
                    ready++;
                }
                catch (Exception e) { Plugin.Logger.LogWarning("[NightShops] " + type.Name + ": " + e.Message); }
            }
            PatchHealth.Report("Night shops", ready, 3);
        }

        /// <summary>The hour the opening times are compared with.</summary>
        internal static float ShopHour(Sun sun) => OpenAtNight ? Noon : sun.localTime;

        private static bool OpenAtNight
        {
            get
            {
                var dedicated = CoopBehaviour.Instance?.Dedicated;
                return dedicated != null && ShouldOpenAtNight(dedicated.HasPublishedWorldSession, dedicated.LatestCrewRoster);
            }
        }

        internal static bool ShouldOpenAtNight(bool playing, Net.CrewRosterStateMsg roster) =>
            playing && roster?.ShopsOpenAtNight == true;

        /// <summary>Both comparisons (closing and opening hour) must be found, or the method stays vanilla.</summary>
        private static IEnumerable<CodeInstruction> UseShopHour(IEnumerable<CodeInstruction> instructions)
        {
            var hour = AccessTools.Field(typeof(Sun), nameof(Sun.localTime));
            var replacement = AccessTools.Method(typeof(NightShops), nameof(ShopHour));
            if (hour == null || replacement == null)
                throw new InvalidOperationException("missing opening-hour member");
            var code = new List<CodeInstruction>(instructions);
            var sites = new List<int>(2);
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].opcode == OpCodes.Ldfld && Equals(code[i].operand, hour))
                    sites.Add(i);
            }
            if (sites.Count != 2)
                throw new InvalidOperationException("expected 2 opening-hour reads, found " + sites.Count);
            foreach (int i in sites)
            {
                code[i].opcode = OpCodes.Call;
                code[i].operand = replacement;
            }
            return code;
        }
    }
}
