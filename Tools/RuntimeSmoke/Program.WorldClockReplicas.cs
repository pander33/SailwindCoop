using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestCrestClockProjection()
    {
        float[] lengths = { 8.7f, 19.42f, 44.6f };
        float[] angles = { 14f, 28f, 67f };
        float[] leader = { 0.1f, 2.8f, 5.3f };
        foreach (double offset in new[] { -60d, 60d })
        {
            var frequencies = new float[lengths.Length];
            for (int i = 0; i < lengths.Length; i++)
                Assert(CrestPhaseMath.TrySharedTimeFrequency(lengths[i], 9.81f, 1f, 1f, offset, out frequencies[i]),
                    "vanilla CPU and GPU spectra agree on time translation");
            Assert(!CrestPhaseMath.TrySharedTimeFrequency(lengths[0], 9.81f, 1f, 1.5f, offset, out _),
                "render-only spectrum changes must keep the original monotonic clock fallback");
            var local = new float[lengths.Length];
            for (int i = 0; i < local.Length; i++)
            {
                float target = CrestPhaseMath.ComputeTimeOriginAdjustedTargetPhase(
                    leader[i], lengths[i], 20f, angles[i], 1000f, -250f, frequencies[i], offset);
                local[i] = CrestPhaseMath.RepeatPositive(target + (float)System.Math.PI, CrestPhaseMath.TwoPi);
            }

            // Start at worst-case phase opposition; keep native numeric time
            // advancing while the visual phases align in its own time base.
            float stable = 0f, error = float.PositiveInfinity;
            double localClock = 1500d;
            float shiftX = 1000f, shiftZ = -250f;
            for (int frame = 0; frame < 250; frame++)
            {
                if (frame == 50)
                {
                    // Model the native SetOrigin adjustment while approaching.
                    for (int i = 0; i < local.Length; i++)
                        local[i] = CrestPhaseMath.ComputeOriginAdjustedTargetPhase(local[i], lengths[i], 20f, angles[i], -1000f, 1000f);
                    shiftX -= 1000f;
                    shiftZ += 1000f;
                }
                double previous = localClock;
                localClock += .04d;
                Assert(CrestPhaseMath.SlewPhaseArray(local, leader, 0, leader.Length, lengths, angles, 20f,
                    shiftX, shiftZ, .04f, CrestPhaseMath.DefaultMaxSlewRadPerSec, frequencies, offset, out error) == local.Length &&
                    localClock > previous, "phase projection leaves the renderer's clock strictly advancing");
                if (CrestPhaseMath.PrewarmConverged(ref stable, .04f, error, 0f, 0f)) break;
            }
            Assert(stable >= .75f && error < .01f, "both offset signs converge within the 10-second synthetic budget");
            for (int i = 0; i < local.Length; i++)
            {
                CrestPhaseMath.ComputeWaveVectorXZ(lengths[i], 20f, angles[i], out float kx, out float kz);
                double remoteArgument = leader[i] + (double)kx * shiftX + (double)kz * shiftZ + frequencies[i] * (localClock + offset);
                double localArgument = local[i] + frequencies[i] * localClock;
                Assert(System.Math.Abs(System.Math.Sin(remoteArgument) - System.Math.Sin(localArgument)) < .012,
                    "projected wave at the same real coordinate must match the source across an origin shift");
            }
        }

        Assert(!CrestPhaseMath.TrySharedTimeFrequency(10f, 9.81f, 1f, 1f, double.NaN, out _),
            "invalid clock samples cannot arm a phase projection");

        var fence = new CrestPhaseProjectionFence();
        Assert(fence.ObserveNativeTime(1500f), "the prewarm observes the local presentation clock");
        fence.Record(10f, -60d);
        Assert(!fence.AllowLegacyPhases(11f, -60d) && fence.TargetInNativeBasis(1440f, 11f) == 1500d,
            "after prewarm, a delayed raw frame must not overwrite the projected basis of the new primary stream");
        Assert(!fence.ObserveNativeTime(10f) && fence.ObserveNativeTime(1501f),
            "a provider replacement cannot make an earlier time eligible for phase projection");
        Assert(!fence.AllowLegacyPhases(14f, -59d) && fence.TargetInNativeBasis(1440f, 14f) == 1440d,
            "loss of atomic samples takes the monotonic legacy convergence lane without overwriting unmatched phases");
        Assert(fence.AllowLegacyPhases(15f, -.01d) && !fence.HasProjection,
            "only a converged legacy clock can release the retimed phase basis");
        fence.Clear();
        Assert(fence.ObserveNativeTime(10f), "a new ocean can establish its own monotonic baseline");

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var slewer = plugin.MainModule.Types.Single(t => t.Name == "CrestPhaseSlewer");
            Assert(slewer.Methods.Single(m => m.Name == "ApplyVisualTarget").Body.Instructions.Any(i =>
                i.Operand is MethodReference call && call.Name == "TryPrepareTimeProjection"),
                "only an atomic sample can use temporal projection in the compiled client");
            Assert(!slewer.Methods.Single(m => m.Name == "Tick").Body.Instructions.Any(i =>
                i.Operand is MethodReference call && call.Name == "TryPrepareTimeProjection"),
                "legacy raw prewarm must keep its original clock path");
            var water = plugin.MainModule.Types.Single(t => t.Name == "CrestWaterSync");
            Assert(!water.Methods.Single(m => m.Name == "TryGetPrewarmEvaluationTime").Body.Instructions.Any(i =>
                i.Operand is MethodReference call && (call.Name == "AdvanceClock" || call.Name == "AdvanceAutonomousClock")) &&
                slewer.Methods.Single(m => m.Name == "TryPrepareTimeProjection").Body.Instructions.Any(i =>
                    i.Operand is MethodReference call && call.Name == "CommitPrewarmEvaluationTime"),
                "an incompatible spectrum must not consume the frame before legacy clock fallback");
            Assert(water.Methods.Single(m => m.Name == "OnWavePhases").Body.Instructions.Any(i =>
                i.Operand is MethodReference call && call.Name == "AllowLegacyWavePhases"),
                "the actual raw receiver enforces the post-prewarm phase fence");
        }
    }

    private static void TestClassicCalendarReconcile()
    {
        var clock = new ClassicCalendarPolicy();
        int day = 2, notifications = 0;
        bool Apply(int hostDay, bool hasSun = true, bool photoMode = false)
        {
            if (!clock.TryApply(day, hostDay, hasSun && !photoMode, out bool changed)) return false;
            day = hostDay;
            if (changed) notifications++;
            return true;
        }

        Assert(!Apply(10, false) && day == 2 && Apply(11) && day == 11 && notifications == 0,
            "a first packet without its hour cannot mutate the day; restoring the full calendar has no new-day effects");
        Assert(!Apply(12, false) && day == 11, "a partial environment packet waits for valid solar state");
        Assert(Apply(12) && Apply(12) && notifications == 1, "host-first midnight emits exactly one native day event");

        // Native Sun.Update predicted the next midnight before the host's frame reached this machine.
        day++;
        notifications++;
        Assert(!Apply(12) && day == 13 && Apply(13) && notifications == 2,
            "native-first midnight keeps its solar hour and does not roll the journal back or replay the event");
        Assert(!Apply(14, photoMode: true) && day == 13 && notifications == 2,
            "photo mode cannot apply midnight while keeping the equally old local presentation hour");
        Assert(Apply(14) && day == 14 && notifications == 3 && Apply(14) && notifications == 3,
            "the first real clock after photo mode delivers exactly one new day");

        clock.Clear();
        Assert(!Apply(3, false) && !Apply(4, photoMode: true) && day == 14 &&
            Apply(5) && day == 5 && notifications == 3, "rejoin anchors independently only after a real solar clock");

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var apply = plugin.MainModule.Types.Single(t => t.Name == "EnvironmentSync")
                .Methods.Single(m => m.Name == "OnEnvState");
            string[] calls = apply.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
                .Select(method => method.Name).ToArray();
            Assert(calls.Contains("TryApply") && calls.Contains("NewDaySheets") && calls.Contains("InvokeSunNewDayHandlers"),
                "the actual Classic EnvState handler must gate and deliver the native midnight event");
        }
    }
}
