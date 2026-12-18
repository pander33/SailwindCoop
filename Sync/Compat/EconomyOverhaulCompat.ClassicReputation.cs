using System;
using System.Collections.Generic;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static int _classicChronosAccount;
        private static bool _classicRepInstalled;
        [ThreadStatic] private static List<ClassicReputationDelta> _classicMissionAwards;

        internal static bool ClassicPersonalRepReady => ClassicBatchReady && _classicRepInstalled;

        private static void InstallClassicReputation(Harmony harmony)
        {
            try
            {
                var reputations = T("Reputations");
                _classicChronosAccount = (int)AccessTools.Field(reputations, "Chronos").GetValue(null);
                var deliver = AccessTools.DeclaredMethod(typeof(Mission), "DeliverGood", Type.EmptyTypes);
                var finish = AccessTools.DeclaredMethod(typeof(Mission), "EndMission", Type.EmptyTypes);
                var regional = AccessTools.DeclaredMethod(typeof(PlayerReputation), "ChangeReputation",
                    new[] { typeof(int), typeof(PortRegion) });
                var eo = AccessTools.DeclaredMethod(reputations, "Change", new[] { typeof(int), typeof(int) });
                if (deliver == null || finish == null || regional == null || eo == null)
                    throw new MissingMethodException("Classic EO mission reputation hooks");
                var end = Hook(nameof(ClassicMissionRepEnd));
                end.priority = Priority.Last;
                var begin = Hook(nameof(ClassicMissionRepBegin));
                harmony.Patch(deliver, prefix: begin, finalizer: end);
                harmony.Patch(finish, prefix: begin, finalizer: end);
                harmony.Patch(regional, postfix: Hook(nameof(ClassicMissionRegionAward)));
                harmony.Patch(eo, postfix: Hook(nameof(ClassicMissionChronosAward)));
                _classicRepInstalled = true;
            }
            catch (Exception error) { Fault("Classic mission reputation", error); }
        }

        private struct ClassicMissionRepScope
        {
            internal bool Armed;
            internal List<ClassicReputationDelta> Previous;
        }

        private static void ClassicMissionRepBegin(out ClassicMissionRepScope __state)
        {
            __state = default;
            try
            {
                var net = CoopBehaviour.Instance?.Net;
                if (!ClassicPersonalRepReady || SessionGateway.IsDedicatedActive ||
                    !SessionGateway.IsP2PHost(net) || net.ReadyClientIds(ModFeatures.ClassicEconomyBatch).Length == 0) return;
                __state = new ClassicMissionRepScope { Armed = true, Previous = _classicMissionAwards };
                _classicMissionAwards = new List<ClassicReputationDelta>(2);
            }
            catch (Exception e) { Fault("classic mission rep begin", e); }
        }

        private static Exception ClassicMissionRepEnd(Exception __exception, ClassicMissionRepScope __state)
        {
            if (!__state.Armed) return __exception;
            var awards = _classicMissionAwards;
            _classicMissionAwards = __state.Previous;
            try
            {
                ClassicEconomyReputation.CompleteAwardScope(__state.Previous, awards, __exception == null,
                    changes => MarketSync.Instance?.AwardClassicReputation(changes));
            }
            catch (Exception e) { Fault("classic mission rep end", e); }
            return __exception;
        }

        // Capture the requested native award, not the host's clamped balance change.
        // EO delegates every ordinary region to the game's hook; only Chronos is separate.
        private static void ClassicMissionRegionAward(int __0, PortRegion __1, bool __runOriginal)
        {
            try
            {
                if (__runOriginal) ClassicEconomyReputation.RecordAward(_classicMissionAwards, ClassicFeeAccounts, (int)__1, __0);
            }
            catch (Exception e) { Fault("classic mission region award", e); }
        }

        private static void ClassicMissionChronosAward(int __0, int __1, bool __runOriginal)
        {
            try
            {
                if (__runOriginal && __1 == _classicChronosAccount)
                    ClassicEconomyReputation.RecordAward(_classicMissionAwards, ClassicFeeAccounts, __1, __0);
            }
            catch (Exception e) { Fault("classic mission chronos award", e); }
        }
    }
}
