using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunSleepPhysicsTests()
    {
        Test("Only a sleeping crew's bubble leader speeds physics up, and only at the sea rate", TestSleepPhysicsScale);
        Test("Fast sea sleep step sizing, proximity caps, storm thresholds, pacing and phase machine", TestFastSleepPolicies);
        Test("Sun rate times the physics rate always equals the server clock rate", TestSleepSunRate);
        Test("Sleep clock borrows current engine timing and restores only its own values", TestSleepClockOwnership);
        Test("Sleep safety limits compose without erasing proximity or treating sample gaps as calm", TestSleepSafetyComposition);
        Test("Sleep runtime borrows engine, restores native Crest resources and limits presence scans", VerifySleepRuntimeOwnership);
        Test("Vessel sleep-rate: release uses the two physical snapshot velocities, in both transition directions", TestVesselSleepRateSamples);
        Test("Vessel sleep-rate: late packets, rest, reset and the buffer window keep their units", TestVesselSleepRateOrder);
        Test("Vessel sleep-rate: paused presentation preserves the coherent native player handoff", VerifyPausedPlayerNativeHandoff);
        Test("Vessel sleep-rate: player and NPC takeover consume the same rendered physical sample", VerifyVesselRateWiring);
        Test("Vessel sleep-rate: authority roster, NPC obstacles and safe hazard sampling", TestVesselSafetySeams);
        Test("Vessel sleep-rate: a measured turn spanning an uncertain rate transition cannot kick a released hull", TestVesselAngularSleepRate);
        Test("Sleep physics is wired before pause, released on teardown and never sets native sleep flags", VerifySleepPhysicsWiring);
        Test("Groundings and strong impacts wake a sleeping crew", VerifySleepHullAlarms);
        Test("Grounding on one hull does not silence another hull after boarding it", () =>
        {
            var alarms = new HullGroundingCooldown();
            Assert(alarms.Ready(10, 0), "first scrape must be reported");
            alarms.MarkSent(10, 0);
            Assert(!alarms.Ready(10, 5), "the same scrape must not be repeated");
            Assert(alarms.Ready(11, 5), "a scrape on hull A silenced newly boarded hull B");
            Assert(alarms.Ready(11, 6), "an unsuccessful wake must not arm a timer");
            alarms.MarkSent(11, 6);
            Assert(!alarms.Ready(10, 59) && alarms.Ready(10, 60), "hull A's minute moved after hull B scraped");
            Assert(!alarms.Ready(11, 65) && alarms.Ready(11, 66), "hull B must have its own full minute");
            alarms.Clear();
            Assert(alarms.Ready(11, 2), "another session inherited the old hull timer");
        });
        Test("A player counts as away only after twenty minutes without input", TestSleepAfkThreshold);
    }

    private static void TestSleepAfkThreshold()
    {
        Assert(!SharedSleepTiming.IsAfk(0f) && !SharedSleepTiming.IsAfk(120f) && !SharedSleepTiming.IsAfk(19f * 60f + 59f),
            "a player idle for under twenty minutes must still be waited for");
        Assert(SharedSleepTiming.IsAfk(20f * 60f) && SharedSleepTiming.IsAfk(86400f), "twenty idle minutes must not block the crew");

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var away = plugin.MainModule.Types.Single(t => t.Name == "SleepSync").Methods.Single(m => m.Name == "get_IsLocalAfk");
        Assert(away.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == "IsAfk"),
            "the presence flag must follow the tested rule");
    }

    private static void TestSleepPhysicsScale()
    {
        const float sea = WorldClockRates.SeaSleep, skip = WorldClockRates.TimeskipSleep;
        void Expect(float expected, bool warp, float rate, bool leader, bool ready, float age, string why)
        {
            float actual = SleepPhysicsPolicy.Scale(warp, rate, leader, ready, age);
            Assert(actual == expected, why + ": " + actual);
        }
        Expect(sea, true, sea, true, true, 0f, "a leader must sail at the clock rate");
        Expect(sea, true, sea, true, true, 4.99f, "one or two late clock messages must not stop the ship");
        Expect(1f, true, sea, true, true, 5f, "a silent server must release physics");
        Expect(1f, false, sea, true, true, 0f, "no warp");
        Expect(1f, true, sea, false, true, 0f, "a follower receives poses and stays at normal speed");
        Expect(1f, true, sea, true, false, 0f, "loading, recovery and relocation run at normal speed");
        Expect(1f, true, skip, true, true, 0f, "a time skip moves only the clock");
        Expect(1f, true, 16f, true, true, 0f, "an older server's sea rate must not reach physics");
        Expect(2f, true, 2f, true, true, 0f, "a plugin limit slows physics with the clock");
        Expect(1f, true, 1f, true, true, 0f, "a warp limited to normal speed");
        Expect(1f, true, 0f, true, true, 0f, "a zero rate must not stop physics");
        Expect(1f, true, float.NaN, true, true, 0f, "a broken rate");
        Expect(1f, true, sea, true, true, float.NaN, "a broken age");
    }

    private static void TestFastSleepPolicies()
    {
        // SleepWarpMode-aware Scale
        Assert(SleepPhysicsPolicy.Scale(SleepWarpMode.SeaPhysics, 16f, true, true, 0f) == 16f, "16x SeaPhysics leader must run at 16x");
        Assert(SleepPhysicsPolicy.Scale(SleepWarpMode.SeaPhysics, 16f, true, true, 0f, maxClientRate: 4f) == 4f,
            "local safety/menu/storm cap must clamp valid sea rate to 4x instead of collapsing to 1x");
        Assert(SleepPhysicsPolicy.Scale(SleepWarpMode.SeaPhysics, 32f, true, true, 0f) == 1f,
            "rate above HardMaxSeaSleep must fall back to 1x");
        Assert(SleepPhysicsPolicy.Scale(SleepWarpMode.SeaPhysics, 16f, true, true, 0f, anyUnmooredSimulatedBoat: false) == 1f,
            "a leader whose simulated boats are all moored must stay at 1x");
        Assert(SleepPhysicsPolicy.Scale(SleepWarpMode.Timeskip, 4f, true, true, 0f) == 1f, "Timeskip must stay at 1x even at 4x rate");
        Assert(SleepPhysicsPolicy.Scale(SleepWarpMode.None, 4f, true, true, 0f) == 1f, "None mode must stay at 1x");

        // FixedStepMultiplier (Phase 0 validated: 1x <= 4x, 2x <= 8x, 3x > 8x)
        Assert(SleepPhysicsPolicy.FixedStepMultiplier(1f) == 1f && SleepPhysicsPolicy.FixedStepMultiplier(4f) == 1f, "step mult <= 4x");
        Assert(SleepPhysicsPolicy.FixedStepMultiplier(6f) == 2f && SleepPhysicsPolicy.FixedStepMultiplier(8f) == 2f, "step mult 6x..8x");
        Assert(SleepPhysicsPolicy.FixedStepMultiplier(12f) == 3f && SleepPhysicsPolicy.FixedStepMultiplier(16f) == 3f, "step mult 12x..16x");

        // Storm thresholds + Schmitt-trigger exit hysteresis + calm hold timer (prevents boundary chatter)
        Assert(!SleepPhysicsPolicy.IsHeavyStorm(28f, 0f, 30000f, 0f), "clear open-ocean trade winds (~28 wavesMag) must NOT trigger heavy storm");
        Assert(SleepPhysicsPolicy.IsHeavyStorm(36f, 0f, 8000f, 0f), "extreme gale wave magnitude (>=36) is heavy storm");
        Assert(SleepPhysicsPolicy.IsHeavyStorm(10f, 0.3f, 8000f, 0f), "heavy rain is heavy storm");
        Assert(SleepPhysicsPolicy.IsHeavyStorm(10f, 0f, 3500f, 0f), "close storm (<4000m) is heavy storm");
        Assert(SleepPhysicsPolicy.IsHeavyStorm(10f, 0f, 8000f, 0.03f), "flooding hull is heavy storm");
        Assert(SleepPhysicsPolicy.IsHeavyStorm(10f, 0f, 8000f, 0f, currentlyInStorm: false, weatherReportsStorm: true), "WeatherStorms='storm' is heavy storm");

        var storm = new SleepStormHysteresis();
        Assert(!storm.Update(0f, 30.0f, 0f, 8000f, 0f), "clear open-ocean breeze stays calm");
        Assert(storm.Update(1f, 36.1f, 0f, 8000f, 0f), "crossing enter threshold triggers storm immediately");
        Assert(storm.Update(2f, 34.0f, 0f, 8000f, 0f), "dipping to 34.0 (above exit 32.0) stays in storm");
        Assert(storm.Update(10f, 33.0f, 0f, 8000f, 0f), "staying above exit threshold never starts calm hold");
        Assert(storm.Update(11f, 31.0f, 0f, 8000f, 0f), "dropping below exit threshold begins 6s calm hold");
        for (float t = 11.25f; t <= 16.5f; t += 0.25f)
            Assert(storm.Update(t, 31.0f, 0f, 8000f, 0f), "still held in storm before six seconds, t=" + t);
        Assert(storm.Update(16.6f, 32.5f, 0f, 8000f, 0f), "gust back above exit threshold resets calm hold");
        Assert(storm.Update(17f, 30.0f, 0f, 8000f, 0f), "new calm hold starts at t=17");
        for (float t = 17.25f; t < 23f; t += 0.25f)
            Assert(storm.Update(t, 30.0f, 0f, 8000f, 0f), "still in storm before six seconds, t=" + t);
        Assert(storm.Update(22.9f, 30.0f, 0f, 8000f, 0f), "still in storm at 5.9s of new hold");
        Assert(!storm.Update(23.0f, 30.0f, 0f, 8000f, 0f), "exits storm cleanly after 6.0s continuous calm");

        // ProximityCap + spatial hysteresis when relaxing a tighter cap
        Assert(SleepPhysicsPolicy.ComputeProximityCap(2500f, 1000f, false, false) == (byte)WorldClockRates.HardMaxSeaSleep, "open ocean = HardMaxSeaSleep");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(800f, 1000f, false, false) == 8, "600..1000m = 8x");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(500f, 1000f, false, false) == 4, "300..600m = 4x");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(200f, 1000f, false, false) == 2, "<300m = 2x");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(2500f, 60f, false, false) == 2, "<80m to vessel = 2x");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(2500f, 1000f, true, false) == 4, "heavy storm = 4x");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(2500f, 1000f, false, true) == 4, "unsettled hull = 4x");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(340f, 1000f, false, false, previousCap: 2) == 2, "relaxing from 2x holds until >=380m");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(390f, 1000f, false, false, previousCap: 2) == 4, "past 380m relaxes from 2x to 4x");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(650f, 1000f, false, false, previousCap: 4) == 4, "relaxing from 4x holds until >=700m");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(1080f, 1000f, false, false, previousCap: 8) == 8, "relaxing from 8x holds until >=1150m");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(1160f, 1000f, false, false, previousCap: 8) == (byte)WorldClockRates.HardMaxSeaSleep, "past 1150m relaxes from 8x to open ocean");

        // LeaderPhysicsRate retains recent sea ceiling briefly across server rate drops (handover hold / wake)
        // so in-flight 16x leader packets are not divided by 1x, while failing closed once leader slows or goes silent.
        Assert(SleepPhysicsPolicy.LeaderPhysicsRate(16f, 16f, 16f, true) == 16f, "steady 16x cruise");
        Assert(SleepPhysicsPolicy.LeaderPhysicsRate(16f, 1f, 16f, true) == 16f, "handover hold/wake drop must keep 16x while leader HostTimeScale is still 16x");
        Assert(SleepPhysicsPolicy.LeaderPhysicsRate(16f, 2f, 16f, true) == 16f, "proximity drop to 2x must keep 16x for in-flight packets until leader slows");
        Assert(SleepPhysicsPolicy.LeaderPhysicsRate(2f, 2f, 16f, true) == 2f, "once leader reports 2x, LeaderPhysicsRate drops immediately to 2x");
        Assert(SleepPhysicsPolicy.LeaderPhysicsRate(1f, 1f, 16f, true) == 1f, "once leader reports 1x, LeaderPhysicsRate drops immediately to 1x");
        Assert(SleepPhysicsPolicy.LeaderPhysicsRate(16f, 1f, 1f, true) == 1f, "after ceiling decay expires, LeaderPhysicsRate fails closed to 1x");
        Assert(SleepPhysicsPolicy.LeaderPhysicsRate(16f, 16f, 16f, false) == 1f, "silent leader (!hasRecentHostState) must fail closed to 1x");

        // SharedSleepTiming.EffectiveScale snaps minor steady-state jitter (>= 98% of nominal) to nominal.
        Assert(SharedSleepTiming.EffectiveScale(16f, 3.98f, 0.25f) == 16f, "99.5% of 16x must snap cleanly to 16x");
        Assert(Math.Abs(SharedSleepTiming.EffectiveScale(16f, 3.2f, 0.25f) - 12.8f) < 0.001f, "real CPU saturation must still report measured scale");

        // SunRate invariant across all new rungs
        foreach (float server in new[] { 1f, 2f, 4f, 6f, 8f, 12f, 16f, 144f })
            foreach (float scale in new[] { 1f, 2f, 4f, 6f, 8f, 12f, 16f })
            {
                float hps = SleepPhysicsPolicy.SunRate(server, scale) * scale;
                Assert(Math.Abs(hps - server / WorldClockRates.SecondsPerGameHour) < 1e-6f, "SunRate invariant at " + server + "/" + scale);
            }

        // SleepPacingEstimator: starts at 8x, never pre-escalates past 8x during 4x fade-out, ramps 8->12->16, backs off on saturation
        var est = new SleepPacingEstimator();
        est.Reset(16);
        Assert(est.SustainableSeaRate == 8, "initial sustainable rate should be 8x");
        for (int i = 0; i < 200; i++) est.Sample(0.01f, 0.04f, 4f, 16); // 2s at 4x must stay <= 8x (no runaway pre-escalation)
        Assert(est.SustainableSeaRate == 8, "fade-out at 4x must not pre-escalate past 8x, got " + est.SustainableSeaRate);
        for (int i = 0; i < 150; i++) est.Sample(0.01f, 0.08f, 8f, 16); // 1.5s at 8x promotes to 12x and stops at 12x (no skipping to 16x)
        Assert(est.SustainableSeaRate == 12, "headroom at 8x promotes to 12x without skipping, got " + est.SustainableSeaRate);
        for (int i = 0; i < 60; i++) est.Sample(0.01f, 0.12f, 12f, 16); // 100 FPS at 12x -> promotes to 16x
        Assert(est.SustainableSeaRate == 16, "headroom at 12x promotes to 16x, got " + est.SustainableSeaRate);
        // When a storm/proximity drop pulls physics back to 4x, SustainableSeaRate must re-clamp to <= 8x
        // so recovery ramps smoothly (4 -> 8 -> 12 -> 16) instead of jumping straight 4 -> 16.
        est.Sample(0.01f, 0.04f, 4f, 16);
        Assert(est.SustainableSeaRate == 8, "drop from 16x to 4x must re-clamp SustainableSeaRate to 8x, got " + est.SustainableSeaRate);
        for (int i = 0; i < 60; i++) est.Sample(0.01f, 0.04f, 4f, 16);
        Assert(est.SustainableSeaRate == 8, "sustained 4x after drop stays capped at 8x until promoted, got " + est.SustainableSeaRate);
        for (int i = 0; i < 60; i++) est.Sample(0.01f, 0.08f, 8f, 16);
        Assert(est.SustainableSeaRate == 12, "recovery at 8x promotes to 12x, got " + est.SustainableSeaRate);
        for (int i = 0; i < 60; i++) est.Sample(0.01f, 0.12f, 12f, 16);
        Assert(est.SustainableSeaRate == 16, "recovery at 12x promotes back to 16x, got " + est.SustainableSeaRate);
        for (int i = 0; i < 10; i++) est.Sample(0.06f, 0.54f, 16f, 16); // 9x effective < 16*0.9 -> backs off
        Assert(est.SustainableSeaRate <= 8, "CPU saturation backs off from 16x, got " + est.SustainableSeaRate);

        // SleepFastForwardStateMachine: full lifecycle + WakeBarrier
        var sm = new SleepFastForwardStateMachine();
        Assert(sm.Step(true, true, false, true, false, false, true, 0.016f) == SleepFastForwardPhase.FadingOut, "fading out");
        Assert(sm.Step(true, true, true, true, false, false, true, 0.016f) == SleepFastForwardPhase.BlackoutCruise, "enters blackout cruise");
        Assert(sm.RenderSheddingDesired && sm.UseInstantOriginShift, "blackout enables shedding and instant shift");
        Assert(sm.Step(true, true, true, true, true, false, true, 0.016f) == SleepFastForwardPhase.CruiseRendered, "storm drops to CruiseRendered");
        Assert(!sm.RenderSheddingDesired, "storm disables shedding");
        Assert(sm.Step(false, true, true, true, false, false, true, 0.016f) == SleepFastForwardPhase.WakeBarrier, "exiting blackout enters WakeBarrier");
        Assert(sm.Step(false, true, true, true, false, false, true, 0.016f) == SleepFastForwardPhase.WakeBarrier, "leader barrier waits min frames");
        Assert(sm.Step(false, true, true, true, false, false, true, 0.016f) == SleepFastForwardPhase.Idle, "leader barrier clears after 2 frames");

        // Follower WakeBarrier waits for env settled or 300ms timeout
        sm.Reset();
        sm.Step(true, true, true, true, false, false, false, 0.016f);
        Assert(sm.Step(false, true, true, true, false, false, false, 0.016f) == SleepFastForwardPhase.WakeBarrier, "follower enters WakeBarrier");
        Assert(sm.Step(false, true, true, true, false, false, false, 0.1f) == SleepFastForwardPhase.WakeBarrier, "follower waits if env not settled");
        Assert(sm.Step(false, true, true, true, false, true, false, 0.016f) == SleepFastForwardPhase.Idle, "follower clears once env settled");
    }

    private static void TestSleepClockOwnership()
    {
        var clock = new SleepTimeOwnership();
        Assert(clock.RestoredStep(0.01f) == 0.01f && clock.RestoredScale(2f, 2f) == 2f,
            "idle cleanup must not claim engine timing");
        Assert(!clock.TryAcquire(0f, 0.02f) && !clock.TryAcquire(1f, float.NaN),
            "paused or broken engine timing cannot be borrowed");
        Assert(clock.TryAcquire(1f, 0.02f), "running clock can be borrowed");
        float fast = clock.ActiveStep(16f);
        Assert(Math.Abs(fast - 0.06f) < 1e-6f, "16x uses three times the borrowed fixed step");
        clock.SetLastFixedStep(fast);
        Assert(clock.RestoredStep(fast) == 0.02f && clock.RestoredScale(16f, 16f) == 1f,
            "normal wake restores both borrowed values");
        Assert(clock.RestoredStep(0.015f) == 0.015f && clock.RestoredScale(0.5f, 16f) == 0.5f,
            "foreign changes are never overwritten by release");
        clock.ObserveExternal(2f, 0.01f, 16f);
        float updated = clock.ActiveStep(8f);
        clock.SetLastFixedStep(updated);
        Assert(Math.Abs(updated - 0.02f) < 1e-6f && clock.RestoredStep(updated) == 0.01f &&
            clock.RestoredScale(8f, 8f) == 2f, "reapplying warp after external changes preserves the newest baseline");
        clock.Release();
        Assert(clock.TryAcquire(0.5f, 0.03f) && clock.BaseScale == 0.5f && clock.BaseFixedStep == 0.03f,
            "a later sleep borrows current timing rather than the previous session's baseline");
        clock.Release();
        Assert(clock.TryAcquire(1f, 0.22222f), "native sleep-sized step is still restorable");
        float safeStep = clock.ActiveStep(16f);
        clock.SetLastFixedStep(safeStep);
        Assert(safeStep < 0.067f && clock.RestoredStep(safeStep) == 0.22222f,
            "large borrowed step is bounded during sleep and restored exactly afterwards");
    }

    private static void TestSleepSafetyComposition()
    {
        Assert(SleepPhysicsPolicy.ComputeProximityCap(150f, 55f, true, true) == 2,
            "unsettled hull/storm must not raise a stricter 2x proximity limit");
        byte cap = SleepPhysicsPolicy.ComputeProximityCap(290f, 1000f, false, false);
        Assert(cap == 2, "close shoreline enters 2x latch");
        cap = SleepPhysicsPolicy.ComputeProximityCap(340f, 1000f, false, true, cap);
        Assert(cap == 2, "unsettled hull may not erase the 2x latch inside its exit margin");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(340f, 1000f, false, false, cap) == 2,
            "settled hull leaves the proximity latch unchanged");
        Assert(SleepPhysicsPolicy.ComputeProximityCap(380f, 1000f, false, false, cap) == 4,
            "the 2x margin can still release at 380m");

        var storm = new SleepStormHysteresis();
        Assert(storm.Update(0f, 36f, 0f, 8000f, 0f), "storm enters immediately");
        Assert(storm.Update(0.25f, 28f, 0f, 8000f, 0f), "first calm sample starts hold");
        Assert(storm.Update(20f, 28f, 0f, 8000f, 0f), "a suspended client has not observed continuous calm");
        for (float t = 20.25f; t < 26f; t += 0.25f)
            Assert(storm.Update(t, 28f, 0f, 8000f, 0f), "new hold must elapse after gap");
        Assert(!storm.Update(26f, 28f, 0f, 8000f, 0f), "fresh elapsed calm clears storm");
        storm.Update(27f, 36f, 0f, 8000f, 0f);
        for (float t = 27.25f; t <= 34f; t += 0.25f)
            Assert(storm.Update(t, float.NaN, 0f, 8000f, 0f), "missing wave data is not observed calm");
    }

    private static void VerifySleepRuntimeOwnership()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Find(string name, string method) => plugin.MainModule.Types
            .Single(t => t.Name == name).Methods.Single(m => m.Name == method);
        int Index(MethodDefinition m, Func<Instruction, bool> predicate) => m.Body.Instructions.ToList().FindIndex(i => predicate(i));
        Func<Instruction, bool> Call(string name) => i => i.Operand is MethodReference r && r.Name == name;
        var apply = Find("SleepPhysics", "Apply");
        Assert(Index(apply, Call("TryAcquire")) >= 0 && Index(apply, Call("RestoredScale")) >= 0 && Index(apply, Call("Release")) >= 0,
            "the live SleepPhysics transition must use the tested ownership policy");
        var cleanup = Find("SleepWaterCollProvider", "CleanUp");
        Assert(Index(cleanup, Call("DisposeCollision")) >= 0 && Index(cleanup, Call("DisposeFlow")) >= 0,
            "native Crest cleanup must reach both detached provider resources");
        var activate = Find("SleepWaterCollProvider", "Activate");
        int ownBeforeMutation = Index(activate, i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "_swappedOcean");
        Assert(ownBeforeMutation >= 0 && ownBeforeMutation < Index(activate, Call("SetValue")),
            "partial provider activation must have a restoration owner before the first write");
        var fast = Find("SleepFastForwardController", "Tick");
        Assert(fast.Body.Instructions.Count(i => Call("FaultAndRestore")(i)) >= 3,
            "both water and render activation failures must fall back, as well as catch faults");
        var presence = Find("SleepSync", "TickPresence");
        int leader = Index(presence, Call("IsHostOrBubbleLeader")), telemetry = Index(presence, Call("FillPresenceTelemetry"));
        Assert(leader >= 0 && telemetry > leader && presence.Body.Instructions.Skip(leader).Take(telemetry - leader).Any(i => i.OpCode == OpCodes.Ret),
            "followers return before telemetry until their normal presence interval");
        Assert(Index(presence, Call("LocalPresence")) > telemetry,
            "ordinary expensive native presence scan runs only when telemetry or cadence requires it");
    }

    private static void TestSleepSunRate()
    {
        foreach (float server in new[] { 1f, 2f, 4f, 16f, 144f })
            foreach (float scale in new[] { 1f, 2f, 4f })
            {
                float hoursPerRealSecond = SleepPhysicsPolicy.SunRate(server, scale) * scale;
                Assert(Math.Abs(hoursPerRealSecond - server / WorldClockRates.SecondsPerGameHour) < 1e-6f,
                    "time would be counted twice at clock " + server + " and physics " + scale);
            }
    }

    private static void VerifySleepPhysicsWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        TypeDefinition Type(string name) => plugin.MainModule.Types.Single(t => t.Name == name);
        MethodDefinition Find(string type, string name) => Type(type).Methods.Single(m => m.Name == name);
        int IndexOf(MethodDefinition m, string type, string method, int from = 0)
        {
            var body = m.Body.Instructions;
            for (int i = from; i < body.Count; i++)
                if (body[i].Operand is MethodReference r && r.DeclaringType.Name == type && r.Name == method) return i;
            return -1;
        }

        var steps = Find("CoopBehaviour", "BuildSteps").Body.Instructions
            .Where(i => i.OpCode == OpCodes.Ldstr).Select(i => (string)i.Operand).ToList();
        int sleepStep = steps.IndexOf("SleepPhysics.Tick");
        Assert(sleepStep >= 0 && sleepStep < steps.IndexOf("Pause.Tick") && sleepStep < steps.IndexOf("HostPause.Tick"),
            "a pause must capture the rate after sleep has released it");

        var teardown = Find("CoopBehaviour", "TeardownSession");
        int cleared = IndexOf(teardown, "SleepPhysics", "Clear");
        Assert(cleared >= 0 && cleared < IndexOf(teardown, "JoinPause", "Clear") && cleared < IndexOf(teardown, "EnvironmentSync", "Clear"),
            "teardown must release physics before the pause restores its rate");
        var update = Find("CoopBehaviour", "Update");
        int awaiting = IndexOf(update, "CoopBehaviour", "get_ClientAwaitingWorldSync");
        Assert(awaiting >= 0 && IndexOf(update, "SleepPhysics", "Release", awaiting) > awaiting,
            "a rejoining client skips the steps and must not keep a raised rate");
        Assert(IndexOf(Find("SleepPhysics", "Apply"), "JoinPause", "SetResumeTimeScale") >= 0 &&
            IndexOf(Find("SleepPhysics", "Apply"), "EnvironmentSync", "ApplySunRate") >= 0,
            "a rate change under a pause must reach its resume rate, and the Sun must follow at once");

        Assert(IndexOf(Find("EnvironmentSync", "OnWorldClockState"), "EnvironmentSync", "ApplySunRate") >= 0 &&
            IndexOf(Find("EnvironmentSync", "ApplySunRate"), "SleepPhysicsPolicy", "SunRate") >= 0 &&
            IndexOf(Find("EnvironmentSync", "Tick"), "SharedSleepTiming", "EffectiveScale") >= 0,
            "the clock must divide the Sun rate and advertise the measured physics rate");
        Assert(IndexOf(Find("SleepSync", "AdjustNeeds"), "SleepPhysics", "get_SimulatedUnscaledDelta") >= 0 &&
            IndexOf(Find("NeedsFrameRatePatches", "FoodDebtStep"), "SleepPhysics", "get_SimulatedUnscaledDelta") >= 0,
            "needs read the divided Sun rate and must use simulated time");
        Assert(IndexOf(Find("CoopBehaviour", "get_TimerDt"), "SleepPhysics", "get_Active") >= 0 &&
            IndexOf(Find("BoatDamageSync", "SendSnapshot"), "SleepPhysics", "get_Active") >= 0,
            "a leader must not send poses four times as often");
        Assert(IndexOf(Find("BilgePumpSync", "Tick"), "SleepPhysics", "get_Active") >= 0,
            "pump strokes must be sent at the normal real-time rate");
        var beltSteps = Type("CoopBehaviour").NestedTypes.SelectMany(t => t.Methods).Concat(Type("CoopBehaviour").Methods)
            .Where(m => m.HasBody && IndexOf(m, "PlayerBelt", "Tick") >= 0).ToList();
        Assert(beltSteps.Count == 1 && IndexOf(beltSteps[0], "CoopBehaviour", "get_TimerDt") >= 0,
            "the belt must not repeat four times as often");
        Assert(IndexOf(Find("CrestWaterSync", "PreUpdaterUpdate"), "SleepPhysics", "get_Active") >= 0 &&
            IndexOf(Find("CrestWaterSync", "Capture"), "CrestWaterSync", "CaptureReplayEnv") >= 0 &&
            IndexOf(Find("CrestWaterSync", "CaptureReplayEnv"), "SleepPhysics", "get_Active") >= 0,
            "a sleeping crew must sail on the game's calmer waves on every machine");

        // Protocol158: each snapshot carries native motion and its own presentation rate.
        foreach (string[] receive in new[] { new[] { "BoatSync", "OnBoatState", "Place" }, new[] { "NpcBoatSync", "OnNpcBoatState", "ApplyRemote" } })
            Assert(Find(receive[0], receive[1]).Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "MotionRate") &&
                IndexOf(Find(receive[0], receive[1]), "EnvironmentSync", "get_LeaderPhysicsRate") < 0 &&
                IndexOf(Find(receive[0], receive[2]), "EnvironmentSync", "get_LeaderPhysicsRate") < 0,
                receive[0] + " must keep the actual packet rate, independent of EnvState arrival order");
        foreach (string far in new[] { "HorizonVisualProxy.Receive", "FarBoatRenderer.OnFarBoatState" })
            Assert(Find(far.Split('.')[0], far.Split('.')[1]).Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "MotionRate") &&
                IndexOf(Find(far.Split('.')[0], far.Split('.')[1]), "EnvironmentSync", "get_SeaSleepRate") < 0,
                far + " must use the source's rate even if its bubble is slower than the world calendar");
        foreach (string reset in new[] { "Tick", "Clear" })
            Assert(Find("EnvironmentSync", reset).Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld &&
                i.Operand is FieldReference f && f.Name == "_rateRealStamp" && i.Previous.OpCode == OpCodes.Ldc_R4),
                "a new leader must not report a rate measured since the game started");
        foreach (string member in new[] { "BoatSync.RestoreClientBoat", "BoatSync.TryGetSimulatedBodyPose" })
            Assert(Find(member.Split('.')[0], member.Split('.')[1]).Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "PhysicalVelocity"),
                member + " would release a hull at four times its speed");

        var npcRelease = Find("NpcBoatSync", "ReleaseSlavedBoat");
        Assert(npcRelease.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "Velocity") &&
            !npcRelease.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "MotionRate"),
            "NPC promotion must use native velocity, even with zero presentation rate");

        // With these flags the game freezes other players' boats and lets its own WakeUp take the clock.
        Assert(!Type("SleepPhysics").Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Any(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference f && f.DeclaringType.Name == "GameState"),
            "sleep physics must not set native sleep flags");

        // Fast sea sleep Phase 3/4 IL safety invariants: fixedDeltaTime rollback, AFK cargo freeze,
        // blackout origin shift, VR guard, exception-safe Crest hook and quit teardown.
        Assert(IndexOf(Find("SleepPhysics", "Apply"), "Time", "set_fixedDeltaTime") >= 0 &&
            IndexOf(Find("SleepPhysics", "Apply"), "SleepPhysics", "RestoreFixedDeltaTime") >= 0 &&
            IndexOf(Find("SleepPhysics", "Release"), "SleepFastForwardController", "Release") >= 0 &&
            IndexOf(Find("SleepPhysics", "Clear"), "SleepFastForwardController", "Clear") >= 0,
            "SleepPhysics must manage fixedDeltaTime and release/clear SleepFastForwardController");
        Assert(IndexOf(Find("CoopBehaviour", "OnApplicationQuit"), "SleepPhysics", "Clear") >= 0,
            "OnApplicationQuit must restore sleep physics and render shedding");
        Assert(IndexOf(Find("ItemPatches", "PreItemRigidbodyFixedUpdate"), "ScopedCargoFreeze", "CargoSleeping") >= 0 &&
            IndexOf(Find("ScopedCargoFreeze", "CargoSleeping"), "SleepPhysics", "get_FreezeCargoActive") >= 0 &&
            IndexOf(Find("ItemPatches", "PostItemRigidbodyFixedUpdate"), "SleepPhysics", "get_FreezeCargoActive") >= 0 &&
            IndexOf(Find("ItemSync", "HoldsSleepingCargo"), "ScopedCargoFreeze", "CargoSleeping") >= 0,
            "AFK bubble leader must freeze deck cargo before and after vanilla ItemRigidbody.FixedUpdate");
        Assert(Find("SleepSync", "get_HasPendingCleanup").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_deferredWakeFade") &&
            IndexOf(Find("SleepSync", "CancelForPassOut"), "SleepFastForwardController", "ForceRestoreAll") >= 0 &&
            IndexOf(Find("CoopBehaviour", "Update"), "SleepSync", "TickPendingCleanup", awaiting) > awaiting,
            "deferred wake fade must drain cleanly on rejoin/disconnect and never clobber pass-out");
        Assert(IndexOf(Find("OriginCatchUp", "PreUpdate"), "SleepFastForwardController", "get_UseInstantOriginShift") >= 0,
            "OriginCatchUp must support blackout instant shift without host settle stall");
        var crestHook = Find("SleepRenderShedder", "PreOceanRunUpdate");
        Assert(crestHook.Body.HasExceptionHandlers &&
            IndexOf(crestHook, "SleepFastForwardController", "FaultAndRestore") >= 0,
            "Crest RunUpdate prefix must swallow exceptions and restore all state on fault");
        var vrCheck = Find("SleepFastForwardController", "IsVrActive");
        Assert(vrCheck.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "VREnabled") &&
            IndexOf(vrCheck, "HelmVRCompat", "get_IsVrActive") >= 0,
            "Render shedding must check GameState.VREnabled and HelmVRCompat.IsVrActive to stay off in VR");
    }

    private static void VerifySleepHullAlarms()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Find(string type, string name) =>
            plugin.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition m, string method) => m.Body.Instructions.Any(i =>
            i.Operand is MethodReference r && r.Name == method);
        var applied = Find("SleepPatches", "Apply").Body.Instructions
            .Where(i => i.OpCode == OpCodes.Ldstr).Select(i => (string)i.Operand).ToList();
        Assert(applied.Contains("IsScraping") && applied.Contains("PostScrape") && applied.Contains("PostStrongImpact"),
            "the hull hooks must be installed");
        foreach (string[] hook in new[] { new[] { "PostScrape", "GroundingAlarm" }, new[] { "PostStrongImpact", "ImpactAlarm" } })
        {
            Assert(Find("SleepPatches", hook[0]).Body.HasExceptionHandlers && Calls(Find("SleepPatches", hook[0]), hook[1]),
                hook[0] + " must reach the alarm and swallow its own exceptions");
            Assert(Calls(Find("SleepSync", hook[1]), "SailsAsleep") && Calls(Find("SleepSync", hook[1]), "BoatAlarm"),
                hook[1] + " must ring only for a hull that sails while its crew sleeps");
        }
        Assert(Calls(Find("SleepSync", "SailedAsleep"), "get_SeaSleepRate") && Calls(Find("SleepSync", "SailsAsleep"), "SailedAsleep") && Calls(Find("SleepSync", "SailsAsleep"), "Moored"),
            "a hull rubbing the quay must not end a time skip");
        Assert(Calls(Find("SleepSync", "Tick"), "SailedAsleep"),
            "the rest of the crew must still notice the bottom just after the first one up ended the sleep");
        var scrape = Find("SleepSync", "GroundingAlarm").Body.Instructions;
        int CallOffset(string type, string name) => scrape.Single(i =>
            i.Operand is MethodReference m && m.Name == name && m.DeclaringType.Name == type).Offset;
        int ready = CallOffset("HullGroundingCooldown", "Ready"), sent = CallOffset("HullGroundingCooldown", "MarkSent");
        int wake = CallOffset("SleepSync", "WakeFromHull"), notify = CallOffset("SleepSync", "BoatAlarm");
        Assert(CallOffset("Object", "GetInstanceID") < ready && ready < Math.Min(wake, notify) &&
            scrape.Any(i => i.Offset > Math.Max(wake, notify) && i.Offset < sent &&
                i.OpCode.FlowControl == FlowControl.Cond_Branch && i.Operand is Instruction target && target.Offset > sent),
            "the live hull's cooldown must be checked before either wake and armed only after a successful wake");
        Assert(!Find("SleepPatches", "PostStrongImpact").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "lastBoat"),
            "the leader must report hits of hulls it is not aboard");
        Assert(Calls(Find("SleepPatches", "PostScrape"), "get_LeaderPhysicsRate"),
            "a follower must not take streamed sleep speed for dragging");

        string game = GameAssemblyPath();
        VerifyAssemblyMembers(game, "Assembly-CSharp",
            new System.Collections.Generic.Dictionary<string, string[]> { { "BoatImpactSounds", new[] { "boat", "strongImpactTreshold" } } },
            new System.Collections.Generic.Dictionary<string, string[]> { { "BoatImpactSounds", new[] { "Impact(Collision)", "IsScraping(Transform)" } } });
    }
}
