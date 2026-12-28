using System;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Sync;

partial class Program
{
    private static void RunLeaderContinuityClientTests()
    {
        Test("Client CoopSessionContext keeps active leases across equal-epoch member and entering-boat assigns",
            TestClientEqualEpochLeases);
        Test("Client BubblesDedicatedModule.HasAddedMember detects only newly added remote peers",
            TestClientHasAddedMember);
        Test("Client NativeLampSocketProjection accepts same-cut entering and departing boat baselines",
            TestClientSameCutLampBaselines);
        Test("Client NativeFittingProjection accepts same-cut entering and departing boat baselines",
            TestClientSameCutFittingBaselines);
    }

    private static void TestClientEqualEpochLeases() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags anyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type ctxType = asm.GetType("SailwindCoop.Sync.CoopSessionContext", true);
        Type leaseType = asm.GetType("SailwindCoop.Sync.LocalScopedVesselLease", true);
        object ctx = Activator.CreateInstance(ctxType);
        MethodInfo apply = ctxType.GetMethod("ApplyBubbleAssign", anyInstance);
        MethodInfo configure = ctxType.GetMethod("ConfigureScopedLeases", anyInstance);
        MethodInfo record = ctxType.GetMethod("RecordActivatedScopedLease", anyInstance);
        MethodInfo simulates = ctxType.GetMethod("SimulatesBoat", anyInstance);
        MethodInfo pending = ctxType.GetMethod("IsScopedLeasePending", anyInstance);

        bool Apply(uint bubble, uint epoch, uint leader, ushort[] sim) =>
            (bool)apply.Invoke(ctx, new object[] { bubble, epoch, leader, 2u, sim, Array.Empty<ushort>(), true });
        bool Sim(ushort boat) => (bool)simulates.Invoke(ctx, new object[] { boat });
        bool Pend(ushort boat) => (bool)pending.Invoke(ctx, new object[] { boat });
        object MakeLease(Guid vessel, ushort boat, uint bubble, uint epoch, uint transfer) =>
            Activator.CreateInstance(leaseType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                new object[] { vessel, boat, 1u, bubble, epoch, transfer, 100L }, null);

        Assert(Apply(7u, 3u, 2u, new ushort[] { 10 }), "initial assignment accepted");
        configure.Invoke(ctx, new object[] { true, Array.Empty<ushort>() });
        Assert(Pend(10) && !Sim(10), "scoped lease starts pending before activation");
        record.Invoke(ctx, new object[] { MakeLease(Guid.NewGuid(), 10, 7u, 3u, 55u) });
        Assert(Sim(10) && !Pend(10), "activated scoped lease simulates boat 10");

        // Equal-epoch member join/leave: boat 10 stays active with no re-freeze.
        Assert(Apply(7u, 3u, 2u, new ushort[] { 10 }), "equal-epoch roster update accepted");
        configure.Invoke(ctx, new object[] { true, Array.Empty<ushort>() });
        Assert(Sim(10) && !Pend(10), "equal-epoch member update preserves boat 10's active lease");

        // Equal-epoch entering boat 11: boat 10 stays active, only boat 11 is pending handover.
        Assert(Apply(7u, 3u, 2u, new ushort[] { 10, 11 }), "equal-epoch entering boat accepted");
        configure.Invoke(ctx, new object[] { true, new ushort[] { 11 } });
        Assert(Sim(10) && !Pend(10) && !Sim(11) && Pend(11),
            "entering boat 11 is pending while boat 10 keeps simulating");

        // Boat 11 activates, then leaves on the same epoch.
        record.Invoke(ctx, new object[] { MakeLease(Guid.NewGuid(), 11, 7u, 3u, 56u) });
        Assert(Sim(10) && Sim(11), "both boats simulate after boat 11 activates");
        Assert(Apply(7u, 3u, 2u, new ushort[] { 10 }), "equal-epoch boat departure accepted");
        Assert(Sim(10) && !Sim(11), "boat 10 stays active after boat 11 leaves");

        // Boat 11 returns on the same epoch: its previous lease was forgotten when it left.
        Assert(Apply(7u, 3u, 2u, new ushort[] { 10, 11 }), "equal-epoch boat return accepted");
        Assert(Sim(10) && !Sim(11) && Pend(11), "returning boat 11 needs a fresh lease while boat 10 stays active");

        // Real authority epoch bump clears all active leases.
        Assert(Apply(7u, 4u, 2u, new ushort[] { 10, 11 }), "new authority epoch accepted");
        Assert(!Sim(10) && Pend(10) && !Sim(11) && Pend(11), "new authority epoch invalidates all prior leases");
    });

    private static void TestClientHasAddedMember() => WithRuntimeAssembly(asm =>
    {
        Type modType = asm.GetType("SailwindCoop.Runtime.BubblesDedicatedModule", true);
        MethodInfo hasAdded = modType.GetMethod("HasAddedMember", BindingFlags.Static | BindingFlags.NonPublic);
        Assert(hasAdded != null, "BubblesDedicatedModule.HasAddedMember missing");

        bool Added(uint[] prev, uint[] next, uint local = 2u) =>
            (bool)hasAdded.Invoke(null, new object[] { prev, next, local });

        Assert(!Added(new[] { 2u }, new[] { 2u }), "unchanged solo roster has no added member");
        Assert(!Added(new[] { 2u, 3u }, new[] { 2u }), "departing member is not an added member");
        Assert(!Added(Array.Empty<uint>(), new[] { 2u }), "only local netId is not an added remote member");
        Assert(Added(new[] { 2u }, new[] { 2u, 3u }), "newly joined follower is detected as added member");
        Assert(Added(new[] { 2u, 3u }, new[] { 2u, 3u, 4u }), "third member is detected as added member");
        Assert(!Added(new[] { 2u, 3u }, new[] { 3u, 2u }), "reordered identical roster has no added member");
    });

    private static void TestClientSameCutLampBaselines() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags anyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags anyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type projType = asm.GetType("SailwindCoop.Sync.NativeLampSocketProjection", true);
        Type joinType = asm.GetType("SailwindCoop.Net.ScopedJoinKey", true);
        Type bindType = asm.GetType("SailwindCoop.Net.NativeLampSocketBinding", true);
        Type dispType = asm.GetType("SailwindCoop.Net.NativeSocketDisposition", true);
        Type wireType = asm.GetType("SailwindCoop.Net.NativeLampSocketWire", true);
        object proj = Activator.CreateInstance(projType);
        MethodInfo reset = projType.GetMethod("Reset", anyInstance);
        MethodInfo receive = projType.GetMethod("Receive", anyInstance);
        PropertyInfo ready = projType.GetProperty("IsReady", anyInstance);
        PropertyInfo count = projType.GetProperty("KnownCount", anyInstance);
        MethodInfo deliver = wireType.GetMethod("Deliver", anyStatic);

        object join = Activator.CreateInstance(joinType, anyInstance, null,
            new object[] { Guid.NewGuid(), 10u, 1u, 1UL, 100L, 5UL, 1u }, null);
        object attached = Enum.Parse(dispType, "Attached");
        const uint bubble = 7u, epoch = 3u;
        const ulong cut = 42UL;
        reset.Invoke(proj, new object[] { join, bubble, epoch });

        var v1 = Guid.NewGuid();
        var v2 = Guid.NewGuid();
        object row1 = Activator.CreateInstance(bindType, anyInstance, null,
            new object[] { attached, v1, (ushort)10, 1u, 1001u, 110, 1000u, 79, 2u, 2u, 0u }, null);
        object row2 = Activator.CreateInstance(bindType, anyInstance, null,
            new object[] { attached, v2, (ushort)11, 1u, 2001u, 110, 2000u, 79, 2u, 2u, 0u }, null);

        Tuple<string, uint[]> Deliver(params object[] rows)
        {
            Array typed = Array.CreateInstance(bindType, rows.Length);
            for (int i = 0; i < rows.Length; i++) typed.SetValue(rows[i], i);
            object env = deliver.Invoke(null, new object[] { true, join, bubble, epoch, cut, (ushort)0, (ushort)1, typed });
            object[] args = new object[] { env, true, null };
            object result = receive.Invoke(proj, args);
            return Tuple.Create(result.ToString(), (uint[])args[2]);
        }

        var first = Deliver(row1);
        Assert(first.Item1 == "Staged" && (bool)ready.GetValue(proj) && (int)count.GetValue(proj) == 1,
            "initial lamp baseline stages cleanly");

        // Entering boat at the exact same (bubble, epoch, cut) adds row2 without rejecting.
        var entered = Deliver(row1, row2);
        Assert(entered.Item1 == "Staged" && (bool)ready.GetValue(proj) && (int)count.GetValue(proj) == 2,
            "entering boat baseline at same epoch and cut stages both lamps");

        // Departing boat at the exact same (bubble, epoch, cut) evicts row2 cleanly.
        var departed = Deliver(row1);
        Assert(departed.Item1 == "Staged" && (bool)ready.GetValue(proj) && (int)count.GetValue(proj) == 1 &&
            departed.Item2.SequenceEqual(new[] { 2001u }),
            "departing boat baseline at same epoch and cut evicts only the departed boat's lamp");
    });

    private static void TestClientSameCutFittingBaselines() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags anyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags anyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fitProjType = asm.GetType("SailwindCoop.WorldServer.NativeFittingProjection", true);
        Type seedType = asm.GetType("SailwindCoop.WorldServer.NativeFittingSeed", true);
        Type kindType = asm.GetType("SailwindCoop.WorldServer.NativeFittingKind", true);
        Type fixtureWireType = asm.GetType("SailwindCoop.WorldServer.NativeFixtureWire", true);
        Type poseType = asm.GetType("SailwindCoop.WorldServer.NativeWallHullPose", true);
        Type joinType = asm.GetType("SailwindCoop.Net.ScopedJoinKey", true);
        Type bindType = asm.GetType("SailwindCoop.Net.NativeLampSocketBinding", true);
        Type dispType = asm.GetType("SailwindCoop.Net.NativeSocketDisposition", true);

        object fit = Activator.CreateInstance(fitProjType);
        MethodInfo reset = fitProjType.GetMethod("Reset", anyInstance);
        MethodInfo stage = fitProjType.GetMethod("Stage", anyInstance);
        MethodInfo commit = fitProjType.GetMethod("Commit", anyInstance);
        MethodInfo guards = fitProjType.GetMethod("Guards", anyInstance);
        PropertyInfo ready = fitProjType.GetProperty("IsReady", anyInstance);
        MethodInfo deliverSeeds = fixtureWireType.GetMethod("Deliver", anyStatic);

        object join = Activator.CreateInstance(joinType, anyInstance, null,
            new object[] { Guid.NewGuid(), 10u, 1u, 1UL, 100L, 5UL, 1u }, null);
        object deckHookKind = Enum.Parse(kindType, "DeckHook");
        object occupantKind = Enum.Parse(kindType, "Occupant");
        object attached = Enum.Parse(dispType, "Attached");
        ConstructorInfo poseCtor = poseType.GetConstructors(anyInstance).Single(c => c.GetParameters().Length == 2);
        ParameterInfo[] poseParams = poseCtor.GetParameters();
        object zeroVec = Activator.CreateInstance(poseParams[0].ParameterType, 0f, 0f, 0f);
        object identQuat = Activator.CreateInstance(poseParams[1].ParameterType, 0f, 0f, 0f, 1f);
        object pose = poseCtor.Invoke(new[] { zeroVec, identQuat });
        const uint bubble = 7u, epoch = 3u;
        const ulong cut = 42UL;
        reset.Invoke(fit, new object[] { join, bubble, epoch });

        var v1 = Guid.NewGuid();
        var v2 = Guid.NewGuid();
        object MakeSeed(object kind, Guid v, ushort boat, uint item, int prefab, uint rev, uint life, uint parent, bool nailed) =>
            Activator.CreateInstance(seedType, anyInstance, null,
                new object[] { kind, v, boat, 1u, 10, item, prefab, rev, life, parent, 0u, nailed, 1f, 1f, new float[5], pose }, null);
        object MakeBind(Guid v, ushort boat, uint item, uint hook) =>
            Activator.CreateInstance(bindType, anyInstance, null,
                new object[] { attached, v, boat, 1u, item, 110, hook, 79, 2u, 2u, 0u }, null);

        object hook1 = MakeSeed(deckHookKind, v1, 10, 1000u, 79, 1u, 1u, 0u, true);
        object lamp1 = MakeSeed(occupantKind, v1, 10, 1001u, 110, 2u, 2u, 1000u, false);
        object bind1 = MakeBind(v1, 10, 1001u, 1000u);

        object hook2 = MakeSeed(deckHookKind, v2, 11, 2000u, 79, 1u, 1u, 0u, true);
        object lamp2 = MakeSeed(occupantKind, v2, 11, 2001u, 110, 2u, 2u, 2000u, false);
        object bind2 = MakeBind(v2, 11, 2001u, 2000u);

        bool ApplyCut(object[] seeds, object[] binds)
        {
            Array typedSeeds = Array.CreateInstance(seedType, seeds.Length);
            for (int i = 0; i < seeds.Length; i++) typedSeeds.SetValue(seeds[i], i);
            object packet = deliverSeeds.Invoke(null, new object[] { true, join, bubble, epoch, cut, (ushort)0, (ushort)1, typedSeeds });
            if (!(bool)stage.Invoke(fit, new object[] { packet, true })) return false;
            Array typedBinds = Array.CreateInstance(bindType, binds.Length);
            for (int i = 0; i < binds.Length; i++) typedBinds.SetValue(binds[i], i);
            return (bool)commit.Invoke(fit, new object[] { cut, typedBinds });
        }

        Assert(ApplyCut(new[] { hook1, lamp1 }, new[] { bind1 }) && (bool)ready.GetValue(fit) &&
            (bool)guards.Invoke(fit, new object[] { 1001u }) && !(bool)guards.Invoke(fit, new object[] { 2001u }),
            "initial fitting baseline commits cleanly");

        Assert(ApplyCut(new[] { hook1, lamp1, hook2, lamp2 }, new[] { bind1, bind2 }) && (bool)ready.GetValue(fit) &&
            (bool)guards.Invoke(fit, new object[] { 1001u }) && (bool)guards.Invoke(fit, new object[] { 2001u }),
            "entering boat fitting baseline at same epoch and cut commits both vessels");

        Assert(ApplyCut(new[] { hook1, lamp1 }, new[] { bind1 }) && (bool)ready.GetValue(fit) &&
            (bool)guards.Invoke(fit, new object[] { 1001u }) && !(bool)guards.Invoke(fit, new object[] { 2001u }),
            "departing boat fitting baseline at same epoch and cut evicts the departed vessel");
    });
}
