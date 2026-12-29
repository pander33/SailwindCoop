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
        Test("Sun rate times the physics rate always equals the server clock rate", TestSleepSunRate);
        Test("Vessel sleep-rate: release uses the two physical snapshot velocities, in both transition directions", TestVesselSleepRateSamples);
        Test("Vessel sleep-rate: late packets, rest, reset and the buffer window keep their units", TestVesselSleepRateOrder);
        Test("Vessel sleep-rate: player and NPC takeover consume the same rendered physical sample", VerifyVesselRateWiring);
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
            IndexOf(Find("CrestWaterSync", "Capture"), "SleepPhysics", "get_Active") >= 0,
            "a sleeping crew must sail on the game's calmer waves on every machine");

        // Streamed velocities are per real second; a body that starts simulating must not keep the sleep rate.
        // The rate comes with the pose: read live, it drops when the server falls silent and leaves the pose's speed behind.
        foreach (string[] receive in new[] { new[] { "BoatSync", "OnBoatState", "Place" }, new[] { "NpcBoatSync", "OnNpcBoatState", "ApplyRemote" } })
            Assert(IndexOf(Find(receive[0], receive[1]), "EnvironmentSync", "get_LeaderPhysicsRate") >= 0 &&
                IndexOf(Find(receive[0], receive[2]), "EnvironmentSync", "get_LeaderPhysicsRate") < 0,
                receive[0] + " must keep the rate each pose arrived with");
        foreach (string far in new[] { "HorizonVisualProxy.Receive", "FarBoatRenderer.OnFarBoatState" })
            Assert(IndexOf(Find(far.Split('.')[0], far.Split('.')[1]), "EnvironmentSync", "get_SeaSleepRate") >= 0,
                far + " would show another crew's ship jumping between samples");
        foreach (string reset in new[] { "Tick", "Clear" })
            Assert(Find("EnvironmentSync", reset).Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld &&
                i.Operand is FieldReference f && f.Name == "_rateRealStamp" && i.Previous.OpCode == OpCodes.Ldc_R4),
                "a new leader must not report a rate measured since the game started");
        foreach (string member in new[] { "BoatSync.RestoreClientBoat", "BoatSync.TryGetSimulatedBodyPose" })
            Assert(Find(member.Split('.')[0], member.Split('.')[1]).Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "PhysicalVelocity"),
                member + " would release a hull at four times its speed");

        var npcRelease = Find("NpcBoatSync", "ReleaseSlavedBoat");
        Assert(new[] { "Velocity", "MotionRate" }.All(name => npcRelease.Body.Instructions.Any(i =>
            i.Operand is FieldReference f && f.Name == name)), "NPC promotion must use the rate of the latest received velocity");

        // With these flags the game freezes other players' boats and lets its own WakeUp take the clock.
        Assert(!Type("SleepPhysics").Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Any(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference f && f.DeclaringType.Name == "GameState"),
            "sleep physics must not set native sleep flags");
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
