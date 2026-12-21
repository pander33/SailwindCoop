using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestWorldTimingUsesSessionClock()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        TypeDefinition Find(string name) => module.Types.Single(t => t.Name == name);
        bool Calls(MethodDefinition method, string type, string name) =>
            method.HasBody && method.Body.Instructions.Any(i => i.Operand is MethodReference call &&
                call.DeclaringType.Name == type && call.Name == name);
        var timingTypes = new[] { "EnvironmentSync", "CrestWaterSync", "WeatherStormSync", "BetterStormCompat", "ClimateCompat" };
        foreach (string typeName in timingTypes)
        {
            var type = Find(typeName);
            Assert(type.Methods.Single(m => m.IsConstructor && !m.IsStatic).Parameters[0].ParameterType.Name == "NetClock" &&
                type.Fields.Any(f => f.IsInitOnly && f.FieldType.Name == "NetClock"),
                typeName + " must keep the explicit session clock");
            Assert(!type.Methods.Any(m => Calls(m, "CoopNet", "get_Clock") || Calls(m, "NetClock", "Reset")),
                typeName + " must not read or reset clock state through the old transport");
        }
        foreach (string name in timingTypes.Skip(1))
        {
            var type = Find(name);
            Assert(!type.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
                !type.Methods.Any(m => m.Parameters.Any(p => p.ParameterType.Name == "CoopNet")),
                name + " must not rely on any legacy transport object");
        }
        var env = Find("EnvironmentSync");
        var receives = env.Methods.Single(m => m.Name == "ReceivesEnvironment");
        Assert(Calls(receives, "EnvironmentSync", "get_InWorldServerScene") &&
            Calls(env.Methods.Single(m => m.Name == "get_InWorldServerScene"), "CoopBehaviour", "get_HasDedicatedSceneOrTransition") &&
            Calls(receives, "EnvironmentSync", "IsDedicatedSlave"),
            "Dedicated loading/rejoin uses its world context, not legacy role");
        Assert(Calls(env.Methods.Single(m => m.Name == "Tick"), "EnvironmentSync", "ReceivesEnvironment") &&
            Calls(env.Methods.Single(m => m.Name == "OnEnvState"), "EnvironmentSync", "ReceivesEnvironment"),
            "both smoothing and receive must use the same authority gate");
    }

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
            bool Calls(string method, string target) => water.Methods.Single(m => m.Name == method)
                .Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target);
            Assert(Calls("OnWavePhases", "QueueLegacyPhases") && Calls("Tick", "TickLegacyWaveReacquisition") &&
                Calls("TickLegacyWaveReacquisition", "TryObserveNativeTime") && Calls("TickLegacyWaveReacquisition", "SlewLegacySet"),
                "the compiled raw receiver retains its sample and the render loop, not the packet handler, applies bounded phases");
        }
    }

    private static void TestCrestLegacyReacquisition()
    {
        float[] wavelengths = { 8.7f, 19.42f, 44.6f };
        float[] angles = { 14f, 28f, 67f };
        float[] raw = { 0.1f, 2.8f, 5.3f };
        const float ox = 1000f;
        const float oz = -250f;
        foreach (double bias in new[] { -60d, 60d })
        {
            var fence = new CrestPhaseProjectionFence();
            Assert(fence.SetPrimary(7u, 8u, 9u) && fence.ObserveNativeTime(1500f), "establish current renderer and source");
            fence.Record(10f, bias, 7u, 8u, 9u);
            fence.QueueLegacyPhases(11f, new[] { raw }, ox, oz);
            Assert(!fence.TryGetLegacyTarget(11f, 0d, out _, out _, out _) &&
                fence.TargetInNativeBasis(1500f + (float)bias, 11f) == 1500d,
                "fresh compatible atomic samples own the primary renderer's phase basis");
            Assert(!fence.ObserveNativeTime(10f) && fence.ObserveNativeTime(1501f),
                "provider replacement must not move this renderer's evaluation backwards");
            Assert(!fence.TryGetLegacyTarget(14f, bias, out _, out _, out _) &&
                fence.TargetInNativeBasis(1500f, 14f) == 1500d,
                "the loss of atomic samples makes the legacy clock converge before raw phases can move");

            var local = new float[raw.Length];
            for (int i = 0; i < local.Length; i++)
            {
                Assert(CrestPhaseMath.TrySharedTimeFrequency(wavelengths[i], 9.81f, 1f, 1f, bias, out float f),
                    "fixture spectrum accepts both bias directions");
                local[i] = CrestPhaseMath.ComputeTimeOriginAdjustedTargetPhase(raw[i], wavelengths[i], 20f, angles[i], ox, oz, f, bias);
            }
            float dt = .04f, lx = 0f, lz = 0f;
            bool converged = false;
            for (int frame = 0; frame < 250; frame++)
            {
                float now = 15f + frame * dt;
                if (frame == 125) fence.QueueLegacyPhases(now, new[] { raw }, ox, oz);
                if (frame == 10)
                {
                    lx = 1000f; lz = -1000f;
                    for (int i = 0; i < local.Length; i++)
                        local[i] = CrestPhaseMath.ComputeTimeOriginAdjustedTargetPhase(local[i], wavelengths[i], 20f, angles[i],
                            -lx, -lz, 0f, 0d);
                }
                Assert(fence.TryGetLegacyTarget(now, -.01d, out float[][] sets, out float sx, out float sz) &&
                    sx == ox && sz == oz, "catch-up with aligned clocks retains the source's snapshot and origin");
                float elapsed = frame == 0 ? 1f : dt; // a hitch may not release the stored phase error in one update
                var previous = (float[])local.Clone();
                Assert(CrestPhaseMath.SlewLegacySet(local, sets[0], wavelengths, angles, 20f, sx - lx, sz - lz, elapsed, out converged),
                    "an ordinary sample with no temporal spectrum data remains usable");
                for (int i = 0; i < local.Length; i++)
                {
                    Assert(System.Math.Abs(CrestPhaseMath.ShortestPhaseError(local[i], previous[i])) <=
                        CrestPhaseMath.DefaultMaxSlewRadPerSec * System.Math.Min(.1f, elapsed) + .00001f,
                        "the first resumed raw frame and every later render step use a bounded shortest arc");
                }
                if (frame == 0)
                    Assert(!converged, "equal clocks still leave significant retimed phase residual, not an instantaneous raw copy");
                if (converged) break;
            }
            Assert(converged && fence.HasProjection, "both signs settle within 10 seconds, without reopening hard-copy on later packets");
            for (int i = 0; i < local.Length; i++)
            {
                float dest = CrestPhaseMath.ComputeTimeOriginAdjustedTargetPhase(raw[i], wavelengths[i], 20f, angles[i],
                    ox - lx, oz - lz, 0f, 0d);
                Assert(System.Math.Abs(CrestPhaseMath.ShortestPhaseError(dest, local[i])) < .01f,
                    "settled legacy phases use the current local origin");
            }

            fence.QueueLegacyPhases(26f, new[] { raw }, ox, oz);
            Assert(!fence.SetPrimary(7u, 8u, 9u) && fence.TryGetLegacyTarget(26f, 0d, out _, out _, out _),
                "an identical assignment does not drop the same producer's target");
            fence.Record(26f, bias, 7u, 8u, 9u);
            Assert(fence.SetPrimary(7u, 9u, 9u) && !fence.TryGetLegacyTarget(26f, 0d, out _, out _, out _) &&
                fence.TargetInNativeBasis(1500f, 26f) == 1500d,
                "a same-leader epoch change may reuse neither the old basis nor its queued phases");
            fence.QueueLegacyPhases(26f, new[] { raw }, ox, oz);
            Assert(fence.TryGetLegacyTarget(26f, 0d, out _, out _, out _) && fence.SetPrimary(7u, 9u, 10u) &&
                !fence.TryGetLegacyTarget(26f, 0d, out _, out _, out _),
                "leader replacement also drops the queue without unpinning the presentation time");
            fence.QueueLegacyPhases(27f, new[] { raw }, ox, oz);
            Assert(!fence.TryGetLegacyTarget(39f, 0d, out _, out _, out _),
                "an expired sample cannot nudge the current scene");
            fence.Clear(keepPrimary: true);
            Assert(!fence.HasProjection && fence.ObserveNativeTime(10f), "a new renderer reopens the original raw path");
        }

        float[] stable = { .5f, 1.5f };
        Assert(!CrestPhaseMath.SlewLegacySet(stable, new[] { 1f, float.NaN }, null, null, 0f, 0f, 0f, .04f, out _) &&
            stable[0] == .5f && stable[1] == 1.5f,
            "an unsupported or unusable phase array does not partially mutate a wave set");
        Assert(CrestPhaseMath.SlewLegacySet(stable, new[] { 1f, 2f }, null, null, 0f, 0f, 0f, .04f, out _),
            "no-shift fallback does not require the atomic projection's wavelength or spectrum metadata");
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
