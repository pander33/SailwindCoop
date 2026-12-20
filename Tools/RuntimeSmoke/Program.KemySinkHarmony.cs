using System.Runtime.CompilerServices;
using HarmonyLib;

internal static partial class Program
{
    private static void RunKemySinkHarmonyBoundarySmoke()
    {
        Test("installed HarmonyX calls the vendor prefix after a stock click veto; guard the nested mutation", () =>
        {
            var harmony = new Harmony("sailwind.runtime-smoke.kemy-sink-boundary");
            var type = typeof(SinkBoundaryFixture);
            var click = AccessTools.DeclaredMethod(type, nameof(SinkBoundaryFixture.StockClick));
            var vendor = AccessTools.DeclaredMethod(type, nameof(SinkBoundaryFixture.VendorClick));
            HarmonyMethod Prefix(string method, int priority) =>
                new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Program), method)) { priority = priority };
            try
            {
                harmony.Patch(click, prefix: Prefix(nameof(SinkFixtureBeforeClick), Priority.First + 100));
                harmony.Patch(click, prefix: Prefix(nameof(SinkFixtureParallelWatcher), Priority.First));
                harmony.Patch(click, prefix: Prefix(nameof(SinkFixtureVendorPrefix), Priority.Normal));

                // The exact failure shape: only the outer stock original was skipped, not
                // the later competing prefix's call to a separate native method.
                var old = new SinkBoundaryFixture();
                Assert(!old.StockClick() && old.Requests == 1 && old.VendorPrefixCalls == 1 &&
                    old.NativeWrites == 1 && old.Cabinet == 5 && old.Bottle == 0,
                    "HarmonyX fixture did not reproduce pre-ack guest mutation");

                harmony.Patch(vendor, prefix: Prefix(nameof(SinkFixtureVendorGuard), Priority.First + 100));
                var guest = new SinkBoundaryFixture();
                Assert(!guest.StockClick() && guest.Requests == 1 && guest.VendorPrefixCalls == 1 &&
                    guest.NativeWrites == 0 && guest.ParallelRequests == 0 && guest.Cabinet == 0 && guest.Bottle == 5,
                    "guard did not keep both guest scalars unchanged before the canonical result");
                guest.ApplyHostResult();
                Assert(guest.Cabinet == 5 && guest.Bottle == 0 && guest.Requests == 1 && guest.NativeWrites == 0,
                    "absolute result replayed native click or sent a second request");

                var host = new SinkBoundaryFixture { Host = true };
                Assert(!host.StockClick() && host.CanonicalCommits == 1 && host.NativeWrites == 0 &&
                    host.ParallelRequests == 0 && host.Cabinet == 5 && host.Bottle == 0,
                    "host performed something other than one paired commit");

                var paused = new SinkBoundaryFixture { Paused = true };
                var mixed = new SinkBoundaryFixture { Negotiated = false };
                foreach (var refused in new[] { paused, mixed })
                    Assert(!refused.StockClick() && refused.Requests == 0 && refused.ParallelRequests == 0 &&
                        refused.NativeWrites == 0 && refused.Cabinet == 0 && refused.Bottle == 5,
                        "an optional refusal leaked to a different route");

                var solo = new SinkBoundaryFixture { InCoop = false };
                Assert(!solo.StockClick() && solo.NativeWrites == 1 && solo.Requests == 0,
                    "solo Kemy click changed");
                var nonPair = new SinkBoundaryFixture { ExactPair = false };
                Assert(nonPair.StockClick() && nonPair.StockOriginalCalls == 1 && nonPair.ParallelRequests == 1 &&
                    nonPair.NativeWrites == 0 && nonPair.Requests == 0,
                    "ordinary click was suppressed or captured by the sink adapter");
            }
            finally { harmony.UnpatchSelf(); }
        });
    }

    private sealed class SinkBoundaryFixture
    {
        internal bool InCoop = true, ExactPair = true, Negotiated = true, Paused, Host;
        internal int Cabinet, Bottle = 5, NativeWrites, Requests, CanonicalCommits, VendorPrefixCalls,
            ParallelRequests, StockOriginalCalls;
        internal bool Owned => InCoop && ExactPair;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool StockClick() { StockOriginalCalls++; return true; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool VendorClick()
        {
            if (!ExactPair) return false;
            NativeWrites++;
            ApplyHostResult();
            return true;
        }

        internal void ApplyHostResult() { Cabinet = 5; Bottle = 0; }
    }

    private static bool SinkFixtureBeforeClick(SinkBoundaryFixture __instance, ref bool __result, bool __runOriginal)
    {
        if (!__runOriginal || !__instance.Owned) return true;
        if (!__instance.Paused && __instance.Negotiated)
        {
            __instance.Requests++;
            if (__instance.Host)
            {
                __instance.CanonicalCommits++;
                __instance.ApplyHostResult();
            }
        }
        __result = false;
        return false;
    }

    private static bool SinkFixtureParallelWatcher(SinkBoundaryFixture __instance)
    {
        if (__instance.InCoop && !__instance.Owned) __instance.ParallelRequests++;
        return true;
    }

    private static bool SinkFixtureVendorPrefix(SinkBoundaryFixture __instance, ref bool __result)
    {
        __instance.VendorPrefixCalls++;
        if (!__instance.VendorClick()) return true;
        __result = false;
        return false;
    }

    private static bool SinkFixtureVendorGuard(SinkBoundaryFixture __instance, ref bool __result)
    {
        if (!__instance.Owned) return true;
        __result = true;
        return false;
    }
}
