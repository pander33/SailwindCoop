using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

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
            var push = _type.GetMethod("Push", Methods);
            _vec = push.GetParameters()[1].ParameterType; _rot=push.GetParameters()[2].ParameterType;
        }
        internal void Push(long tick,float x,float y,float rate) => _type.GetMethod("Push",Methods).Invoke(_stream,
            new object[]{tick,Activator.CreateInstance(_vec),Activator.CreateInstance(_rot,new object[]{0f,0f,0f,1f}),
                Activator.CreateInstance(_vec,new object[]{x,y,0f}),rate});
        internal void Clear() => _type.GetMethod("Clear",Methods).Invoke(_stream,null);
        internal void Expect(double tick,float x,float y,float rate)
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
        foreach (var rates in new[]{new[]{4f,1f},new[]{1f,4f},new[]{1f,1f},new[]{4f,4f}})
        {
            stream.Clear(); float a=rates[0], b=rates[1];
            stream.Push(1000,2*a,0,a); stream.Push(1050,2*b,0,b);
            stream.Expect(900,2,0,a); stream.Expect(1000,2,0,a); stream.Expect(1025,2,0,(a+b)*.5f);
            stream.Expect(1050,2,0,b); stream.Expect(1600,2,0,b);
            // After a real change in direction and speed, dividing interpolated wire vectors
            // by an averaged rate would NOT equal these physical endpoint velocities.
            stream.Clear(); stream.Push(1000,2*a,0,a); stream.Push(1050,0,6*b,b);
            stream.Expect(1025,1,3,(a+b)*.5f);
        }
    });

    private static void TestVesselSleepRateOrder() => WithRuntimeAssembly(asm => {
        var stream=new VesselRateFixture(asm);
        stream.Expect(1,0,0,1); stream.Push(100,8,0,4); stream.Push(200,2,0,1);
        stream.Push(50,99,99,1); stream.Expect(50,2,0,4); // before buffer: ignore
        stream.Push(100,12,0,1); stream.Expect(100,3,0,4); // duplicate cannot change existing units
        stream.Push(150,0,8,1); stream.Expect(150,2.5f,0,2.5f); // ambiguous late transition: keep bounded physics
        stream.Push(150,500,500,1); stream.Expect(150,2.5f,0,2.5f); // duplicate cannot overwrite unknown units
        stream.Push(220,0,0,1); stream.Expect(1000,0,0,1);
        stream.Clear(); stream.Expect(1000,0,0,1);
        for(int i=1;i<=39;i++) stream.Push(i,2*i,0,1);
        stream.Expect(1,16,0,1); stream.Expect(8,16,0,1); stream.Expect(39,78,0,1); // same 32-slot cap
        stream.Clear(); stream.Push(100,2,0,float.NaN); stream.Expect(100,2,0,1);
        stream.Clear(); stream.Push(100,8,0,4); stream.Push(200,8,0,4);
        stream.Push(150,0,8,1); stream.Expect(150,0,2,4); // late but both neighbors prove the same basis
    });

    private static void VerifyVesselRateWiring()
    {
        using var plugin=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition M(string t,string m) => plugin.MainModule.Types.Single(type=>type.Name==t).Methods.Single(method=>method.Name==m);
        bool Calls(MethodDefinition m,string t,string n) => m.Body.Instructions.Any(i=>i.Operand is MethodReference r && r.DeclaringType.Name==t && r.Name==n);
        bool Uses(MethodDefinition m,string n)=>m.Body.Instructions.Any(i=>i.Operand is FieldReference f && f.Name==n);
        foreach(var route in new[]{new[]{"BoatSync","OnBoatState","Place"},new[]{"NpcBoatSync","OnNpcBoatState","ApplyRemote"}})
        {
            var receive=M(route[0],route[1]); var render=M(route[0],route[2]);
            Assert(Calls(receive,"VesselPoseStream","Push") && Calls(receive,"EnvironmentSync","get_LeaderPhysicsRate") &&
                Calls(render,"VesselPoseStream","SampleAt") && Uses(render,"PhysicalVelocity") && !Uses(render,"StreamRate"),
                route[0]+" must render wire motion but retain the matching physical sample");
        }
        Assert(Calls(M("VesselPoseStream","Push"),"NetTransform","Push") &&
            Calls(M("VesselPoseStream","SampleAt"),"NetTransform","SampleAt") &&
            Calls(M("VesselPoseStream","SampleAt"),"VesselPoseStream","SamplePhysics"),
            "draw the original timed wire pose and velocity: only the stored transfer units change");
        foreach(var n in new[]{"TryGetSimulatedBodyPose","RestoreClientBoat"})
            Assert(Uses(M("BoatSync",n),"PhysicalVelocity"),"player boat "+n+" must use native body units");
        Assert(Uses(M("NpcBoatSync","ReleaseSlavedBoat"),"PhysicalVelocity"),"NPC promotion must bypass wire velocity");
    }
}
