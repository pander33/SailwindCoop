using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static int passed, failed;
    private static void Test(string name, Action test)
    {
        try { test(); Console.WriteLine("PASS " + name); passed++; }
        catch (Exception e) { Console.WriteLine("FAIL " + name + ": " + e.Message); failed++; }
    }
    private static void Assert(bool value) { if (!value) throw new Exception("Assertion failed"); }
    private static int Main(string[] args)
    {
        Guid run = Guid.NewGuid(), target = Guid.NewGuid();
        var scope = new AdminObservationScope(run, 10, 11, 12, 13, 14, 1);
        Test("observer requires fresh exact scope and grant", () => {
            var s = new AdminObservationState();
            Assert(!s.TryStart(AdminObservationMode.Free, default, scope, false));
            Assert(!s.TryStart(AdminObservationMode.Free, default, default, true));
            Assert(s.TryStart(AdminObservationMode.Free, default, scope, true));
            Assert(s.IsActive && s.RemainsValid(scope, true, true));
            Assert(!s.RemainsValid(new AdminObservationScope(run, 20, 11, 12, 13, 14, 1), true, true));
            Assert(!s.RemainsValid(new AdminObservationScope(run, 10, 11, 12, 13, 15, 1), true, true));
            Assert(!s.RemainsValid(new AdminObservationScope(run,10,11,12,13,14,2), true, true));
            Assert(!s.RemainsValid(scope, false, true));
            Assert(!s.RemainsValid(scope, true, false));
            s.Stop(); s.Stop(); Assert(!s.IsActive);
        });
        Test("observer accepts initial zero pose epoch but leaves on the first relocation", () => {
            var s = new AdminObservationState();
            // Live Unity 1.0.7 initial SpawnGrant uses epoch zero until a relocation.
            var initial = new AdminObservationScope(run, 10, 11, 0, 13, 14, 1);
            Assert(initial.IsValid);
            Assert(!s.TryStart(AdminObservationMode.Free, default, initial, false));
            Assert(s.TryStart(AdminObservationMode.Free, default, initial, true));
            Assert(s.RemainsValid(initial, true, true));
            Assert(!s.RemainsValid(new AdminObservationScope(run, 10, 11, 1, 13, 14, 1), true, true));
            Assert(!s.RemainsValid(new AdminObservationScope(run, 10, 11, 0, 13, 15, 1), true, true));
            Assert(!s.RemainsValid(new AdminObservationScope(run, 10, 11, 0, 13, 14, 2), true, true));
            Assert(!s.RemainsValid(new AdminObservationScope(Guid.NewGuid(), 10, 11, 0, 13, 14, 1), true, true));
            Assert(!s.RemainsValid(initial, false, true));
            Assert(!s.RemainsValid(initial, true, false));
            s.Stop();
            Assert(!s.TryStart(AdminObservationMode.Free, default, new AdminObservationScope(run, 0, 11, 0, 13, 14, 1), true));
            Assert(!s.TryStart(AdminObservationMode.Free, default, new AdminObservationScope(run, 10, 0, 0, 13, 14, 1), true));
            Assert(!s.TryStart(AdminObservationMode.Free, default, new AdminObservationScope(run, 10, 11, 0, 0, 14, 1), true));
            Assert(!s.TryStart(AdminObservationMode.Free, default, new AdminObservationScope(run, 10, 11, 0, 13, 0, 1), true));
            Assert(!s.TryStart(AdminObservationMode.Free, default, new AdminObservationScope(run, 10, 11, 0, 13, 14, 0), true));
            Assert(!s.TryStart(AdminObservationMode.Free, default, new AdminObservationScope(Guid.Empty, 10, 11, 0, 13, 14, 1), true));
        });
        Test("target identity excludes ambiguous reused net or hull ids", () => {
            var s = new AdminObservationState();
            var t = AdminObservationTarget.Player(target, 5);
            Assert(s.TryStart(AdminObservationMode.Follow, t, scope, true));
            Assert(!s.TryStart(AdminObservationMode.Orbit, AdminObservationTarget.Player(Guid.NewGuid(), 5), scope, true));
            Assert(t.Matches(AdminObservationTarget.Player(target, 5)));
            Assert(!t.Matches(AdminObservationTarget.Player(Guid.NewGuid(), 5)));
            Assert(!AdminObservationTarget.Vessel(target, 42, 3).Matches(AdminObservationTarget.Vessel(target, 42, 4)));
            Assert(!AdminObservationTarget.Vessel(target, 42, 3).Matches(AdminObservationTarget.Vessel(Guid.NewGuid(), 42, 3)));
            s.Stop(); Assert(!s.TryStart(AdminObservationMode.Follow, default, scope, true));
        });
        Test("free camera wheel speed multiplier scales smoothly between 1x and 100x", () => {
            float m = AdminObservationBounds.MinSpeedMultiplier;
            Assert(m == 1f && AdminObservationBounds.FormatSpeedMultiplier(m) == "1x");
            Assert(AdminObservationBounds.StepSpeedMultiplier(m, -1f) == 1f);
            Assert(AdminObservationBounds.StepSpeedMultiplier(m, 0f) == 1f);
            Assert(AdminObservationBounds.StepSpeedMultiplier(m, float.NaN) == 1f);
            Assert(AdminObservationBounds.StepSpeedMultiplier(float.NaN, 0f) == 1f);
            float recovered = AdminObservationBounds.StepSpeedMultiplier(float.NaN, 1f);
            Assert(recovered > 1.2f && recovered < 1.3f);
            for (int i = 0; i < 10; i++) m = AdminObservationBounds.StepSpeedMultiplier(m, 1f);
            Assert(Math.Abs(m - 10f) < 0.01f && AdminObservationBounds.FormatSpeedMultiplier(m) == "10x");
            for (int i = 0; i < 10; i++) m = AdminObservationBounds.StepSpeedMultiplier(m, 1f);
            Assert(m == 100f && AdminObservationBounds.FormatSpeedMultiplier(m) == "100x");
            Assert(AdminObservationBounds.StepSpeedMultiplier(m, 1f) == 100f);
            Assert(AdminObservationBounds.StepSpeedMultiplier(1f, 10000f) == 100f);
            Assert(AdminObservationBounds.StepSpeedMultiplier(100f, -10000f) == 1f);
            for (int i = 0; i < 20; i++) m = AdminObservationBounds.StepSpeedMultiplier(m, -1f);
            Assert(m == 1f && AdminObservationBounds.FormatSpeedMultiplier(m) == "1x");
            // Tiny smooth-scroll increments away from bounds must not be swallowed
            Assert(AdminObservationBounds.StepSpeedMultiplier(1f, 0.0001f) > 1f);
            Assert(AdminObservationBounds.StepSpeedMultiplier(100f, -0.0001f) < 100f);
            Assert(Math.Abs(AdminObservationBounds.ComputeFreeMoveSpeed(15f, 1f, false) - 15f) < 1e-4f);
            Assert(Math.Abs(AdminObservationBounds.ComputeFreeMoveSpeed(15f, 100f, false) - 1500f) < 1e-2f);
            Assert(Math.Abs(AdminObservationBounds.ComputeFreeMoveSpeed(15f, 100f, true) - 3000f) < 1e-2f);
            Assert(AdminObservationBounds.ComputeFreeMoveSpeed(float.NaN, 10f, false) == 0f);
        });
        Test("free camera bounds finite and clamp to radius", () => {
            Assert(AdminObservationBounds.TryClamp(0,0,0, 1000,0,0, 300, out float x, out float y, out float z));
            Assert(x == 300 && y == 0 && z == 0);
            Assert(!AdminObservationBounds.TryClamp(0,0,0, float.NaN,0,0, 300, out x,out y,out z));
            Assert(!AdminObservationBounds.TryClamp(0,0,0, 1,2,3,float.PositiveInfinity,out x,out y,out z));
            Assert(AdminObservationBounds.TryClamp(100,50,-100, 110,55,-110,300,out x,out y,out z));
            Assert(x==110 && y==55 && z==-110);
        });
        Test("return input fence drains held keys only in the same gameplay context", () => {
            var fence = new AdminObservationReleaseFence();
            fence.Begin(true,true); Assert(fence.Blocking);
            fence.Tick(true,true); Assert(fence.Blocking);
            fence.Tick(true,false); Assert(!fence.Blocking);
            fence.Tick(true,true); Assert(!fence.Blocking);
            fence.Begin(true,true); fence.Tick(false,true); Assert(!fence.Blocking);
            fence.Begin(false,true); Assert(!fence.Blocking);
        });
        Test("lost read receipt releases retry only after deadline", () => {
            var pending=new AdminObservationReadFence(); var first=Guid.NewGuid();var second=Guid.NewGuid();
            pending.Begin(first,100); Assert(pending.Id==first && !pending.Expire(111.9));
            Assert(pending.Expire(112)&&pending.Id==Guid.Empty);
            pending.Begin(second,113); Assert(pending.Id==second&&!pending.Expire(114));
            pending.Clear(); Assert(pending.Id==Guid.Empty&&!pending.Expire(200));
        });
        Test("native first-person camera cannot start from a detached render origin", () => {
            Assert(AdminObservationBounds.IsWithin(100,2,-200,100,3,-200,AdminObservationBounds.FirstPersonRadius));
            Assert(!AdminObservationBounds.IsWithin(100,2,-200,109,3,-200,AdminObservationBounds.FirstPersonRadius));
            Assert(AdminObservationBounds.IsWithin(100,2,-200,109,3,-200,AdminObservationBounds.Radius));
            Assert(!AdminObservationBounds.IsWithin(0,0,0,0,float.NaN,0,AdminObservationBounds.FirstPersonRadius));
        });
        Test("map request typed page bound and exact envelope", () => {
            var req = new AdminObservationQuery { Kind=AdminObservationKind.Vessel, Page=2 };
            byte[] data = AdminObservationWire.EncodeQuery(req);
            Assert(AdminObservationWire.TryReadQuery(data,out var copy) && copy.Kind==req.Kind && copy.Page==2);
            Assert(!AdminObservationWire.TryReadQuery(new byte[]{1,0,0,0,0,0,0},out _));
            Assert(!AdminObservationWire.TryReadQuery(Array.Empty<byte>(),out _));
        });
        Test("inspect target roundtrip identity and reject truncated/trailing data", () => {
            var entry = new AdminObservationEntry { Kind=AdminObservationKind.Vessel, Id=target, BoatIndex=42, Generation=3 };
            var data=AdminObservationWire.EncodeTarget(entry);
            Assert(AdminObservationWire.TryReadTarget(data,out var copy) && copy.Id==target && copy.Generation==3);
            for(int i=0;i<data.Length;i++){var part=new byte[i]; Array.Copy(data,part,i); Assert(!AdminObservationWire.TryReadTarget(part,out _));}
            var extra=new byte[data.Length+1]; Array.Copy(data,extra,data.Length); Assert(!AdminObservationWire.TryReadTarget(extra,out _));
        });
        Test("map response roundtrip, reject truncation trailing bytes and nonfinite", () => {
            var entry = new AdminObservationEntry { Kind=AdminObservationKind.Vessel, Source=AdminObservationSource.Horizon, Id=target, BoatIndex=42, Generation=3, BubbleId=8, Epoch=2, Name="Dhow", X=123,Y=5,Z=-456 };
            var snapshot = new AdminObservationMap { StampMs=100, More=true, Entries=new[]{entry} };
            byte[] encoded = AdminObservationWire.EncodeMap(snapshot);
            Assert(AdminObservationWire.TryReadMap(encoded,out var decoded));
            Assert(decoded.StampMs==100 && decoded.More && decoded.Entries.Length==1 && decoded.Entries[0].BoatIndex==42 && decoded.Entries[0].Id==target && decoded.Entries[0].X==123);
            for(int i=0;i<encoded.Length;i++){var part=new byte[i]; Array.Copy(encoded,part,i); Assert(!AdminObservationWire.TryReadMap(part,out _));}
            var extra=new byte[encoded.Length+1]; Array.Copy(encoded,extra,encoded.Length); Assert(!AdminObservationWire.TryReadMap(extra,out _));
            entry.X=float.NaN; bool rejected=false; try{AdminObservationWire.EncodeMap(snapshot);}catch(ArgumentException){rejected=true;} Assert(rejected);
        });
        Test("map page names and entry bounds", () => {
            var name=AdminObservationWire.BoundName(new string('\u00e9',100)+"\nprivate");
            Assert(System.Text.Encoding.UTF8.GetByteCount(name)<=AdminObservationWire.MaxNameBytes&&!name.Contains("\n"));
            var map=new AdminObservationMap { StampMs=1, Entries=new AdminObservationEntry[AdminObservationWire.MaxEntries+1] };
            bool rejected=false;try{AdminObservationWire.EncodeMap(map);}catch(ArgumentException){rejected=true;}Assert(rejected);
        });
        if(args.Length==2){
            Test("native 1.0.7 hook signatures and controller field",()=>TestNativeSignatures(args[0]));
            Test("compiled observer isolated from gameplay authority and voice/pose source",()=>TestPluginBoundaries(args[1]));
            Test("editor projects and attests the same saveable body frame",()=>TestEditorDeckFrame(args[1]));
        }
        Console.WriteLine("Passed: " + passed + ", Failed: " + failed); return failed==0 ? 0 : 1;
    }
}
