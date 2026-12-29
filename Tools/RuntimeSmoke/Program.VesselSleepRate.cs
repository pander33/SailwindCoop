using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    // Use the built mod, its actual Unity Vector3 math and sorted buffer; no native scene or Rigidbody.
    private sealed class VesselRateFixture
    {
        private const BindingFlags Methods = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly Type _type, _vec, _rot;
        private readonly object _stream;
        internal VesselRateFixture(Assembly asm)
        {
            _type = asm.GetType("SailwindCoop.Sync.VesselPoseStream");
            Assert(_type != null, "handoff still pairs a buffered velocity with the newest packet's rate");
            _stream = Activator.CreateInstance(_type,true);
            var pose = _type.GetField("_pose",Methods).GetValue(_stream);
            pose.GetType().GetField("ToWorldPos").SetValue(pose,null);
            pose.GetType().GetField("ToWorldRot").SetValue(pose,null);
            var push = _type.GetMethod("Push", Methods);
            _vec = push.GetParameters()[1].ParameterType; _rot=push.GetParameters()[2].ParameterType;
        }
        internal void Push(long tick,float x,float y,float rate) => _type.GetMethod("Push",Methods).Invoke(_stream,
            new object[]{tick,Activator.CreateInstance(_vec),Activator.CreateInstance(_rot,new object[]{0f,0f,0f,1f}),
                Activator.CreateInstance(_vec,new object[]{x,y,0f}),rate});
        internal void Clear() => _type.GetMethod("Clear",Methods).Invoke(_stream,null);
        internal bool PausedAt(double renderedTick, float positionX, out float physicalX, bool turned = false)
        {
            var method = _type.GetMethod("TryGetPausedPhysicsAtPose", Methods);
            Assert(method != null, "paused handoff must be able to consume the latest coherent stamped stop pose");
            object[] args = { renderedTick, Activator.CreateInstance(_vec, positionX, 0f, 0f),
                turned ? Activator.CreateInstance(_rot, 0f, 0.7071068f, 0f, 0.7071068f) :
                    Activator.CreateInstance(_rot, 0f, 0f, 0f, 1f), Activator.CreateInstance(_vec) };
            bool found = (bool)method.Invoke(_stream, args);
            physicalX = (float)_vec.GetField("x").GetValue(args[3]);
            return found;
        }
        internal float AngularScale(double from, double to, float renderedRate, float localRate)
        {
            return (float)_type.GetMethod("AngularHandoffScale", Methods)
                .Invoke(_stream, new object[]{from,to,renderedRate,localRate});
        }

        internal void ExpectPresentation(long tick,float wall)
        {
            // NetTransform.SampleAt calls Unity-native quaternion interpolation on CLR.
            // Inspect the actual buffered vector consumed by that method instead.
            const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var pose = _type.GetField("_pose",Methods).GetValue(_stream);
            var buffer = pose.GetType().GetField("_buf",members).GetValue(pose);
            var t = buffer.GetType();
            int count = (int)t.GetProperty("Count",members).GetValue(buffer);
            for (int i=0;i<count;i++)
            {
                var sample=t.GetProperty("Item",members).GetValue(buffer,new object[]{i});
                var st=sample.GetType();
                if ((long)st.GetField("Tick",members).GetValue(sample)!=tick) continue;
                float got=(float)_vec.GetField("x").GetValue(st.GetField("RealVel",members).GetValue(sample));
                Assert(Math.Abs(got-wall)<.0001f,"wall velocity="+got+" expected "+wall);
                return;
            }
            Assert(false,"pose missing at "+tick);
        }        internal void Expect(double tick,float x,float y,float rate)
        {
            var args = new object[]{tick,null,0f};
            _type.GetMethod("SamplePhysics",Methods).Invoke(_stream,args);
            float gotX=(float)_vec.GetField("x").GetValue(args[1]), gotY=(float)_vec.GetField("y").GetValue(args[1]), gotRate=(float)args[2];
            Assert(Math.Abs(gotX-x)<.0001f && Math.Abs(gotY-y)<.0001f && Math.Abs(gotRate-rate)<.0001f,
                "tick="+tick+" physical=("+gotX+","+gotY+") rate="+gotRate+" expected ("+x+","+y+")@"+rate);
        }
    }

    private static void TestVesselSleepRateSamples() => WithRuntimeAssembly(asm => {
        var stream=new VesselRateFixture(asm);
        foreach (var rates in new[]{new[]{4f,1f},new[]{1f,4f},new[]{1f,1f},new[]{4f,4f},new[]{16f,8f},new[]{8f,16f},new[]{0.5f,0f},new[]{0f,1f}})
        {
            stream.Clear(); float a=rates[0], b=rates[1];
            stream.Push(1000,2,0,a); stream.Push(1050,2,0,b);
            stream.Expect(900,2,0,a); stream.Expect(1000,2,0,a); stream.Expect(1025,2,0,(a+b)*.5f);
            stream.Expect(1050,2,0,b); stream.Expect(1600,2,0,b);
            stream.ExpectPresentation(1000,2*a); stream.ExpectPresentation(1050,2*b);
            // After a real change in direction and speed, dividing interpolated wire vectors
            // by an averaged rate would NOT equal these physical endpoint velocities.
            stream.Clear(); stream.Push(1000,2,0,a); stream.Push(1050,0,6,b);
            stream.Expect(1025,1,3,(a+b)*.5f);
        }
    });

    private static void TestVesselSleepRateOrder() => WithRuntimeAssembly(asm => {
        var stream=new VesselRateFixture(asm);
        stream.Expect(1,0,0,1); stream.Push(100,2,0,4); stream.Push(200,2,0,1);
        stream.Push(50,99,99,1); stream.Expect(50,2,0,4); // before buffer: ignore
        stream.Push(100,3,0,1); stream.Expect(100,3,0,1); // replace the complete stamp
        stream.Push(150,0,8,0.5f); stream.Expect(150,0,8,0.5f); // exact late sample despite transition
        stream.Push(150,0,8,0.5f); stream.Expect(150,0,8,0.5f); // identical duplicate
        stream.Push(220,0,0,1); stream.Expect(1000,0,0,1);
        stream.Clear(); stream.Expect(1000,0,0,1);
        for(int i=1;i<=39;i++) stream.Push(i,2*i,0,1);
        stream.Expect(1,16,0,1); stream.Expect(8,16,0,1); stream.Expect(39,78,0,1);
        stream.Clear(); stream.Push(100,2,0,float.NaN); stream.Expect(100,2,0,1);
        stream.Clear(); stream.Push(100,2,0,4); stream.Push(200,2,0,4);
        stream.Push(150,2,8,0f); stream.Expect(150,2,8,0f); // paused state preserves native velocity
        stream.ExpectPresentation(150,0f);
    });

    private static void VerifyPausedPlayerNativeHandoff()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string name, string method) => plugin.MainModule.Types
                .Single(t => t.Name == name).Methods.Single(m => m.Name == method);
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == name);
            foreach (string method in new[] { "ApplyRemote", "AfterPhysicsStep" })
            {
                var pause = Find("BoatSync", method);
                Assert(!pause.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f &&
                    (f.Name == "PhysicalVelocity" || f.Name == "PhysicalAngularVelocity")),
                    method + " stops presentation, not the native velocity retained for release");
                Assert(Calls(pause, "SetMotion"), "pause still applies zero presentation motion to the body");
            }
            var resolve = Find("BoatSync", "AdoptPausedNativeMotion");
            Assert(Calls(resolve, "HoldsScopedNearBoat") && Calls(resolve, "IsHeldBy") && Calls(resolve, "TryGetPausedPhysicsAtPose"),
                "pending scoped grants must remain pinned; only a coherent paused sample may be adopted");
            Assert(Calls(Find("BoatSync", "RestoreClientBoat"), "AdoptPausedNativeMotion") &&
                Calls(Find("BoatSync", "TryGetSimulatedBodyPose"), "AdoptPausedNativeMotion"),
                "ordinary release and handoff capture must both use the same physical stop evidence");
            Assert(Find("BoatSync", "PromoteToDynamicLeader").Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld &&
                i.Operand is FieldReference f && f.Name == "OwnsBody" && i.Previous.OpCode == OpCodes.Ldc_I4_0),
                "canonical promotion takes the exact body without a preliminary native release");
            var scrape = Find("SleepPatches", "PostScrape");
            var nativeFollower = Find("BoatSync", "TryGetRenderedPhysicalVelocity");
            Assert(Calls(scrape, "TryGetRenderedPhysicalVelocity") &&
                nativeFollower.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "PhysicalVelocity") &&
                nativeFollower.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "Velocity") &&
                Calls(nativeFollower, "IsHeldBy"), "managed follower grounding compares the same rendered native sample, not the independent clock");
        }
        WithRuntimeAssembly(asm => {
            var stream = new VesselRateFixture(asm);
            stream.Push(100, 2, 0, 4f);
            stream.Push(200, 3, 0, 0f);
            Assert(stream.PausedAt(150, 0f, out float native) && native == 3f,
                "newest paused baseline can supply native velocity before playback if pose agrees");
            Assert(!stream.PausedAt(150, 1f, out _), "cannot pair a stop velocity with a mismatched physical pose");
            Assert(!stream.PausedAt(150, 0f, out _, turned: true), "mismatched hull rotation cannot borrow a stopped pose's velocity");
            Assert(!stream.PausedAt(201, 0f, out _), "cannot adopt a pause packet older than the rendered pose");
            stream.Push(180, 99, 0, 0f);
            Assert(stream.PausedAt(150, 0f, out native) && native == 3f, "late stop must not replace the newest sample");
            stream.Push(220, 4, 0, 1f);
            Assert(!stream.PausedAt(200, 0f, out _), "newest resumed sample supersedes the earlier pause evidence");
            stream.Clear();
            Assert(!stream.PausedAt(0, 0f, out _), "reset cannot carry an old stop across a grant");
        });
    }

    private static void TestVesselAngularSleepRate() => WithRuntimeAssembly(asm => {
        var stream = new VesselRateFixture(asm);
        foreach (var rates in new[]{new[]{4f,1f},new[]{1f,4f},new[]{4f,8f},new[]{8f,12f},new[]{12f,16f},new[]{16f,1f}})
        {
            float a=rates[0], b=rates[1];
            stream.Clear(); stream.Push(950,0,0,a); stream.Push(1000,0,0,a);
            stream.Push(1050,0,0,b); stream.Push(1100,0,0,b);
            Assert(stream.AngularScale(1000,1050,b,1)==0 && stream.AngularScale(990,1060,b,1)==0,
                "a two-frame turn with an unknown clock boundary must not be handed to native physics");
            Assert(stream.AngularScale(950,1000,a,1)==1/a && stream.AngularScale(1050,1100,b,2)==2/b,
                "ordinary turns in a uniform interval retain physical units independently of follower timeScale");
            Assert(stream.AngularScale(1100,1150,b,1)==1/b && stream.AngularScale(900,990,a,1)==0 &&
                stream.AngularScale(1100,1090,b,1)==0, "bounded extrapolation, missing history or backwards render clock");
            stream.Clear(); stream.Push(1000,0,0,a); stream.Push(1050,0,0,b);
            Assert(stream.AngularScale(1060,1070,b,1)==0, "extrapolating the last mixed pair is not a trusted turn");
        }
        // Steady 16x cruise with minor measurement jitter (within 2%) must preserve angular handoff and late packets.
        stream.Clear();
        stream.Push(1000, 32f, 0f, 15.998f);
        stream.Push(1050, 32f, 0f, 15.912f);
        stream.Push(1100, 32f, 0f, 16.000f);
        Assert(Math.Abs(stream.AngularScale(1000, 1050, 16f, 1f) - 1f / 16f) < 0.0001f,
            "minor 16x measurement jitter must not zero AngularHandoffScale");
        stream.Push(1025, 32f, 0f, 16f);
        stream.Expect(1025, 32f, 0f, 16f);
    });

    private static void VerifyVesselRateWiring()
    {
        using var plugin=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition M(string t,string m) => plugin.MainModule.Types.Single(type=>type.Name==t).Methods.Single(method=>method.Name==m);
        bool Calls(MethodDefinition m,string t,string n) => m.Body.Instructions.Any(i=>i.Operand is MethodReference r && r.DeclaringType.Name==t && r.Name==n);
        bool Uses(MethodDefinition m,string n)=>m.Body.Instructions.Any(i=>i.Operand is FieldReference f && f.Name==n);
        var receive=M("BoatSync","OnBoatState"); var render=M("BoatSync","Place");
        Assert(Calls(receive,"VesselPoseStream","Push") && Uses(receive,"MotionRate") && !Calls(receive,"EnvironmentSync","get_LeaderPhysicsRate") &&
            Calls(render,"VesselPoseStream","SampleAt") && Uses(render,"PhysicalVelocity") && !Uses(render,"StreamRate"),
            "player hull must render wire motion but retain the matching physical sample");
        // NPCs now promote from the newest authoritative packet, not delayed playback.
        var npcReceive=M("NpcBoatSync","OnNpcBoatState"); var npcRender=M("NpcBoatSync","ApplyRemote");
        Assert(!Calls(npcReceive,"EnvironmentSync","get_LeaderPhysicsRate") && Uses(npcReceive,"Velocity") &&
            Uses(npcReceive,"MotionRate") && !Uses(npcRender,"MotionRate") && !Uses(npcRender,"Velocity") &&
            !Calls(npcRender,"EnvironmentSync","get_LeaderPhysicsRate"),
            "NPC promotion must retain velocity and rate from the same authoritative packet across pause and playback");
        Assert(Calls(M("VesselPoseStream","Push"),"NetTransform","Push") &&
            Calls(M("VesselPoseStream","SampleAt"),"NetTransform","SampleAt") &&
            Calls(M("VesselPoseStream","SampleAt"),"VesselPoseStream","SamplePhysics"),
            "draw the original timed wire pose and velocity: only the stored transfer units change");
        foreach(var n in new[]{"TryGetSimulatedBodyPose","RestoreClientBoat"})
            Assert(Uses(M("BoatSync",n),"PhysicalVelocity") && Uses(M("BoatSync",n),"PhysicalAngularVelocity"),
                "player boat "+n+" must use native body units for both linear and angular motion");
        Assert(Calls(M("BoatSync","Place"),"VesselPoseStream","AngularHandoffScale"),"angular handoff must cover both render frames");
        Assert(Uses(M("NpcBoatSync","ReleaseSlavedBoat"),"Velocity") && !Uses(M("NpcBoatSync","ReleaseSlavedBoat"),"MotionRate"),"NPC promotion must normalize its authoritative packet velocity");
    }
    private static void TestVesselSafetySeams()
    {
        var storm = new SailwindCoop.Sync.SleepStormHysteresis();
        Assert(storm.Update(1f, 40f, 0f, 999999f, 0f) &&
               storm.Update(2f, 28f, 0f, 999999f, 0f), "begin a calm hold after storm");
        storm.InterruptCalm();
        Assert(storm.Update(20f, 28f, 0f, 999999f, 0f) &&
               storm.Update(26.1f, 28f, 0f, 999999f, 0f),
            "unknown or unobserved wave readings cannot count as calm elapsed");
        // Resume at the ordinary 250ms telemetry cadence. A single sparse sample above is not a
        // continuous calm interval, while a full six observed seconds must release the storm latch.
        for (int i = 1; i < 24; i++)
            Assert(storm.Update(26.1f + i * 0.25f, 28f, 0f, 999999f, 0f), "storm remains held until observed calm is complete");
        Assert(!storm.Update(32.2f, 28f, 0f, 999999f, 0f), "fresh continuous calm must release storm hysteresis");
        var ctx = new SailwindCoop.Sync.CoopSessionContext();
        ctx.ApplyBubbleAssign(1, 1, 2, 2, new ushort[] { 10, 11 }, Array.Empty<ushort>(), true);
        ctx.ConfigureScopedLeases(true, null);
        ctx.RecordActivatedScopedLease(new SailwindCoop.Sync.LocalScopedVesselLease(Guid.NewGuid(), 10, 1, 1, 1, 1));
        Assert(ctx.HasPendingScopedVessel() && !ctx.SimulatesBoat(11), "assigned unresolved hull must remain visible to safety before body creation");
        ctx.RecordActivatedScopedLease(new SailwindCoop.Sync.LocalScopedVesselLease(Guid.NewGuid(), 11, 1, 1, 1, 2));
        Assert(!ctx.HasPendingScopedVessel() && ctx.SimulatesBoat(11), "fully granted roster must no longer cap");
        ctx.ApplyBubbleAssign(1, 2, 3, 2, Array.Empty<ushort>(), new ushort[] { 11 }, true);
        Assert(!ctx.HasPendingScopedVessel(), "follower does not author local hazard eligibility");
        Assert(SailwindCoop.Net.WorldClockRates.CaptureMotionRate(16f, 0.1f, 0.0125f) == 8f &&
            SailwindCoop.Net.WorldClockRates.CaptureMotionRate(1f, 0.005f, 0.01f) == 0.5f &&
            SailwindCoop.Net.WorldClockRates.CaptureMotionRate(0f, 0f, 1f) == 0f &&
            SailwindCoop.Net.WorldClockRates.CaptureMotionRate(16f, 0.24f, 0.01f) == 16f,
            "motion basis must be the sender's actual scale, bounded by nominal and allow pause/stall");

        Assert(SailwindCoop.Net.WorldClockRates.CalendarPlaybackRate(16f, 4.99f, 5f) == 16f &&
            SailwindCoop.Net.WorldClockRates.CalendarPlaybackRate(16f, 5f, 5f) == 1f &&
            SailwindCoop.Net.WorldClockRates.CalendarPlaybackRate(144f, 7f, 5f) == 1f &&
            SailwindCoop.Net.WorldClockRates.CalendarPlaybackRate(0f, 1f, 5f) == 0f,
            "expired calendar must run normally even on a 1x follower; valid pause remains paused");
        foreach(float engine in new[]{.5f, 1f, 2f, 16f})
        {
            float basis=SailwindCoop.Net.WorldClockRates.PositiveEngineScale(engine,1f);
            float sun=SailwindCoop.Sync.SleepPhysicsPolicy.SunRate(1f,basis);
            Assert(Math.Abs(basis*sun - 1f/125f)<1e-6f,
                "calendar after restoring external engine "+engine+" must advance at shared 1x");
        }
        Assert(SailwindCoop.Net.WorldClockRates.PositiveEngineScale(0f,2f)==2f &&
            SailwindCoop.Net.WorldClockRates.PositiveEngineScale(0f,0f)==1f, "pause has a positive division basis");
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition M(string t,string m) => plugin.MainModule.Types.Single(type=>type.Name==t).Methods.Single(method=>method.Name==m);
        bool Calls(MethodDefinition m,string t,string n) => m.Body.Instructions.Any(i=>i.Operand is MethodReference r && r.DeclaringType.Name==t && r.Name==n);
        bool Uses(MethodDefinition m,string n)=>m.Body.Instructions.Any(i=>i.Operand is FieldReference f && f.Name==n);
        Assert(Calls(M("BoatSync","HasAnyUnsettledSimulatedBoat"), "CoopSessionContext", "HasPendingScopedVessel"),
            "hazard readiness must include pending roster before looking at instantiated hulls");
        var sample = M("SleepHazardMonitor","Sample");
        Assert(Calls(sample,"NpcBoatLocator","TryNetworkBoats") && Calls(sample,"Rigidbody","get_detectCollisions") &&
            Uses(sample,"_lastValidCap") && Uses(sample,"_sampleFaulted"),
            "native NPC obstacles and previous successful cap must reach actual hazard path");
        // Native 1.0.7 treats zero slots as a legitimate fleet and assumes a non-null
        // serialized array for both loading and saving. An unavailable registry is not empty.
        using (var game=AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        {
            var save=game.MainModule.Types.Single(t=>t.Name=="SaveLoadManager");
            var fleet=save.Fields.Single(f=>f.Name=="npcBoats");
            Assert(fleet.FieldType is ArrayType array && array.ElementType.Name=="NPCBoatController" &&
                fleet.CustomAttributes.Any(a=>a.AttributeType.Name=="SerializeField"),
                "native NPC catalogue must retain its scene-serialized array, including zero slots");
            var methods=save.Methods.Concat(save.NestedTypes.SelectMany(t=>t.Methods)).Where(m=>m.HasBody);
            bool ReadsFleetLength(MethodDefinition m)=>m.Body.Instructions.Any(i=>i.Operand is FieldReference f &&
                f.Name=="npcBoats" && i.Next.OpCode==OpCodes.Ldlen);
            Assert(methods.Any(m=>m.Name=="LoadGame" && ReadsFleetLength(m)) &&
                methods.Any(m=>m.DeclaringType.Name.Contains("DoSaveGame") && ReadsFleetLength(m)),
                "native load/save both expect a known array; zero-length is distinct from null");
        }
        var registryLookup=sample.Body.Instructions.Single(i=>i.Operand is MethodReference r &&
            r.DeclaringType.Name=="NpcBoatLocator" && r.Name=="TryNetworkBoats");
        var availabilityBranch=registryLookup.Next;
        Assert((availabilityBranch.OpCode==OpCodes.Brtrue || availabilityBranch.OpCode==OpCodes.Brtrue_S) &&
            availabilityBranch.Operand is Instruction knownRegistry &&
            sample.Body.Instructions.SkipWhile(i=>i!=availabilityBranch.Next).TakeWhile(i=>i!=knownRegistry).Any(i=>i.OpCode==OpCodes.Throw),
            "unavailable NPC registry must take the conservative sample-fault path; true/empty proceeds normally");
        Assert(sample.Body.ExceptionHandlers.Count >= 2 && Uses(M("SleepHazardMonitor","get_ProximityCapRate"),"_sampleFaulted"),
            "grounding alarm fault must not overwrite a successful sample; hazard failure stops acceleration");
        WithRuntimeAssembly(asm => {
            var monitorType=asm.GetType("SailwindCoop.Sync.SleepHazardMonitor");
            const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var monitor = Activator.CreateInstance(monitorType,true);
            monitorType.GetField("_lastValidCap",members).SetValue(monitor,(byte)2);
            monitorType.GetField("_hasPreviousProximityCap",members).SetValue(monitor,true);
            monitorType.GetField("_lastSampleUnscaledTime",members).SetValue(monitor,99f);
            monitorType.GetField("_lastAttemptUnscaledTime",members).SetValue(monitor,100f);
            var cap=monitorType.GetProperty("ProximityCapRate",members);
            Assert((byte)cap.GetValue(monitor)==2, "last valid cap remains 2");
            monitorType.GetField("_sampleFaulted",members).SetValue(monitor,true);
            var poll = monitorType.GetMethod("NeedsFreshSample",members);
            var activePoll = monitorType.GetMethod("ShouldSampleWhenActive",members);
            Assert((byte)cap.GetValue(monitor)==1 &&
                                !(bool)poll.Invoke(monitor,new object[]{100.01f}) &&
                !(bool)activePoll.Invoke(monitor,new object[]{100.01f}) &&
                (bool)poll.Invoke(monitor,new object[]{100.25f}) &&
                (bool)activePoll.Invoke(monitor,new object[]{100.25f}),
                "unknown geometry must lower the cap immediately while retrying at most every 250ms");
            monitorType.GetField("_sampleFaulted",members).SetValue(monitor,false);
            Assert((byte)cap.GetValue(monitor)==2 &&
                (bool)activePoll.Invoke(monitor,new object[]{100.01f}),
                "fault must not corrupt last valid hysteresis; valid active samples remain per-frame");
        });
        Assert(Calls(M("EnvironmentSync","Tick"), "EnvironmentSync", "ApplySunRate") &&
            Uses(M("EnvironmentSync","ApplySunRate"), "_staleClockRateApplied"),
            "both leader and follower need safe calendar expiry independent of physical-rate transition");
        Assert(Calls(M("SleepPhysics","get_CalendarEngineScale"),"WorldClockRates","PositiveEngineScale") &&
            Calls(M("EnvironmentSync","ApplySunRate"),"SleepPhysics","get_CalendarEngineScale") &&
            Calls(M("SleepPhysics","get_SimulatedUnscaledDelta"),"SleepPhysics","get_CalendarEngineScale") &&
            Calls(M("NeedsFrameRatePatches","FoodDebtStep"),"SleepPhysics","get_CalendarEngineScale"),
            "calendar divisor, personal needs numerator and food debt step must share the same engine rate");
    }
}
