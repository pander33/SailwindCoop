using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    // The smoke host cannot instantiate Unity's ocean renderer; audit the real compiled call sites.
    private static void AuditCrestReplayFix(string typeName, string methodName, string requiredCall)
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.Types.Single(t => t.Name == typeName);
        var method = type.Methods.Single(m => m.Name == methodName);
        Assert(method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == requiredCall),
            methodName + " must call " + requiredCall);
    }

    private static SampledWaveFrame CrestMergeTestFrame(float weight = 1f)
    {
        var b = new WaveBaseRecord { BaseId = 2u, ServerTick = 10000, OceanTime = 500f, Rate = 1f,
            ActiveMask = 1, Sets = new WaveBaseSetRecord[3] };
        for (int s = 0; s < b.Sets.Length; s++)
            b.Sets[s] = new WaveBaseSetRecord { Active = s == 0, Weight = s == 0 ? weight : 0f,
                Layout = 1u, Direction = 20f, WorldPhases = new double[] { 0.15, 2.8 } };
        return new SampledWaveFrame { Base = b, BaseId = b.BaseId, WaveTime = b.OceanTime, W0 = weight, ActiveMask = 1 };
    }

    private static void TestCrestSameRoutePublication()
    {
        AuditCrestReplayFix("CrestWaterSync", "OnBubbleRouteChanged", "IsSamePublishedRoute");
        Assert(CrestWaveReplayBuffer.IsSamePublishedRoute(2, 9, 15, 8, 2, 9, 15),
            "same-route member/roster refresh preserves base 8");
        Assert(!CrestWaveReplayBuffer.IsSamePublishedRoute(2, 9, 15, 0, 2, 9, 15) &&
            !CrestWaveReplayBuffer.IsSamePublishedRoute(2, 9, 15, 8, 3, 9, 15) &&
            !CrestWaveReplayBuffer.IsSamePublishedRoute(2, 9, 15, 8, 2, 10, 15) &&
            !CrestWaveReplayBuffer.IsSamePublishedRoute(2, 9, 15, 8, 2, 9, 16),
            "first publication and actual bubble/epoch/leader change require a fresh sequence");
    }

    private static void TestLateWaveBaseInWindow()
    {
        WaveBaseRecord Base(uint id, long tick, float weight = 1f)
        {
            var record = CrestMergeTestFrame(weight).Base;
            record.BaseId = id;
            record.ServerTick = tick;
            return record;
        }
        WaveParamRecord Env(uint id, long tick) => new WaveParamRecord
        {
            BaseId = id, ServerTick = tick, OceanTime = 500.25f, Rate = 1f, W0 = 2f, ActiveMask = 1
        };
        var buffer = new CrestWaveReplayBuffer();
        buffer.SetRoute(1, 2, 3);
        buffer.AddBase(Base(1, 9750));
        buffer.AddParamSample(Env(2, 10250));
        Assert(buffer.AddBase(Base(2, 10000)) && buffer.Sample(10125, 0f, out var mid) &&
            mid.Status == WaveReplayStatus.Interpolated && mid.BaseId == 2 && mid.WaveTime == 500.125f && mid.W0 == 1.5f,
            "late WavePhases must bracket playback with the newer EnvState on base 2");
        Assert(!buffer.AddParamSample(Env(9, 10100)) && buffer.MissingBaseId == 0,
            "ordinary stale environment samples remain rejected");
        buffer.AddBase(Base(2, 10000, 0.5f));
        buffer.AddBase(Base(1, 10000));
        Assert(buffer.ParamCount == 3 && buffer.Sample(10000, 0f, out var equal) && equal.BaseId == 2 && equal.W0 == 0.5f,
            "equal tick replaces the same base but never regresses to an older base");
        buffer.AddBase(Base(3, 10000));
        Assert(buffer.ParamCount == 3 && buffer.Sample(10000, 0f, out equal) && equal.BaseId == 3,
            "higher base replaces the existing interior slot");

        buffer.AddParamSample(Env(6, 10250));
        buffer.AddBase(Base(4, 10100));
        buffer.AddParamSample(Env(5, 10500));
        Assert(buffer.MissingBaseId == 6 && buffer.NeedsBaseRefresh(11250),
            "an older gap cannot replace or restart the newest equal-tick request");
        buffer.AddBase(Base(6, 10250));
        buffer.AddParamSample(Env(5, 10750));
        Assert(buffer.MissingBaseId == 0, "a superseded gap must stay retired");

        buffer.SetRoute(1, 3, 4);
        buffer.AddBase(Base(1, 10000));
        for (int i = 1; i < CrestWaveReplayBuffer.MaxParamSamples; i++)
            buffer.AddParamSample(Env(1, 10000 + 250 * i));
        buffer.AddBase(Base(2, 9900));
        Assert(buffer.Sample(9900, 0f, out var first) && first.SourceTick == 10000,
            "a full window discards captures before the minimum");
        buffer.AddBase(Base(3, 10125));
        Assert(buffer.ParamCount == CrestWaveReplayBuffer.MaxParamSamples && buffer.Sample(10000, 0f, out first) &&
            first.SourceTick == 10125 && first.BaseId == 3, "the oldest slot alone is evicted after insertion");

        buffer.SetRoute(2, 1, 5);
        buffer.AddParamSample(Env(1, 10250));
        var paused = Base(1, 10000);
        paused.Rate = 0f;
        paused.PauseRevision = 1;
        buffer.AddBase(paused);
        Assert(buffer.Sample(10125, 0f, out mid) && mid.Status == WaveReplayStatus.Paused &&
            mid.WaveTime == 500f && mid.W0 == 1f, "a delayed paused capture cannot blend across resume");
    }

    private static void TestAcceptedWaveInertiaFallback()
    {
        WaveBaseRecord Base(uint id, long tick, float inertia)
        {
            var record = CrestMergeTestFrame().Base;
            record.BaseId = id;
            record.ServerTick = tick;
            record.WavesInertia = inertia;
            return record;
        }
        WaveParamRecord Env(uint id, long tick, float inertia) => new WaveParamRecord
        {
            BaseId = id, ServerTick = tick, OceanTime = 500f, Rate = 1f,
            W0 = 1f, ActiveMask = 1, WavesInertia = inertia,
        };
        var buffer = new CrestWaveReplayBuffer();
        buffer.SetRoute(1, 2, 3);
        Assert(buffer.AddBase(Base(1, 9750, 10f)), "old base accepted");
        Assert(buffer.AddParamSample(Env(2, 10250, 30f)), "newer environment accepted");
        Assert(buffer.AddBase(Base(2, 10000, 20f)), "delayed base backfills its historical sample");
        Assert(buffer.Sample(10000, 0f, out var historical) && historical.WavesInertia == 20f,
            "late capture keeps its own historical inertia");
        Assert(buffer.Sample(10250, 0f, out var latest) && latest.WavesInertia == 30f,
            "newer accepted environment keeps its own inertia");
        Assert(!buffer.AddParamSample(Env(2, 10100, 99f)), "stale environment must be rejected");
        Assert(!buffer.AddParamSample(Env(1, 10250, 77f)), "lower base at equal tick must be rejected");
        Assert(buffer.AddParamSample(Env(2, 10500, float.NaN), hasWavesInertia: false) &&
            buffer.Sample(10500, 0f, out latest) && latest.WavesInertia == 30f,
            "missing inertia must use the latest accepted valid scalar, not delayed base or rejected EnvState");
        Assert(buffer.AddParamSample(Env(2, 10750, 40f)) &&
            buffer.AddParamSample(Env(2, 11000, float.NaN), hasWavesInertia: false) &&
            buffer.Sample(11000, 0f, out latest) && latest.WavesInertia == 40f,
            "new accepted inertia becomes the fallback for subsequent absent values");
        Assert(!buffer.SetRoute(1, 2, 3) &&
            buffer.AddParamSample(Env(2, 11100, 0f)) &&
            buffer.Sample(11100, 0f, out latest) && latest.WavesInertia == 0f,
            "explicit zero is preserved and same-route refresh retains history");
        Assert(buffer.AddParamSample(Env(2, 11200, float.NaN)) &&
            buffer.Sample(11200, 0f, out latest) && float.IsNaN(latest.WavesInertia) &&
            buffer.AddParamSample(Env(2, 11300, 123f), hasWavesInertia: false) &&
            buffer.Sample(11300, 0f, out latest) && latest.WavesInertia == 40f,
            "explicit invalid values remain intact and cannot erase the last valid fallback; absent wire value is ignored");
        buffer.SetRoute(1, 3, 4);
        Assert(buffer.AddBase(Base(1, 11250, 0f)) &&
            buffer.AddParamSample(Env(1, 11500, float.NaN), hasWavesInertia: false) &&
            buffer.Sample(11500, 0f, out latest) && float.IsNaN(latest.WavesInertia),
            "route change must not borrow the preceding route's inertia");
        Assert(buffer.AddBase(Base(2, 11750, 12f)) &&
            buffer.AddParamSample(Env(2, 12000, float.NaN), hasWavesInertia: false) &&
            buffer.Sample(12000, 0f, out latest) && latest.WavesInertia == 12f,
            "current-route base can seed fallback after reset");
        // A base older than a full retained parameter window cannot publish fallback.
        for (int i = 1; i < CrestWaveReplayBuffer.MaxParamSamples; i++)
            Assert(buffer.AddParamSample(Env(2, 12000 + i * 250, 12f)), "fill accepted parameter window");
        long endTick = 12000 + CrestWaveReplayBuffer.MaxParamSamples * 250;
        Assert(buffer.AddBase(Base(3, 11900, 200f)) &&
            buffer.AddParamSample(Env(2, endTick, 0f), hasWavesInertia: false) &&
            buffer.Sample(endTick, 0f, out latest) && latest.WavesInertia == 12f,
            "historical base whose parameters were discarded must not pollute fallback");
        buffer.ClearAll();
        buffer.SetRoute(1, 3, 4);
        Assert(buffer.AddBase(Base(3, 12250, 0f)) &&
            buffer.AddParamSample(Env(3, 12500, float.NaN), hasWavesInertia: false) &&
            buffer.Sample(12500, 0f, out latest) && float.IsNaN(latest.WavesInertia),
            "full clear also forgets the accepted scalar");
        // The real Unity ingress passes the DTO presence bit into the very same buffer.
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var water = plugin.MainModule.Types.Single(t => t.Name == "CrestWaterSync");
            var receive = water.Methods.Single(m => m.Name == "ReceiveEnvWaveParams");
            Assert(!water.Fields.Any(f => f.Name == "_lastKnownWavesInertia") &&
                receive.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "HasWaves") &&
                receive.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "AddParamSample" &&
                    m.Parameters.Count == 2 && m.Parameters[1].ParameterType.FullName == "System.Boolean"),
                "runtime ingress must delegate the explicit presence bit and never maintain a separate fallback cache");
        }
    }
    private static void TestWaveClockPromotionWithoutOcean()
    {
        AuditCrestReplayFix("CrestWaterSync", "OnBubbleRouteChanged", "PromoteWaveClock");
        WithRuntimeAssembly(asm =>
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var sync = asm.GetType("SailwindCoop.Sync.CrestWaterSync", true);
            var promote = sync.GetMethod("PromoteWaveClock", flags);
            object Ocean() => System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
                sync.GetField("_waveClockOcean", flags).FieldType);
            object Get(string name) => sync.GetField(name, flags).GetValue(null);
            void Set(string name, object value) => sync.GetField(name, flags).SetValue(null, value);
            int Version() => (int)sync.GetProperty("AppliedWaveVersion", flags).GetValue(null);
            var ocean = Ocean();
            void Follow(float time)
            {
                Set("_waveClockOcean", ocean);
                Set("_followerWaveTimeActive", true);
                Set("_followerWaveTime", time);
                Set("_leaderWaveTimeBias", 42d);
                Set("_hasLeaderWaveTimeBias", true);
            }
            void Invalid(object current, float native, float follower)
            {
                Follow(follower);
                int version = Version();
                promote.Invoke(null, new object[] { current, native });
                Assert(!(bool)Get("_followerWaveTimeActive") && !(bool)Get("_hasLeaderWaveTimeBias") &&
                    (double)Get("_leaderWaveTimeBias") == 0d && Get("_waveClockOcean") == null && Version() == version + 1,
                    "invalid promotion must retire both time overrides and invalidate the surface cache");
            }
            Invalid(null, 5f, 3f);
            Invalid(Ocean(), 5f, 3f);
            foreach (float bad in new[] { -1f, float.NaN, float.PositiveInfinity })
            {
                Invalid(ocean, bad, 3f);
                Invalid(ocean, 5f, bad);
            }
            Follow(0f);
            int before = Version();
            promote.Invoke(null, new object[] { ocean, 5f });
            Assert(!(bool)Get("_followerWaveTimeActive") && (bool)Get("_hasLeaderWaveTimeBias") &&
                (double)Get("_leaderWaveTimeBias") == -5d && ReferenceEquals(Get("_waveClockOcean"), ocean) &&
                Version() == before + 1, "same-ocean promotion preserves the exact paused time including zero");
            promote.Invoke(null, new object[] { ocean, 7f });
            Assert((double)Get("_leaderWaveTimeBias") == -5d && Version() == before + 1,
                "another leader epoch on the same renderer preserves bias and cache version");
        });
    }

    private static void TestCrestRecreatedRenderer()
    {
        AuditCrestReplayFix("CrestWaterSync", "TickFollowerReplay", "QualifyReplayRenderer");
        AuditCrestReplayFix("CrestWaterSync", "ReceiveWaveBase", "QualifyReplayRenderer");
        AuditCrestReplayFix("CrestWaterSync", "QualifyReplayRenderer", "ClearAll");
        AuditCrestReplayFix("CrestWaterSync", "QualifyReplayRenderer", "ClearStaticWaveClock");
        var old = CrestMergeTestFrame().Base;
        old.Sets[0].Layout = CrestPhaseMath.VisualLayoutFingerprint(new[] { 8f, 20f }, new[] { 0f, 5f }, 2);
        uint newLayout = CrestPhaseMath.VisualLayoutFingerprint(new[] { 8f, 21f }, new[] { 0f, 5f }, 2);
        Assert(old.Sets[0].Layout != newLayout, "equal array lengths do not establish matching layouts");
        var buffer = new CrestWaveReplayBuffer();
        buffer.SetRoute(2u, 9u, 15u);
        Assert(buffer.AddBase(old) && buffer.Sample(10000, 0f, out _), "old compatible renderer has a visible sample");
        buffer.ClearAll(); // Renderer cut must drop both the base and the autonomous old surface.
        buffer.SetRoute(2u, 9u, 15u);
        Assert(!buffer.HasLastSampled && !buffer.Sample(11000, 0.016f, out _),
            "a new incompatible renderer with no new base never reuses the old surface");
    }

    private static void TestCrestLiveMergeSurface()
    {
        AuditCrestReplayFix("CrestWaterSync", "TickFollowerReplay", "NeedsLiveMerge");
        var target = CrestMergeTestFrame();
        float[] weights = { 1f, 0f, 0f }, dirs = { 20f, 20f, 20f };
        double[][] phases = { new[] { 0.15, 2.8 }, new[] { 0.15, 2.8 }, new[] { 0.15, 2.8 } };
        Assert(!CrestWaveReplayBuffer.NeedsLiveMerge(500f, weights, dirs, phases, target),
            "identical live surface needs no transition");
        Assert(CrestWaveReplayBuffer.NeedsLiveMerge(501f, weights, dirs, phases, target),
            "clock discontinuity still needs a transition");
        phases[0][0] = 1.15;
        Assert(CrestWaveReplayBuffer.NeedsLiveMerge(500f, weights, dirs, phases, target),
            "equal clocks and different visible phases still need a transition");
        phases[0][0] = 0.15;
        weights[0] = 0.5f;
        Assert(CrestWaveReplayBuffer.NeedsLiveMerge(500f, weights, dirs, phases, target),
            "equal clocks and different weights still need a transition");
        weights[0] = 1f; dirs[0] = 45f;
        Assert(CrestWaveReplayBuffer.NeedsLiveMerge(500f, weights, dirs, phases, target),
            "equal clocks and different direction still need a transition");
        dirs[0] = 20f; dirs[1] = 45f; phases[1][0] = 3.15;
        Assert(!CrestWaveReplayBuffer.NeedsLiveMerge(500f, weights, dirs, phases, target),
            "differences in a weight-zero inactive set are not visible");
    }

    private static void TestMergeToleranceAndSpectrumSeed()
    {
        Assert(CrestWaveReplayBuffer.LiveMergeTimeToleranceSec == 0.02f,
            "live merge wave-time tolerance starts at 20 ms");
        var target = CrestMergeTestFrame();
        float[] weights = { 1f, 0f, 0f }, dirs = { 20f, 20f, 20f };
        var phases = target.Base.Sets.Select(s => s.WorldPhases).ToArray();
        bool Merge(float previous) => CrestWaveReplayBuffer.NeedsLiveMerge(previous, weights, dirs, phases, target);
        Assert(!Merge(500.01f) && Merge(500.03f) && Merge(499.51f),
            "only visible wave clock gaps over 20 ms need a live merge");
        target.WaveTime = 0f;
        Assert(!Merge(0.02f) && Merge(0.020000001f), "the merge tolerance is strictly exclusive");
        target.WaveTime = 1000f;
        Assert(!Merge(1000f + 0.02f) && Merge(1000.021f), "round the boundary at the clock's float precision");
        target.WaveTime = 1000f + 0.02f;
        Assert(!Merge(1000f) && Merge(999.999f), "merge time tolerance is symmetric across clock direction");
        target.WaveTime = 1000000f;
        Assert(!Merge(1000000f) && Merge(1000000.0625f), "a large clock's first representable step exceeds 20 ms");
        weights[0] = 0f;
        target.ActiveMask = 0;
        Assert(!Merge(0f), "inactive sets cannot expose a clock jump");
        target.ActiveMask = 1;
        target.W0 = weights[0] = 0.001f;
        Assert(!Merge(0f), "sub-visible weights cannot expose a clock jump");

        // #26: Per-renderer, per-spectrum inertial Phillips spectrum seeding.
        AuditCrestReplayFix("CrestWaterSync", "ApplyUpdaterMirrorState", "PlanInertialSpectrumUpdates");
        AuditCrestReplayFix("CrestWaterSync", "ApplyUpdaterMirrorState", "CommitInertialSpectrumUpdate");
        AuditCrestReplayFix("CrestWaterSync", "QualifyReplayRenderer", "ResetInertialSpectrumHistory");
        AuditCrestReplayFix("CrestWaterSync", "ClearReplayState", "ResetInertialSpectrumHistory");
        AuditCrestReplayFix("CrestWaterSync", "SnapshotCurrentSurface", "RememberLiveInertialSpectra");
        WithRuntimeAssembly(asm =>
        {
            const System.Reflection.BindingFlags instFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var syncType = asm.GetType("SailwindCoop.Sync.CrestWaterSync", true);
            var plan = syncType.GetMethod("PlanInertialSpectrumUpdates", instFlags);
            var commit = syncType.GetMethod("CommitInertialSpectrumUpdate", instFlags);
            var remember = syncType.GetMethod("RememberLiveInertialSpectra", instFlags);
            var lastUpField = syncType.GetField("_lastAppliedWavesUp", instFlags);
            var sync = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(syncType);
            syncType.GetMethod("ResetInertialSpectrumHistory", instFlags).Invoke(sync, new object[] { null });

            const int None = 0, Up = 1, Down = 2, Both = 3;
            int Step(object renderer, object spec0, object spec1, int up, float inertia)
            {
                var args = new object[] { renderer, spec0, spec1, up, inertia, false, false };
                plan.Invoke(sync, args);
                bool applyUp = (bool)args[5];
                bool applyDown = (bool)args[6];
                if (applyUp)
                    commit.Invoke(sync, new object[] { up == 0 ? 0 : 1, up == 0 ? spec0 : spec1, inertia, true });
                if (applyDown)
                {
                    int downSlot = up == 0 ? 1 : 0;
                    commit.Invoke(sync, new object[] { downSlot, downSlot == 0 ? spec0 : spec1, inertia, false });
                }
                return (applyUp ? Up : None) | (applyDown ? Down : None);
            }

            object r1 = new object(), r2 = new object(), s0 = new object(), s1 = new object(), s2 = new object();

            // Invalid inertia before first valid projection leaves renderer unseeded.
            Assert(Step(r1, s0, s1, 0, float.NaN) == None &&
                Step(r1, s0, s1, 0, 0f) == None,
                "invalid WavesInertia must not seed or mark spectra known");

            // First valid projection on a new renderer initializes both up and down spectra once.
            Assert(Step(r1, s0, s1, 0, 24f) == Both,
                "first valid projection on a new renderer must seed both up and down spectra");
            Assert(Step(r1, s0, s1, 0, 24f) == None,
                "repeating the same valid projection must not overwrite either spectrum");

            // Inertia change on same up updates only up, preserving down.
            Assert(Step(r1, s0, s1, 0, 30f) == Up,
                "WavesInertia change on the same renderer updates up without overwriting down");

            // Normal cycle flip updates the newly rising spectrum and preserves the decaying down spectrum.
            Assert(Step(r1, s0, s1, 1, 30f) == Up,
                "normal up flip must preserve existing down spectrum");
            Assert(Step(r1, s0, s1, 1, 30f) == None,
                "repeat after up flip must not overwrite either spectrum");

            // Resetting _lastAppliedWavesUp on the same renderer is not lost history for down.
            lastUpField.SetValue(sync, -1);
            Assert(Step(r1, s0, s1, 1, 30f) == Up,
                "resetting _lastAppliedWavesUp alone must not overwrite known down spectrum");

            // Leader -> Follower handover on a renderer with live history preserves down while refreshing up.
            object rLive = new object(), sLive0 = new object(), sLive1 = new object();
            remember.Invoke(sync, new object[] { rLive, sLive0, sLive1 });
            Assert(Step(rLive, sLive0, sLive1, 0, 22f) == Up,
                "handover on a live renderer refreshes up without overwriting down");
            Assert(Step(rLive, sLive0, sLive1, 0, 22f) == None,
                "subsequent frame after handover performs no redundant spectrum writes");

            // Null down spectrum is skipped and retried alone once non-null.
            object rNullDown = new object();
            Assert(Step(rNullDown, s0, null, 0, 20f) == Up,
                "null down spectrum still initializes up without failing");
            Assert(Step(rNullDown, s0, s1, 0, 20f) == Down,
                "missing down spectrum is seeded alone once available without rewriting up");
            Assert(Step(rNullDown, s0, s1, 0, 20f) == None,
                "once both spectra are known no further writes occur");

            // Null up spectrum still seeds down and retries only up once non-null.
            object rNullUp = new object();
            Assert(Step(rNullUp, null, s1, 0, 20f) == Down,
                "null up spectrum still initializes available down spectrum");
            Assert(Step(rNullUp, s0, s1, 0, 20f) == Up,
                "missing up spectrum is seeded alone once available without rewriting down");
            Assert(Step(rNullUp, s0, s1, 0, 20f) == None,
                "steady state after delayed up spectrum performs zero writes");

            // Shared spectrum object between both inertial sets is applied only once.
            object rShared = new object(), sShared = new object();
            Assert(Step(rShared, sShared, sShared, 0, 18f) == Up,
                "shared spectrum object must be initialized only once");
            Assert(Step(rShared, sShared, sShared, 0, 18f) == None,
                "shared spectrum repeat performs zero writes");
            Assert(Step(rShared, sShared, sShared, 1, 26f) == Up,
                "shared spectrum flip applies only once");

            // Renderer replacement reinitializes both sets even if spectrum references repeat.
            Assert(Step(r2, s0, s1, 1, 16f) == Both,
                "renderer replacement must reinitialize both up and down spectra");
            Assert(Step(r2, s0, s1, 1, 16f) == None,
                "steady state on replacement renderer performs zero writes");

            // Replacing a single spectrum instance on the same renderer seeds only the new instance.
            Assert(Step(r2, s2, s1, 1, 16f) == Down,
                "new spectrum instance on same renderer is seeded alone");
        });
    }

    private static void TestFailedLegacyBaseRetry()
    {
        AuditCrestReplayFix("CrestWaterSync", "TickHost", "TrySendLegacyWaveBase");
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var water = plugin.MainModule.Types.Single(t => t.Name == "CrestWaterSync");
            var tickHost = water.Methods.Single(m => m.Name == "TickHost");
            var instrs = tickHost.Body.Instructions;
            int stampWrites = instrs.Count(i =>
                i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                i.Operand is FieldReference fr && fr.Name == "_phaseSendStamp");
            Assert(stampWrites == 1,
                "TickHost must only write _phaseSendStamp inline on the unified path after build, never prematurely on the legacy path");
            int unifiedBuildIdx = instrs.TakeWhile(i =>
                !(i.Operand is MethodReference mr && mr.Name == "TryBuildWaveBaseMessage")).Count();
            int unifiedWriteIdx = instrs.TakeWhile(i =>
                !(i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld && i.Operand is FieldReference fr && fr.Name == "_phaseSendStamp")).Count();
            Assert(unifiedBuildIdx < unifiedWriteIdx && unifiedWriteIdx < instrs.Count,
                "unified TickHost path preserves updating _phaseSendStamp only after TryBuildWaveBaseMessage succeeds");
            var helper = water.Methods.Single(m => m.Name == "TrySendLegacyWaveBase");
            var hInstrs = helper.Body.Instructions;
            int sendIdx = hInstrs.TakeWhile(i =>
                !(i.Operand is MethodReference mr && mr.Name == "Invoke" && mr.DeclaringType.Name.StartsWith("Action`2"))).Count();
            int refWriteIdx = hInstrs.TakeWhile(i => i.OpCode != Mono.Cecil.Cil.OpCodes.Stind_R4).Count();
            Assert(sendIdx < refWriteIdx && refWriteIdx < hInstrs.Count,
                "legacy base helper must update phaseSendStamp after handing the packet to send");
            var reportErr = water.Methods.Single(m => m.Name == "ReportWavePhaseError");
            Assert(reportErr.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ReportError"),
                "legacy base send errors must flow through rate-limited CoopLog.ReportError");
        }

        WithRuntimeAssembly(asm =>
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var sync = asm.GetType("SailwindCoop.Sync.CrestWaterSync", true);
            var trySend = sync.GetMethod("TrySendLegacyWaveBase", flags).MakeGenericMethod(typeof(object));
            var jumpStamp = sync.GetMethod("StampForJumpResend", flags);

            bool InvokeSend(float now, ref float stamp, System.Func<object> build,
                System.Action<object, LiteNetLib.DeliveryMethod> send, System.Action<System.Exception> onError)
            {
                var args = new object[] { now, stamp, build, send, onError };
                bool ok = (bool)trySend.Invoke(null, args);
                stamp = (float)args[1];
                return ok;
            }

            float stamp = float.NegativeInfinity;
            int buildCalls = 0, sentCount = 0;
            LiteNetLib.DeliveryMethod lastMethod = LiteNetLib.DeliveryMethod.Unreliable;
            object packet = new object();
            System.Action<object, LiteNetLib.DeliveryMethod> sendOk = (m, dm) => { sentCount++; lastMethod = dm; };

            // Failed build (shift / render-shedding / unready deps) keeps deadline overdue.
            Assert(!InvokeSend(20f, ref stamp, () => { buildCalls++; return null; }, sendOk, null) &&
                buildCalls == 1 && sentCount == 0 && float.IsNegativeInfinity(stamp),
                "failed legacy build must not advance _phaseSendStamp");

            // Next permitted frame immediately retries and succeeds.
            Assert(InvokeSend(20.016f, ref stamp, () => { buildCalls++; return packet; }, sendOk, null) &&
                buildCalls == 2 && sentCount == 1 && lastMethod == LiteNetLib.DeliveryMethod.ReliableOrdered &&
                stamp == 20.016f,
                "next permitted frame must immediately retry and stamp after send");

            // 5-second interval preserved after a successful send.
            Assert(!InvokeSend(25.0f, ref stamp, () => { buildCalls++; return packet; }, sendOk, null) &&
                buildCalls == 2 && sentCount == 1 && stamp == 20.016f,
                "5-second legacy resend interval must be preserved");
            Assert(!InvokeSend(25.016f, ref stamp, () => { buildCalls++; return null; }, sendOk, null) &&
                buildCalls == 3 && sentCount == 1 && stamp == 20.016f,
                "overdue build failure after 5s keeps stamp overdue");
            Assert(InvokeSend(25.032f, ref stamp, () => { buildCalls++; return packet; }, sendOk, null) &&
                buildCalls == 4 && sentCount == 2 && stamp == 25.032f,
                "subsequent frame succeeds once dependencies are ready");

            // Jump-triggered faster resend (1s) preserved and retries cleanly if blocked on the first due frame.
            stamp = (float)jumpStamp.Invoke(null, new object[] { 30f });
            Assert(!InvokeSend(30.9f, ref stamp, () => { buildCalls++; return packet; }, sendOk, null) &&
                buildCalls == 4 && sentCount == 2,
                "jump resend must still wait JumpResendSec before triggering");
            Assert(!InvokeSend(31.0f, ref stamp, () => { buildCalls++; return null; }, sendOk, null) &&
                buildCalls == 5 && sentCount == 2 && stamp == 26f,
                "blocked jump resend keeps deadline overdue");
            Assert(InvokeSend(31.016f, ref stamp, () => { buildCalls++; return packet; }, sendOk, null) &&
                buildCalls == 6 && sentCount == 3 && stamp == 31.016f,
                "next frame completes jump resend and stamps");

            // Exceptions in build or send keep stamp overdue and rate-limit error logs via CoopLog.ReportError.
            var coopLogType = asm.GetType("SailwindCoop.Runtime.CoopLog", true);
            var repeatType = coopLogType.GetNestedType("Repeat", System.Reflection.BindingFlags.Public);
            var reportError = coopLogType.GetMethod("ReportError");
            var logSource = new BepInEx.Logging.ManualLogSource("CrestLegacyRetrySmoke");
            int emittedErrors = 0;
            logSource.LogEvent += (_, __) => emittedErrors++;
            object coopLog = System.Activator.CreateInstance(coopLogType, logSource, true);
            object repeat = System.Activator.CreateInstance(repeatType);
            System.Action<System.Exception> onError = e =>
            {
                var rArgs = new object[] { "[CrestWaterSync] Could not send wave phases", e.Message, repeat };
                reportError.Invoke(coopLog, rArgs);
                repeat = rArgs[2];
            };

            for (int i = 0; i < 6; i++)
            {
                Assert(!InvokeSend(37f + i * 0.016f, ref stamp,
                    () => throw new System.InvalidOperationException("boom"), sendOk, onError) &&
                    stamp == 31.016f,
                    "build exception must keep stamp overdue and route to error handler");
            }
            for (int i = 0; i < 4; i++)
            {
                Assert(!InvokeSend(37.2f + i * 0.016f, ref stamp, () => packet,
                    (_, __) => throw new System.InvalidOperationException("send failed"), onError) &&
                    stamp == 31.016f,
                    "send exception must keep stamp overdue so packet is retried");
            }
            int occurrences = (int)repeatType.GetProperty("Occurrences").GetValue(repeat);
            Assert(occurrences == 10 && emittedErrors == 3,
                "repeated legacy send exceptions must be rate-limited by CoopLog.ReportError");
            Assert(InvokeSend(37.5f, ref stamp, () => packet, sendOk, onError) &&
                sentCount == 4 && stamp == 37.5f,
                "recovery after transient exception sends immediately and updates stamp");
        });
    }

    private static void TestCrestInterruptedMerge()
    {
        var buffer = new CrestWaveReplayBuffer();
        var a = CrestMergeTestFrame().Base;
        buffer.SetRoute(1, 1, 10);
        Assert(buffer.AddBase(a) && buffer.Sample(10000, 0f, out _), "first route has a visible surface");
        var b = CrestMergeTestFrame(1.5f).Base;
        b.ServerTick = 10200;
        b.OceanTime = 500.2f;
        b.Sets[0].WorldPhases[0] = 2.2;
        b.Sets[0].Direction = 50;
        buffer.SetRoute(2, 1, 20);
        Assert(buffer.AddBase(b) && buffer.Sample(10200, 0f, out var endpoint), "second route starts the merge");
        // The merge is mid-fade, so the actual displayed state differs from its sampled target.
        float[] weights = { 0.6f, 0f, 0f }, dirs = { 20f, 20f, 20f };
        double[][] phases = { new[] { 1.15, 2.8 }, new[] { 0.15, 2.8 }, new[] { 0.15, 2.8 } };
        buffer.SetRoute(3, 1, 30);
        Assert(buffer.HoldDisplayedSurface(500.2f, weights, dirs, phases), "the interrupted surface is captured");
        Assert(buffer.Sample(10300, 0.05f, out var waiting) && !waiting.IsCurrentRoute &&
            System.Math.Abs(waiting.WaveTime - 500.25f) < 0.001f &&
            System.Math.Abs(waiting.W0 - 0.6f) < 0.001f && waiting.Base.Sets[0].Direction == 20f &&
            System.Math.Abs(waiting.Base.Sets[0].WorldPhases[0] - 1.15) < 0.0001,
            "second handover must continue the displayed blend, not teleport to its former endpoint");
        // The snapshot owns phase storage; scratch arrays can be reused by an incoming blend.
        phases[0][0] = 3.1;
        weights[0] = 0.2f;
        Assert(buffer.Sample(10400, 0.05f, out var waitingMore) &&
            System.Math.Abs(waitingMore.WaveTime - 500.30f) < 0.001f &&
            waitingMore.W0 == waiting.W0 && waitingMore.Base.Sets[0].WorldPhases[0] == 1.15,
            "continuity advances time across delayed-base frames and retains owned visible shape");
        Assert(buffer.Sample(10500, 0f, out var paused) && paused.WaveTime == waitingMore.WaveTime,
            "continuity freezes when playback is paused");
        var c = CrestMergeTestFrame().Base;
        c.ServerTick = 10500;
        c.OceanTime = 500.3f;
        c.Sets[0].WorldPhases[0] = 4;
        Assert(buffer.AddBase(c), "third route base accepted");
        Assert(buffer.Sample(10500, 0.016f, out var current) && current.IsCurrentRoute,
            "the delayed current-route base takes precedence once it arrives");
        weights[0] = waitingMore.W0; phases[0][0] = 1.15;
        Assert(CrestWaveReplayBuffer.NeedsLiveMerge(waitingMore.WaveTime, weights, dirs, phases, current),
            "the new merge starts from the actual displayed shape");
        Assert(b.Sets[0].Direction == 50 && b.Sets[0].WorldPhases[0] == 2.2,
            "the continuity snapshot must not mutate the previously admitted wire base");
        AuditCrestReplayFix("CrestWaterSync", "OnBubbleRouteChanged", "HoldDisplayedSurface");
    }

    private static void TestCrestExtendedPrewarmNegotiation()
    {
        AuditCrestReplayFix("DedicatedClientSession", "HandleHelloExtAck", "CanUseExtendedPrewarm");
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var method = plugin.MainModule.Types.Single(t => t.Name == "DedicatedClientSession")
            .Methods.Single(m => m.Name == "HandleHelloExtAck");
        Assert(method.Body.Instructions.Count(i => i.Operand is MethodReference call && call.Name == "CanUseExtendedPrewarm") == 2,
            "both Hello request and granted capabilities must agree on feature usefulness");
        Assert(CrestPhaseMath.CanUseExtendedPrewarm(true, true, false) &&
            !CrestPhaseMath.CanUseExtendedPrewarm(true, true, true) &&
            !CrestPhaseMath.CanUseExtendedPrewarm(true, false, false) &&
            !CrestPhaseMath.CanUseExtendedPrewarm(false, true, false),
            "extended prewarm remains opt-in for supported legacy fallback only");
    }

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

    private static void TestUnifiedCrestWaveReplay()
    {
        // 1. Cecil IL audit of real Crest.dll ShapeGerstnerBatched + compiled SailwindCoop.dll
        string pluginDir = System.IO.Path.GetDirectoryName(ItemReliabilityTests.PluginPath());
        string crestDll = System.IO.Path.GetFullPath(System.IO.Path.Combine(pluginDir, "..", "..", "..", "Sailwind_Data", "Managed", "Crest.dll"));
        if (System.IO.File.Exists(crestDll))
        {
            using var crest = AssemblyDefinition.ReadAssembly(crestDll);
            var gerstner = crest.MainModule.Types.Single(t => t.FullName == "Crest.ShapeGerstnerBatched");
            int CountCurrentTime(MethodDefinition m) => m.Body.Instructions.Count(ins =>
                ins.Operand is MethodReference mr && mr.DeclaringType.Name == "OceanRenderer" && mr.Name == "get_CurrentTime");

            var updateData = gerstner.Methods.Single(m => m.Name == "UpdateData" && m.Parameters.Count == 0);
            Assert(CountCurrentTime(updateData) == 2, "ShapeGerstnerBatched.UpdateData must preserve its 2 monotonic guard reads");

            var updateBatch4 = gerstner.Methods.Single(m => m.Name == "UpdateBatch" && m.Parameters.Count == 4);
            var getVel = gerstner.Methods.Single(m => m.Name == "GetSurfaceVelocity" && m.Parameters.Count == 3);
            var sampleNorm = gerstner.Methods.Single(m => m.Name == "SampleNormal" && m.Parameters.Count == 3);
            var sampleDisp = gerstner.Methods.Single(m => m.Name == "SampleDisplacement" && m.Parameters.Count == 3);
            foreach (var target in new[] { updateBatch4, getVel, sampleNorm, sampleDisp })
                Assert(CountCurrentTime(target) == 1, target.Name + " must have exactly 1 OceanRenderer.get_CurrentTime call");
        }

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var eval = plugin.MainModule.Types.Single(t => t.Name == "OceanSurfaceEvaluator");
            var precompute = eval.Methods.Single(m => m.Name == "EnsurePrecomputed");
            Assert(precompute.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "ResolveWaveEvaluationTime"),
                "OceanSurfaceEvaluator.EnsurePrecomputed must read separated wave evaluation time");
            var patches = plugin.MainModule.Types.Single(t => t.Name == "CrestWaveClockPatches");
            Assert(patches.Methods.Any(m => m.Name == "ReplaceCurrentTimeTranspiler"),
                "CrestWaveClockPatches must exist in compiled plugin");
        }

        // 2. Real Sailwind gravity profile (wind=0.5, inertia=1.0) and weights > 1.0:
        //    negative test of old TrySharedTimeFrequency + exact verification of separated wave clock.
        float[] wavelengths = { 8.7f, 19.42f, 44.6f };
        float[] angles = { -35f, 14f, 67f };
        float[] leaderPhases = { 0.25f, 2.8f, 5.9f };
        foreach (double offset in new[] { 0.1, -0.1, 3.0, -3.0, 60.0, -60.0, 240.0, -240.0, 3600.0, -3600.0 })
        {
            // Old shared-frequency projection rejects Sailwind's wind spectrum (gravityScale=0.5) even at 0.1s.
            Assert(!CrestPhaseMath.TrySharedTimeFrequency(wavelengths[0], 9.81f, 0.5f, 1f, offset, out _),
                "old shared-frequency projection must reject gravityScale=0.5 at offset " + offset);

            // World-phase origin projection matches GPU-vs-GPU and CPU-vs-CPU exactly across origin shifts.
            float leaderOriginX = 48640f, leaderOriginZ = 45568f;
            float followerOriginX = leaderOriginX + 512f, followerOriginZ = leaderOriginZ - 1024f;
            float dirDeg = -128.2f;
            float realX = -48815f, realZ = -45210f;
            double leaderT = 686.88;
            foreach (float gravScale in new[] { 0.5f, 1.0f })
            {
                for (int i = 0; i < wavelengths.Length; i++)
                {
                    double wp = CrestPhaseMath.ComputeWorldPhase(leaderPhases[i], wavelengths[i], dirDeg, angles[i], leaderOriginX, leaderOriginZ);
                    float localPhi = CrestPhaseMath.ProjectWorldPhaseToLocal(wp, wavelengths[i], dirDeg, angles[i], followerOriginX, followerOriginZ);

                    double rad = (dirDeg + angles[i]) * CrestPhaseMath.Deg2RadD;
                    double k = CrestPhaseMath.TwoPiD / wavelengths[i];
                    double kx = System.Math.Cos(rad) * k;
                    double kz = System.Math.Sin(rad) * k;
                    double omegaGpu = CrestPhaseMath.ComputeGpuTemporalFrequency(wavelengths[i], 9.81f, gravScale, 1f);
                    double omegaCpu = k * System.Math.Sqrt(9.81 / k);

                    double lxLeader = realX + leaderOriginX, lzLeader = realZ + leaderOriginZ;
                    double lxFollower = realX + followerOriginX, lzFollower = realZ + followerOriginZ;

                    double argLeaderGpu = CrestPhaseMath.RepeatPositiveD(kx * lxLeader + kz * lzLeader + leaderPhases[i] + omegaGpu * leaderT, CrestPhaseMath.TwoPiD);
                    double argFollowerGpu = CrestPhaseMath.RepeatPositiveD(kx * lxFollower + kz * lzFollower + localPhi + omegaGpu * leaderT, CrestPhaseMath.TwoPiD);
                    Assert(System.Math.Abs(CrestPhaseMath.ShortestPhaseError((float)argLeaderGpu, (float)argFollowerGpu)) < 0.002f,
                        "GPU phase argument mismatch for gravScale=" + gravScale);

                    double argLeaderCpu = CrestPhaseMath.RepeatPositiveD(kx * lxLeader + kz * lzLeader + leaderPhases[i] + omegaCpu * leaderT, CrestPhaseMath.TwoPiD);
                    double argFollowerCpu = CrestPhaseMath.RepeatPositiveD(kx * lxFollower + kz * lzFollower + localPhi + omegaCpu * leaderT, CrestPhaseMath.TwoPiD);
                    Assert(System.Math.Abs(CrestPhaseMath.ShortestPhaseError((float)argLeaderCpu, (float)argFollowerCpu)) < 0.002f,
                        "CPU phase argument mismatch for gravScale=" + gravScale);

                    // Merge continuity: jumping from prevTime = leaderT + offset to leaderT preserves frame-0 GPU wave.
                    double prevTime = leaderT + offset;
                    double contWp = CrestPhaseMath.ComputeMergeContinuityWorldPhase(wp, omegaGpu, prevTime, leaderT);
                    double beforeArg = CrestPhaseMath.RepeatPositiveD(wp + omegaGpu * prevTime, CrestPhaseMath.TwoPiD);
                    double afterArg = CrestPhaseMath.RepeatPositiveD(contWp + omegaGpu * leaderT, CrestPhaseMath.TwoPiD);
                    Assert(System.Math.Abs(CrestPhaseMath.ShortestPhaseError((float)beforeArg, (float)afterArg)) < 0.001f,
                        "merge continuity phase must preserve frame-0 GPU argument at offset=" + offset);
                }
            }
        }

        // 3. CrestWaveReplayBuffer: interpolation, base isolation, pause freeze, stale 1x, route scoping.
        var buf = new CrestWaveReplayBuffer();
        Assert(buf.SetRoute(1u, 2u, 10u), "initial route accepted");
        Assert(!buf.SetRoute(1u, 2u, 10u), "identical route is a no-op");

        WaveBaseRecord MakeBase(uint baseId, long tick, float oceanT, float w1, float d1, byte up = 1) => new WaveBaseRecord
        {
            BaseId = baseId, ServerTick = tick, OceanTime = oceanT, Rate = 1f, PauseRevision = 0u,
            OriginX = 48640f, OriginZ = 45568f, WavesUp = up, ActiveMask = 7, CurrentMult = 0.2f,
            TargetInertiaAngle = 128f, WavesInertia = 24f, DistanceToLand = 900f, EyesClosed = false,
            Sets = new[]
            {
                new WaveBaseSetRecord { Layout = 10u, Direction = 0f, Weight = 0.9f, Active = true, WorldPhases = new[] { 0.1, 0.2 } },
                new WaveBaseSetRecord { Layout = 11u, Direction = d1, Weight = w1, Active = true, WorldPhases = new[] { 0.3, 0.4 } },
                new WaveBaseSetRecord { Layout = 12u, Direction = -128.8f, Weight = 0.3f, Active = true, WorldPhases = new[] { 0.5, 0.6 } },
            }
        };

        // EnvState arrives before base -> waiting, never fabricates a wave
        buf.AddParamSample(new WaveParamRecord { BaseId = 1u, ServerTick = 10000L, OceanTime = 500f, Rate = 1f, ActiveMask = 7, W0 = 0.9f, W1 = 2.0f, W2 = 0.3f });
        Assert(!buf.Sample(10000.0, 0.016f, out var waiting) && waiting.Status == WaveReplayStatus.WaitingBase,
            "params without base must wait");
        Assert(buf.NeedsBaseRefresh(11000L), "missing base past 1s requests refresh");

        Assert(buf.AddBase(MakeBase(1u, 10000L, 500.0f, 1.8f, -124.2f)), "base 1 added");
        buf.AddParamSample(new WaveParamRecord
        {
            BaseId = 1u, ServerTick = 10250L, OceanTime = 500.25f, Rate = 1f, PauseRevision = 0u,
            WavesUp = 1, ActiveMask = 7, CurrentMult = 0.25f, TargetInertiaAngle = 130f, WavesInertia = 24.5f,
            DistanceToLand = 900f, W0 = 0.95f, W1 = 2.2f, W2 = 0.1f, D0 = 0f, D1 = -124.2f, D2 = -128.8f,
        });

        Assert(buf.Sample(10125.0, 0.016f, out var mid) && mid.Status == WaveReplayStatus.Interpolated &&
            System.Math.Abs(mid.WaveTime - 500.125f) < 0.0005f && System.Math.Abs(mid.W1 - 2.0f) < 0.001f,
            "midpoint interpolation computes exact T(R) and weights > 1.0");

        // Extrapolation up to 500ms, then StaleAutonomous advancing at 1x
        Assert(buf.Sample(10650.0, 0.016f, out var ext) && ext.Status == WaveReplayStatus.Extrapolated &&
            System.Math.Abs(ext.WaveTime - 500.65f) < 0.001f, "bounded extrapolation up to 500ms");
        Assert(buf.Sample(12000.0, 0.05f, out var stale) && stale.Status == WaveReplayStatus.StaleAutonomous &&
            System.Math.Abs(stale.WaveTime - (ext.WaveTime + 0.05f)) < 0.001f,
            "stale stream advances locally at 1x without unbounded fast-forward");

        // Future base 2 param arrives before base 2 -> never mixed with base 1
        buf.AddParamSample(new WaveParamRecord
        {
            BaseId = 2u, ServerTick = 10500L, OceanTime = 500.5f, Rate = 1f, WavesUp = 0, ActiveMask = 7,
            W0 = 0.9f, W1 = 0.0f, W2 = 2.5f, D1 = -140f,
        });
        Assert(buf.MissingBaseId == 2u, "future base id tracked as missing");
        Assert(buf.AddBase(MakeBase(2u, 10500L, 500.5f, 0.0f, -140f, up: 0)) && buf.MissingBaseId == 0u,
            "base 2 clears missing marker");
        // At R=10400 (between base 1 @10250 and base 2 @10500), never interpolates across incompatible bases
        Assert(buf.Sample(10400.0, 0.016f, out var preSwitch) && preSwitch.BaseId == 1u && preSwitch.D1 == -124.2f,
            "before base 2 boundary keeps base 1");
        Assert(buf.Sample(10500.0, 0.016f, out var postSwitch) && postSwitch.BaseId == 2u && postSwitch.D1 == -140f,
            "crossing boundary activates base 2 cleanly");

        // Missing base 3 cleared when a newer base 4 arrives directly
        buf.AddParamSample(new WaveParamRecord
        {
            BaseId = 3u, ServerTick = 10750L, OceanTime = 500.75f, Rate = 1f, WavesUp = 0, ActiveMask = 7,
            W0 = 0.9f, W1 = 0.0f, W2 = 2.5f, D1 = -140f,
        });
        Assert(buf.MissingBaseId == 3u, "missing base 3 recorded");
        Assert(buf.AddBase(MakeBase(4u, 11000L, 501.0f, 0.0f, -145f, up: 0)) && buf.MissingBaseId == 0u,
            "newer base 4 clears older missing base 3 marker");

        // Route change drops old queue but keeps LastSampled for follower->follower continuity;
        // fallback frames must report IsCurrentRoute=false so live merge check is not burned early,
        // and new route's BaseId=1 must be a distinct WaveBaseRecord with IsCurrentRoute=true.
        Assert(buf.SetRoute(1u, 3u, 11u) && buf.BaseCount == 0 && buf.HasLastSampled,
            "route change drops old route queue while keeping last visible state");
        Assert(buf.Sample(11500.0, 0.016f, out var oldRouteFallback) &&
            !oldRouteFallback.IsCurrentRoute && oldRouteFallback.Status == WaveReplayStatus.StaleAutonomous,
            "fallback LastSampled frame must report IsCurrentRoute=false");
        var newRouteBase1 = MakeBase(1u, 20000L, 900.0f, 1.5f, -110f);
        Assert(buf.AddBase(newRouteBase1), "new route base 1 added");
        Assert(buf.Sample(22000.0, 0.05f, out var stalledNewRoute) &&
            stalledNewRoute.IsCurrentRoute &&
            ReferenceEquals(stalledNewRoute.Base, newRouteBase1) &&
            !ReferenceEquals(stalledNewRoute.Base, oldRouteFallback.Base) &&
            stalledNewRoute.Status == WaveReplayStatus.StaleAutonomous &&
            stalledNewRoute.WaveTime > 900.0f && stalledNewRoute.WaveTime < 901.0f,
            "stalled BaseId=1 on a new route must report IsCurrentRoute=true and never reuse previous route's WaveTime or Base");

        // InitialHold back-projection: leadMs <= 1000ms back-projects, >1000ms holds OceanTime, never negative.
        var initBuf = new CrestWaveReplayBuffer();
        initBuf.SetRoute(2u, 1u, 20u);
        Assert(initBuf.AddBase(MakeBase(1u, 10000L, 0.3f, 1.0f, -90f)), "init base added");
        Assert(initBuf.Sample(9800.0, 0.016f, out var backProj) && backProj.Status == WaveReplayStatus.InitialHold &&
            System.Math.Abs(backProj.WaveTime - 0.1f) < 0.001f,
            "InitialHold back-projects within 1000ms");
        Assert(initBuf.Sample(9400.0, 0.016f, out var floorZero) && floorZero.Status == WaveReplayStatus.InitialHold &&
            System.Math.Abs(floorZero.WaveTime - 0.3f) < 0.001f,
            "InitialHold never back-projects below 0");
        Assert(initBuf.Sample(8500.0, 0.016f, out var tooFarLead) && tooFarLead.Status == WaveReplayStatus.InitialHold &&
            System.Math.Abs(tooFarLead.WaveTime - 0.3f) < 0.001f,
            "InitialHold beyond 1000ms holds OceanTime");

        // PauseRevision and Rate boundary isolation + frozen localDt == 0f holds StaleAutonomous and AdvanceAutonomous steady.
        var pauseBuf = new CrestWaveReplayBuffer();
        pauseBuf.SetRoute(3u, 1u, 30u);
        Assert(pauseBuf.AddBase(MakeBase(1u, 10000L, 50.0f, 1.0f, -90f)), "pause test base added");
        pauseBuf.AddParamSample(new WaveParamRecord
        {
            BaseId = 1u, ServerTick = 10400L, OceanTime = 50.1f, Rate = 1f, PauseRevision = 1u,
            WavesUp = 1, ActiveMask = 7, W0 = 0.9f, W1 = 2.0f, W2 = 0.3f,
        });
        // R=10200 sits between PauseRevision 0 (@10000) and PauseRevision 1 (@10400): must NOT interpolate across pause boundary
        Assert(pauseBuf.Sample(10200.0, 0.016f, out var acrossPause) &&
            acrossPause.Status == WaveReplayStatus.Extrapolated && acrossPause.PauseRevision == 0u &&
            System.Math.Abs(acrossPause.W1 - 1.0f) < 0.001f,
            "must not interpolate across PauseRevision boundary");
        // Stalled past 500ms with frozen localDt == 0f must hold WaveTime steady
        Assert(pauseBuf.Sample(12000.0, 0f, out var staleFrozen1) && staleFrozen1.Status == WaveReplayStatus.StaleAutonomous,
            "stale autonomous entered");
        Assert(pauseBuf.Sample(12500.0, 0f, out var staleFrozen2) && staleFrozen2.Status == WaveReplayStatus.StaleAutonomous &&
            System.Math.Abs(staleFrozen2.WaveTime - staleFrozen1.WaveTime) < 1e-6f,
            "frozen localDt == 0f holds StaleAutonomous WaveTime steady");
        // Route change while paused (localDt == 0f) holds old-route AdvanceAutonomous WaveTime steady
        Assert(pauseBuf.SetRoute(3u, 2u, 31u), "route change while paused");
        Assert(pauseBuf.Sample(12600.0, 0f, out var routeFrozen) && !routeFrozen.IsCurrentRoute &&
            System.Math.Abs(routeFrozen.WaveTime - staleFrozen2.WaveTime) < 1e-6f,
            "frozen localDt == 0f holds old-route AdvanceAutonomous WaveTime steady");

        // ClearAll (used on leader promotion / unassigned) clears LastSampled completely
        buf.ClearAll();
        Assert(!buf.HasLastSampled && buf.BaseCount == 0 && !buf.Sample(22000.0, 0.016f, out _),
            "ClearAll drops LastSampled so Leader->Follower demotion never replays pre-leader waves");
    }

    private static void TestNearGroupPlaybackClock()
    {
        var group = new NearGroupPlaybackClock();
        var boatA = new PlayerPlaybackClock();
        var boatB = new PlayerPlaybackClock();
        var list = new System.Collections.Generic.List<NearGroupPlaybackClock.StreamSample>(2);

        // Two 30 Hz streams: local boat A at 40ms age, remote boat B at 180ms age
        double localNow = 1000.0;
        double serverNow = 10000.0;
        for (int i = 0; i < 60; i++)
        {
            localNow += 33.333;
            serverNow += 33.333;
            boatA.Observe((long)(serverNow - 40.0), serverNow, localNow);
            boatB.Observe((long)(serverNow - 180.0), serverNow, localNow);
            list.Clear();
            list.Add(new NearGroupPlaybackClock.StreamSample { IsLocal = true, IsFresh = true, IsIdle = false, DelayMs = boatA.EffectiveDelayMs(100f) });
            list.Add(new NearGroupPlaybackClock.StreamSample { IsLocal = false, IsFresh = true, IsIdle = false, DelayMs = boatB.EffectiveDelayMs(100f) });
            group.Advance(serverNow, localNow, 100f, list);
        }
        double delayWithBoth = group.TargetDelayMs;
        // Boat B (age 180 -> delay ~238ms) is capped at localDelay + 100ms (~215ms) so it cannot drag local controls arbitrarily
        Assert(delayWithBoth >= 115.0 && delayWithBoth <= 260.0 && group.ActiveStreamCount == 2,
            "shared delay covers active near boats within non-local cap: got " + delayWithBoth);

        // Boat B stalls (>1000ms silent) -> excluded; boat A keeps advancing smoothly
        double beforeStallR = group.RenderTick;
        for (int i = 0; i < 40; i++)
        {
            localNow += 33.333;
            serverNow += 33.333;
            boatA.Observe((long)(serverNow - 40.0), serverNow, localNow);
            list.Clear();
            list.Add(new NearGroupPlaybackClock.StreamSample { IsLocal = true, IsFresh = true, IsIdle = false, DelayMs = boatA.EffectiveDelayMs(100f) });
            list.Add(new NearGroupPlaybackClock.StreamSample { IsLocal = false, IsFresh = (localNow - boatB.LastArrivalMs) < 1000.0, IsIdle = false, DelayMs = boatB.EffectiveDelayMs(100f) });
            group.Advance(serverNow, localNow, 100f, list);
        }
        Assert(group.ExcludedStreamCount == 1 && group.ActiveStreamCount == 1 && group.RenderTick > beforeStallR + 1000.0,
            "stalled second stream is excluded while local boat continues advancing");

        // Boarding change (switching IsLocal) preserves continuous R with no jump
        double preBoardR = group.RenderTick;
        localNow += 33.333; serverNow += 33.333;
        list.Clear();
        list.Add(new NearGroupPlaybackClock.StreamSample { IsLocal = false, IsFresh = true, IsIdle = false, DelayMs = 115.0 });
        list.Add(new NearGroupPlaybackClock.StreamSample { IsLocal = true, IsFresh = true, IsIdle = false, DelayMs = 115.0 });
        double postBoardR = group.Advance(serverNow, localNow, 100f, list);
        Assert(System.Math.Abs((postBoardR - preBoardR) - 33.333) < 10.0, "boarding change keeps R continuous");

        // Pause and resume after 5000ms must re-anchor R to fresh serverNow - delay immediately
        // so boats and Crest waves never lag behind post-pause poses.
        double pausedR = group.RenderTick;
        localNow += 5000.0;
        serverNow += 5000.0;
        group.OnPauseResume(localNow);
        localNow += 16.0;
        serverNow += 16.0;
        double resumedR = group.Advance(serverNow, localNow, 100f, list);
        double expectedPostPause = serverNow - group.TargetDelayMs;
        Assert(System.Math.Abs(resumedR - expectedPostPause) < 1.0 && resumedR > pausedR + 4500.0,
            "pause resume must re-anchor R to fresh post-pause server time: got=" + resumedR + " expected=" + expectedPostPause);

        // Unannounced 3000ms stall (e.g. Alt+Tab hitch) also re-anchors R instead of slewing for minutes
        localNow += 3000.0;
        serverNow += 3000.0;
        double afterHitchR = group.Advance(serverNow, localNow, 100f, list);
        Assert(System.Math.Abs(afterHitchR - (serverNow - group.TargetDelayMs)) < 1.0,
            "large drift past MaxSlewDriftMs must re-anchor R immediately");

        // Zero near boats (empty stream list) falls back to floor delay and advances cleanly
        list.Clear();
        localNow += 33.333;
        serverNow += 33.333;
        group.Advance(serverNow, localNow, 100f, list);
        Assert(group.ActiveStreamCount == 0 && System.Math.Abs(group.TargetDelayMs - 100.0) < 0.01,
            "empty near stream list uses floor delay");

        // Idle-only local boat uses localIdleDelay while ActiveStreamCount stays 0
        list.Add(new NearGroupPlaybackClock.StreamSample { IsLocal = true, IsFresh = true, IsIdle = true, DelayMs = 145.0 });
        list.Add(new NearGroupPlaybackClock.StreamSample { IsLocal = false, IsFresh = true, IsIdle = true, DelayMs = 260.0 });
        double idleDelay = group.ComputeTargetDelayMs(100f, list, out int idleActive, out int idleExcluded);
        Assert(idleActive == 0 && idleExcluded == 0 && System.Math.Abs(idleDelay - 145.0) < 0.01,
            "idle-only local boat uses local idle delay without being dragged by remote idle boat");

        // Reset(preservePosition: false) clears HasRenderTick (used on Follower->Leader promotion)
        group.Reset(preservePosition: false);
        Assert(!group.HasRenderTick && group.ActiveStreamCount == 0,
            "Reset clears HasRenderTick so future demotion while paused cannot reuse stale RenderTick");
    }
}
