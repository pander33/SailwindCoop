using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyShipyardHandoverRows()
    {
        var type = Assembly.LoadFrom(ItemReliabilityTests.PluginPath()).GetType("SailwindCoop.Sync.BoatCloneRigBuilder", true);
        var method = type.GetMethod("CompleteRows", BindingFlags.Static | BindingFlags.NonPublic);
        Assert(method != null, "missing complete native rig check");
        bool Run(int[] counts, int[] mast, Func<int,int,bool> matches) =>
            (bool)method.Invoke(null, new object[] { counts, mast.Length, new Func<int,int>(i => mast[i]), matches });
        int[] rows = {74, 2, 74};
        var real = new int[128]; real[74] = 2; real[2] = 1;
        string order = "";
        Assert(Run(real, rows, (i,j) => {order += i + ":" + j + ";"; return true;}), "exact mixed rows must match");
        Assert(order == "0:0;1:0;2:1;", "wrong per-mast ordinal");
        real[74]--; Assert(!Run(real, rows, (i,j) => true), "missing optional-mast sail accepted");
        real[74]++; real[9]++; Assert(!Run(real, rows, (i,j) => true), "unexpected stock sail accepted");
        real[9]--; Assert(!Run(real, rows, (i,j) => i != 2), "wrong prefab or selected mast accepted");
        Assert(!Run(new int[48], rows, (i,j) => true), "truncated mast table accepted");
        Assert(Run(new int[128], new int[0], (i,j) => false), "bare rig rejected");
        Assert(!Run(real, new int[0], (i,j) => true), "nonempty hull mistaken for bare rig");
    }

    private static void VerifyShipyardManifestOrder()
    {
        var type = Assembly.LoadFrom(ItemReliabilityTests.PluginPath())
            .GetType("SailwindCoop.Sync.VesselManifestOrder");
        Assert(type != null, "missing same-vessel generation policy");
        var past = type.GetMethod("IsPast", BindingFlags.Static | BindingFlags.NonPublic);
        var lease = type.GetMethod("ExactLease", BindingFlags.Static | BindingFlags.NonPublic);
        bool Past(Guid id, uint incoming, Guid known, uint observed) =>
            (bool)past.Invoke(null, new object[] { id, incoming, known, observed });
        bool Ready(Guid id, uint generation, Guid grantedId, uint granted) =>
            (bool)lease.Invoke(null, new object[] { id, generation, grantedId, granted });
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        Assert(Past(a, 1, a, 2), "G2→G1 manifest can regress this vessel");
        Assert(!Past(a, 2, a, 2) && !Past(a, 3, a, 2), "current/future manifest blocked");
        Assert(!Past(b, 1, a, 2), "a new vessel reusing the slot incorrectly rejected");
        Assert(Past(a, uint.MaxValue, a, 1) && !Past(a, 1, a, uint.MaxValue), "generation wrap not respected");
        Assert(!Ready(a, 1, a, 2) && !Ready(a, 2, a, 1), "different scoped generation accepted");
        Assert(!Ready(a, 2, b, 2) && Ready(a, 2, a, 2), "lease identity not fenced");
        using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Method(string t,string m) => dll.MainModule.GetType("SailwindCoop.Sync." + t).Methods.Single(x=>x.Name == m);
        int Call(MethodDefinition m,string name) => m.Body.Instructions.ToList().FindIndex(x=>x.Operand is MethodReference r && r.Name==name);
        var prewarm = Method("BubbleClientController", "RegisterPrewarmVessels");
        Assert(Call(prewarm,"IsStaleLiveManifest") >= 0 &&
               Call(prewarm,"IsStaleLiveManifest") < Call(prewarm,"set_Item"), "stale prewarm replaces the manifest before filtering");
        Assert(Call(Method("BubbleClientController","IsStaleLiveManifest"),"HasNewerProjectedGeneration") >= 0,
            "stale prewarm replaces cache even if the existing physical clone is already newer");
        var ensure = Method("DynamicBoatCloneManager","EnsureVesselFromManifest");
        Assert(Call(ensure,"IsStaleRigManifest") >= 0 && Call(ensure,"IsStaleRigManifest") < Call(ensure,"EnsureClone"),
            "stale projection can rebuild before the stale check");
        Assert(Call(Method("DynamicBoatCloneManager","RigReadyForAuthority"),"IsStaleRigManifest") >= 0, "stale authority proof can overwrite generation");
        Assert(Call(Method("DynamicBoatCloneManager","ApplyManifestToVanillaVesselIfLoaded"),"IsStaleRigManifest") >= 0,
            "stale prewarm can rebuild a vanilla vessel fitted by Shipyard Expansion");
        Assert(Call(Method("BubbleClientController","RegisterLiveIdentity"),"Set") >= 0,
            "registering a genuinely different vessel did not rebase its routing generation");
        var wake=Method("BubbleClientController","ProcessPendingColdWakeups");
        Assert(Call(wake,"ExactLease") >= 0 && Call(wake,"ExactLease") < Call(wake,"EnsureVesselFromManifest"),
            "cold wakeup stages a body before checking the exact active lease");
    }

    private static void VerifyShipyardHandoverFences()
    {
        using var a = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Method(string t,string m) => a.MainModule.GetType("SailwindCoop.Sync." + t).Methods.Single(x=>x.Name == m);
        int Call(MethodDefinition m,string name) => m.Body.Instructions.ToList().FindIndex(x=>x.Operand is MethodReference r && r.Name==name);
        var builder=Method("BoatCloneRigBuilder", "ApplyRigFromConfig");
        Assert(Call(builder,"Preflight")>=0 && Call(builder,"Preflight")<Call(builder,"DestroySailAndSatellites"), "old sails removed before preflight");
        Assert(Call(builder,"MatchesNativeRig")>Call(builder,"LoadSail"), "no exact native result after load");
        var gate=Method("DynamicBoatCloneManager", "RigReadyForAuthority");
        Assert(Call(gate,"MatchesShipyardRig")>=0,"handover uses only a generation marker");
        Assert(Method("DynamicBoatCloneManager","AdvanceAppliedGeneration").Body.Instructions.Any(i =>
            i.Operand is FieldReference f && f.Name == "AppliedGeneration"),
            "a pose-only generation advanced an unverified bootstrap or failed rig");
        foreach(var m in new[]{"TickInWorld","TryActivateScopedLease","QueueSnapshot"})
            Assert(Call(Method("VesselHandoverClient",m),"RigReadyForHandover")>=0, m+" lacks exact rig fence");
        Assert(Call(Method("BubbleClientController","ProcessPendingColdWakeups"),"RigReadyForAuthority")>=0,"cold wake bypasses rig fence");
    }
}