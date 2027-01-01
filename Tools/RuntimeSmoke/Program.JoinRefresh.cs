using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void RunJoinRefreshClientTests()
    {
        Test("HostThisGame T22: reliable water, controls and large cabin baselines survive bulk lag", TestRefreshDispatcher);
        Test("HostThisGame T22: reconnect retires old grant after removal or 500m move", TestRefreshReconnect);
        Test("HostThisGame T22: only temporary berth conflicts are reversible", () => WithRuntimeAssembly(asm =>
        {
            var manager = asm.GetType("SailwindCoop.Sync.DynamicBoatCloneManager", true);
            const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var near = manager.GetMethod("SameStarterBerth", f);
            Assert(near != null && (bool)near.Invoke(null, new object[] { 4f, 4f }) &&
                   !(bool)near.Invoke(null, new object[] { 8.1f, 0f }), "neighboring berths must remain visible");
            var temporary = manager.GetField("_conflictHiddenStarters", f);
            Assert(temporary != null, "temporary pier conflicts must not share storage lifetime");
        }));
        Test("HostThisGame T22: JoinRefreshPlan classifies added, changed, moved, removed and equal boats", TestJoinRefreshPlan);
        Test("HostThisGame T22: JoinRefresh wait is renewed once and never twice", TestJoinRefreshWaitRenewedOnce);
        Test("HostThisGame T22: JoinRefresh applies in exact order across all lane permutations without dropping messages", TestJoinRefreshAllLaneOrders);
        Test("HostThisGame T22: JoinRefresh fails closed on damaged snapshot or grant without complete snapshot", TestJoinRefreshDamagedAndMissingSnapshot);
        Test("HostThisGame T22: JoinRefresh fails closed on mismatched or malformed LiveGranted", TestJoinRefreshMismatchedLiveGrant);
        Test("HostThisGame T22: JoinRefresh preserves post-grant leases, paid offers, handover snapshots and deck charts when lanes overtake", TestJoinRefreshPostGrantLaneOvertaking);
        Test("Public scroll receipt survives post-grant bulk lag and in-place reconnect", TestScrollPresentationPostGrant);
        Test("HostThisGame T22: ClientBootstrapSynthesizer refresh chunk assembly, corruption rejection, single-refresh guard and pier fallback", TestClientBootstrapSynthesizerRefreshAndFallback);
        Test("HostThisGame T22: DedicatedClientSession wires JoinRefresh, in-place reconcile and missing-boat recovery", VerifyJoinRefreshClientWiring);
    }

    private static JoinRefreshBoatState MakeBoat(ushort idx, Guid id, float posX = 0f, uint gen = 1u) => new JoinRefreshBoatState
    {
        BoatIndex = idx,
        VesselId = id,
        PrefabIndex = 10,
        Generation = gen,
        OwnerCrewId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        PartLayout = new[] { 0, 1 },
        HullColors = new[] { 2, 3 },
        HasCustomRig = true,
        Sails = new[] { new JoinRefreshSailState(5, 0, 2f, -45f, 45f, 1f, 0, 1f, 1f) },
        ModRig = "",
        HullDamage = 0.1f,
        WaterLevel = 0.05f,
        Oakum = 0.9f,
        AnchorSet = true,
        AnchorHeld = false,
        AnchorLength = 12f,
        RopeLengths = new[] { 0.5f, 0.25f },
        RudderInput = 0.1f,
        WheelLocked = false,
        Moorings = new[] { new JoinRefreshMooringState(0, false, 1, 0, 2, 5f, true, 1f, 2f, 3f) },
        CustomName = "Wave",
        PurchasePriceGold = 1000,
        PosX = posX, PosY = 0f, PosZ = 10f,
        RotX = 0f, RotY = 0f, RotZ = 0f, RotW = 1f,
    };

    private static void TestJoinRefreshPlan()
    {
        var idEqual = Guid.NewGuid();
        var idMoved = Guid.NewGuid();
        var idChanged = Guid.NewGuid();
        var idRemoved = Guid.NewGuid();
        var idAdded = Guid.NewGuid();

        var before = new[]
        {
            MakeBoat(10, idEqual, posX: 1f),
            MakeBoat(40, idMoved, posX: 2f),
            MakeBoat(1000, idChanged, posX: 3f, gen: 1u),
            MakeBoat(1010, idRemoved, posX: 4f),
        };
        var afterMoved = MakeBoat(40, idMoved, posX: 125f);
        afterMoved.RotY = 0.5f;
        var afterChanged = MakeBoat(1000, idChanged, posX: 3f, gen: 2u);
        var after = new[]
        {
            MakeBoat(10, idEqual, posX: 1f),
            afterMoved,
            afterChanged,
            MakeBoat(1020, idAdded, posX: 5f),
        };

        var plan = JoinRefreshPlan.Build(before, after);
        Assert(plan.Added.SequenceEqual(new ushort[] { 1020 }), "added mismatch");
        Assert(plan.Removed.SequenceEqual(new ushort[] { 1010 }), "removed mismatch");
        Assert(plan.Changed.SequenceEqual(new ushort[] { 1000 }), "changed mismatch");
        Assert(plan.Moved.SequenceEqual(new ushort[] { 40 }), "moved mismatch");
        Assert(plan.Equal.SequenceEqual(new ushort[] { 10 }), "equal mismatch");

        // Verify individual structural/state mutations classify as Changed (never Moved or Equal)
        var mutations = new Action<JoinRefreshBoatState>[]
        {
            b => b.VesselId = Guid.NewGuid(),
            b => b.PrefabIndex = 40,
            b => b.Generation = 9,
            b => b.OwnerCrewId = Guid.NewGuid(),
            b => b.HasCustomRig = false,
            b => b.PartLayout = new[] { 0, 2 },
            b => b.HullColors = new[] { 2, 4 },
            b => b.Sails = new[] { new JoinRefreshSailState(6, 0, 2f, -45f, 45f, 1f, 0, 1f, 1f) },
            b => b.ModRig = "rig-v2",
            b => b.HullDamage = 0.5f,
            b => b.WaterLevel = 0.4f,
            b => b.Oakum = 0.2f,
            b => b.AnchorSet = false,
            b => b.AnchorLength = 20f,
            b => b.RopeLengths = new[] { 0.9f, 0.25f },
            b => b.RudderInput = -0.3f,
            b => b.WheelLocked = true,
            b => b.Moorings = Array.Empty<JoinRefreshMooringState>(),
            b => b.NeedsInitialDockMooring = true,
            b => b.CustomName = "Renamed",
            b => b.StarterSetPending = true,
        };
        for (int i = 0; i < mutations.Length; i++)
        {
            var id = Guid.NewGuid();
            var b0 = MakeBoat(10, id);
            var b1 = MakeBoat(10, id);
            mutations[i](b1);
            var p = JoinRefreshPlan.Build(new[] { b0 }, new[] { b1 });
            Assert(p.Changed.SequenceEqual(new ushort[] { 10 }) && p.Moved.Count == 0 && p.Equal.Count == 0,
                "mutation #" + i + " must classify boat as Changed");
        }
    }

    private static void TestJoinRefreshWaitRenewedOnce()
    {
        double clock = 100.0;
        var join = new DedicatedJoinAttempt(() => clock);
        long ticket = join.Begin();
        Assert(join.TryRequestScene() && join.SceneLoaded(ticket) && join.TryApplyCatchUp(ticket, null, null) &&
               join.RequestLiveGrant(ticket), "enter AwaitingLiveGrant");

        clock = 120.0;
        Assert(join.RenewLiveGrantWait(ticket), "first renewal on JoinRefresh must succeed");
        clock = 149.9;
        Assert(join.DeadlineFailure() == null, "renewed 30s wait must still be open at +29.9s");
        Assert(!join.RenewLiveGrantWait(ticket), "second renewal must be refused");
        clock = 150.0;
        Assert(join.DeadlineFailure() != null, "refused second renewal must not extend deadline past 150s");

        // Fresh ticket resets renewal budget
        Assert(join.End(ticket, DedicatedJoinOutcome.TimedOut, "timeout").HasValue, "end old ticket");
        long ticket2 = join.Begin();
        Assert(join.TryRequestScene() && join.SceneLoaded(ticket2) && join.TryApplyCatchUp(ticket2, null, null) &&
               join.RequestLiveGrant(ticket2) && !join.RenewLiveGrantWait(ticket) && join.RenewLiveGrantWait(ticket2),
            "new ticket has its own single renewal");
    }

    private static void TestJoinRefreshAllLaneOrders()
    {
        const uint sub = 7;
        // All 6 permutations of the 3 reliable channels (0=Interactive, 1=Market, 2=Bulk)
        int[][] perms =
        {
            new[] { 0, 1, 2 },
            new[] { 0, 2, 1 },
            new[] { 1, 0, 2 },
            new[] { 1, 2, 0 },
            new[] { 2, 0, 1 },
            new[] { 2, 1, 0 },
        };

        foreach (var order in perms)
        {
            double clock = 0;
            var attempt = new DedicatedJoinAttempt(() => clock);
            long ticket = attempt.Begin();
            Assert(attempt.TryRequestScene() && attempt.SceneLoaded(ticket) &&
                   attempt.TryApplyCatchUp(ticket, null, null) && attempt.RequestLiveGrant(ticket), "setup attempt");

            var gate = new ScopedJoinRefreshGate<string>();
            gate.ArmInitial(sub, 1, 2, 3, new[] { "pre-existing-after-f1" });
            int renewals = 0;
            bool appliedRefresh = false;

            foreach (int ch in order)
            {
                if (ch == 0)
                {
                    Assert(gate.BufferMessage(0, "ch0-pre"), "buffer ch0 pre");
                    Assert(gate.OnRefreshFence(sub, 4, 5, 6, () => { renewals++; return attempt.RenewLiveGrantWait(ticket); }, out _),
                        "accept refresh fence");
                    Assert(gate.BufferMessage(0, "ch0-between-refresh-and-barrier"), "buffer ch0 pre2");
                    Assert(gate.OnBarrier(0, sub, 0, 4, out _), "ch0 barrier");
                    Assert(gate.OnLiveGrant(sub, 4, 5, 6, out bool normal, out bool ready, out _) && !normal, "live grant");
                    if (ready) appliedRefresh = true;
                    Assert(gate.BufferMessage(0, "ch0-post"), "buffer ch0 post");
                }
                else if (ch == 1)
                {
                    Assert(gate.BufferMessage(1, "ch1-pre"), "buffer ch1 pre");
                    Assert(gate.OnBarrier(1, sub, 1, 5, out _), "ch1 barrier");
                    if (gate.IsReadyToApplyRefresh) appliedRefresh = true;
                    Assert(gate.BufferMessage(1, "ch1-post"), "buffer ch1 post");
                }
                else
                {
                    Assert(gate.BufferMessage(2, "ch2-pre"), "buffer ch2 pre");
                    Assert(gate.OnSnapshotBegin(out _), "snap begin");
                    Assert(gate.OnSnapshotComplete(out _), "snap complete");
                    Assert(gate.OnBarrier(2, sub, 2, 6, out _), "ch2 barrier");
                    if (gate.IsReadyToApplyRefresh) appliedRefresh = true;
                    Assert(gate.BufferMessage(2, "ch2-post"), "buffer ch2 post");
                }
            }

            Assert(renewals == 1 && appliedRefresh && gate.IsReadyToApplyRefresh,
                "refresh must become ready once all 3 lanes + snapshot + grant arrive for order " + string.Join(",", order));
            // Verify zero dropped messages and exact partition between before-barriers and after-barriers
            Assert(gate.BeforeBarriers.Contains("pre-existing-after-f1") &&
                   gate.BeforeBarriers.Contains("ch0-pre") &&
                   gate.BeforeBarriers.Contains("ch0-between-refresh-and-barrier") &&
                   gate.BeforeBarriers.Contains("ch1-pre") &&
                   gate.BeforeBarriers.Contains("ch2-pre") &&
                   gate.BeforeBarriers.Count == 5,
                "all pre-barrier messages must be preserved in BeforeBarriers");
            Assert(gate.AfterBarriers.Contains("ch0-post") &&
                   gate.AfterBarriers.Contains("ch1-post") &&
                   gate.AfterBarriers.Contains("ch2-post") &&
                   gate.AfterBarriers.Count == 3,
                "all post-barrier messages must be preserved in AfterBarriers");
        }
    }

    private static void TestJoinRefreshDamagedAndMissingSnapshot()
    {
        const uint sub = 9;
        // 1. Grant + all barriers, but Ch 2 barrier arrives WITHOUT a complete snapshot -> immediate failure
        var missing = new ScopedJoinRefreshGate<string>();
        missing.ArmInitial(sub, 1, 2, 3, Array.Empty<string>());
        Assert(missing.OnRefreshFence(sub, 4, 5, 6, () => true, out _), "refresh fence");
        Assert(missing.OnBarrier(0, sub, 0, 4, out _), "ch0 barrier");
        Assert(missing.OnLiveGrant(sub, 4, 5, 6, out _, out bool ready, out _) && !ready, "grant waits for snapshot");
        Assert(missing.OnBarrier(1, sub, 1, 5, out _), "ch1 barrier");
        Assert(!missing.OnBarrier(2, sub, 2, 6, out string err) && !string.IsNullOrEmpty(err) &&
               missing.Failed && !missing.IsReadyToApplyRefresh,
            "bulk barrier without complete snapshot must fail closed");

        // 2. Damaged chunk/snapshot -> fails immediately and never becomes ready even when grant & barriers arrive
        var damaged = new ScopedJoinRefreshGate<string>();
        damaged.ArmInitial(sub, 1, 2, 3, Array.Empty<string>());
        Assert(damaged.OnRefreshFence(sub, 4, 5, 6, () => true, out _), "refresh fence");
        Assert(damaged.OnSnapshotBegin(out _), "snap begin");
        damaged.OnSnapshotFailed("Invalid world bootstrap chunk.");
        Assert(damaged.Failed && !damaged.IsReadyToApplyRefresh, "damaged snapshot must mark gate failed");

        // 3. Grant with partial snapshot (no End, no bulk barrier) -> stays not ready
        var partial = new ScopedJoinRefreshGate<string>();
        partial.ArmInitial(sub, 1, 2, 3, Array.Empty<string>());
        Assert(partial.OnRefreshFence(sub, 4, 5, 6, () => true, out _), "refresh fence");
        Assert(partial.OnSnapshotBegin(out _), "snap begin");
        Assert(partial.OnBarrier(0, sub, 0, 4, out _), "ch0 barrier");
        Assert(partial.OnBarrier(1, sub, 1, 5, out _), "ch1 barrier");
        Assert(partial.OnLiveGrant(sub, 4, 5, 6, out bool normal, out bool readyPartial, out _) && !normal && !readyPartial &&
               !partial.IsReadyToApplyRefresh, "grant without complete snapshot must never apply");

        // 4. Conflicting second JoinRefresh cannot renew wait or replace fence
        var dup = new ScopedJoinRefreshGate<string>();
        dup.ArmInitial(sub, 1, 2, 3, Array.Empty<string>());
        int count = 0;
        Assert(dup.OnRefreshFence(sub, 4, 5, 6, () => { count++; return true; }, out _), "first refresh");
        Assert(!dup.OnRefreshFence(sub, 7, 8, 9, () => { count++; return true; }, out _) && count == 1,
            "second different refresh must fail without renewing wait");
    }

    private static void TestJoinRefreshMismatchedLiveGrant()
    {
        const uint sub = 11;
        // 1. Mismatched barriers without JoinRefresh -> must fail immediately (never hang for 30s)
        var g1 = new ScopedJoinRefreshGate<string>();
        g1.ArmInitial(sub, 1, 2, 3, Array.Empty<string>());
        Assert(!g1.OnLiveGrant(sub, 9, 10, 11, out bool normal1, out bool refresh1, out string err1) &&
               !normal1 && !refresh1 && g1.Failed && !string.IsNullOrEmpty(err1),
            "mismatched LiveGranted without JoinRefresh must fail closed immediately");

        // 2. Mismatched barriers AFTER JoinRefresh -> must fail immediately
        var g2 = new ScopedJoinRefreshGate<string>();
        g2.ArmInitial(sub, 1, 2, 3, Array.Empty<string>());
        Assert(g2.OnRefreshFence(sub, 4, 5, 6, () => true, out _), "refresh fence");
        Assert(!g2.OnLiveGrant(sub, 1, 2, 3, out bool normal2, out bool refresh2, out string err2) &&
               !normal2 && !refresh2 && g2.Failed && !string.IsNullOrEmpty(err2),
            "stale initial LiveGranted after JoinRefresh must fail closed immediately");

        // 3. Wrong subscription on LiveGranted -> must fail immediately
        var g3 = new ScopedJoinRefreshGate<string>();
        g3.ArmInitial(sub, 1, 2, 3, Array.Empty<string>());
        Assert(!g3.OnLiveGrant(sub + 1, 1, 2, 3, out _, out _, out string err3) && g3.Failed && !string.IsNullOrEmpty(err3),
            "wrong subscription LiveGranted must fail closed immediately");
    }

    private static void TestJoinRefreshPostGrantLaneOvertaking()
    {
        const uint sub = 15;
        // Simulate ch0 (JoinRefresh -> Barrier(0) -> LiveGranted -> BubbleAssign -> LeasePrepare -> PaidOffer -> HandoverSnapshot)
        // and ch1 (Barrier(1) -> DeckChart) arriving BEFORE ch2 (Snapshot -> Barrier(2)).
        var gate = new ScopedJoinRefreshGate<string>();
        gate.ArmInitial(sub, 1, 2, 3, Array.Empty<string>());

        Assert(gate.OnRefreshFence(sub, 4, 5, 6, () => true, out _), "refresh fence");
        Assert(gate.OnBarrier(0, sub, 0, 4, out _), "ch0 barrier");
        Assert(gate.AfterBarrier(0) && !gate.AfterBarrier(1) && !gate.AfterBarrier(2), "AfterBarrier tracks per-lane progress");
        Assert(gate.OnLiveGrant(sub, 4, 5, 6, out bool normal, out bool ready, out _) && !normal && !ready, "grant waits for ch1/ch2");
        Assert(gate.BufferMessage(0, "BubbleAssign"), "buffer BubbleAssign");
        Assert(gate.BufferMessage(0, "LeasePrepare"), "buffer LeasePrepare");
        Assert(gate.BufferMessage(0, "PaidVesselOffer"), "buffer PaidVesselOffer");
        Assert(gate.BufferMessage(0, "VesselHandoverSnapshot"), "buffer VesselHandoverSnapshot");
        Assert(gate.BufferMessage(0, "LeaseGranted"), "buffer LeaseGranted");

        Assert(gate.OnBarrier(1, sub, 1, 5, out _), "ch1 barrier");
        Assert(gate.BufferMessage(1, "DeckChart"), "buffer DeckChart");
        Assert(!gate.IsReadyToApplyRefresh, "must still wait for ch2 snapshot and barrier");

        Assert(gate.OnSnapshotBegin(out _), "ch2 snap begin");
        Assert(gate.OnSnapshotComplete(out _), "ch2 snap complete");
        Assert(gate.OnBarrier(2, sub, 2, 6, out _), "ch2 barrier");
        Assert(gate.IsReadyToApplyRefresh, "ready once ch2 finishes");

        var expectedAfter = new[] { "BubbleAssign", "LeasePrepare", "PaidVesselOffer", "VesselHandoverSnapshot", "LeaseGranted", "DeckChart" };
        Assert(gate.AfterBarriers.SequenceEqual(expectedAfter),
            "every post-grant message across ch0 and ch1 must be preserved in exact order");
    }

    private static void TestRefreshDispatcher() => WithRuntimeAssembly(asm =>
    {
        const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var session = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var authority = Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
        var client = Activator.CreateInstance(session, authority, null, null, null);
        object Field(string name) => session.GetField(name, f).GetValue(client);
        void Set(string name, object value) => session.GetProperty(name, f).SetValue(client, value);
        void State(string value) => Set("State", Enum.Parse(session.GetProperty("State").PropertyType, value));
        Set("SupportsScopedAuthorityV1", true);
        Set("RequiresAtomicNativeWater", true);
        Set("DeckCharts", true);
        Set("WorldEpoch", 1UL);
        Set("AssignedNetId", 4u);
        State("WaitingLiveGrant");
        var peer = (LiteNetLib.NetPeer)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(LiteNetLib.NetPeer));
        session.GetField("_serverPeer", f).SetValue(client, peer);
        var login = Activator.CreateInstance(asm.GetType("SailwindCoop.WorldServer.SecureClientLogin", true), true);
        login.GetType().GetProperty("Transcript", f).SetValue(login, new byte[32]);
        session.GetField("_secure", f).SetValue(client, login);
        var attempt = Field("_joinAttempt");
        attempt.GetType().GetField("_now", f).SetValue(attempt, new Func<double>(() => 0d));
        var ticket = attempt.GetType().GetMethod("Begin", f).Invoke(attempt, null);
        var gate = Field("_scopedRefreshGate");
        object Gate(string name, params object[] args) => gate.GetType().GetMethod(name, f).Invoke(gate, args);
        Gate("ArmInitial", 15u, 1u, 2u, 3u, null);
        Assert((bool)Gate("OnRefreshFence", 15u, 4u, 5u, 6u, new Func<bool>(() => true), null) &&
               (bool)Gate("OnBarrier", (byte)0, 15u, (byte)0, 4u, null) &&
               (bool)Gate("OnBarrier", (byte)1, 15u, (byte)1, 5u, null) &&
               (bool)Gate("OnLiveGrant", 15u, 4u, 5u, 6u, false, false, null), "ch2 still in flight");
        var listener = (LiteNetLib.INetEventListener)client;
        var manager = new LiteNetLib.NetManager(listener) { AutoRecycle = true };
        var write = asm.GetType("SailwindCoop.Net.Protocol").GetMethod("Write");
        void Receive(object message, byte lane)
        {
            var reader = (LiteNetLib.NetPacketReader)Activator.CreateInstance(typeof(LiteNetLib.NetPacketReader),
                f, null, new object[] { manager, null }, null);
            reader.SetSource((LiteNetLib.Utils.NetDataWriter)write.Invoke(null, new[] { message }));
            listener.OnNetworkReceive(peer, reader, lane, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Assert(reader.EndOfData, "full frame consumed");
        }
        object Value(string name, params object[] args) =>
            Activator.CreateInstance(asm.GetType("SailwindCoop.Net." + name, true), f, null, args, null);
        var wire = asm.GetType("SailwindCoop.Net.NativeWaterCommitWire", true);
        object Pack(object v) => wire.GetMethod("Pack", System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic, null, new[] { v.GetType() }, null).Invoke(null, new[] { v });
        var scope = Value("NativeWaterProjection+Scope", 1UL, 2u, 3u, 4u);
        object End(uint id, uint revision, float amount) => Value("NativeWaterProjection+Endpoint", id, 10, revision, amount);
        var proposal = Value("NativeWaterProjection+Proposal", scope, 5u, 7u, End(6, 1, 1), End(7, 1, 0), 2f, null);
        var commit = Pack(Value("NativeWaterProjection+Commit", proposal, End(6, 2, 0), End(7, 2, 1), null));
        var detached = Pack(Value("NativeWaterCommitWire+Detached", scope, 5u, 8u, End(8, 2, 1), false, null));
        var intent = Pack(Value("NativeWaterCommitWire+Intent", scope, 5u, 9u, 6u, 10, 7u, 10));
        var after = (System.Collections.IList)gate.GetType().GetProperty("AfterBarriers", f).GetValue(gate);
        Receive(intent, 1);
        Receive(commit, 0);
        Assert(after.Count == 0, "reject wrong lanes before buffering");
        Receive(commit, 1);
        Receive(detached, 1);
        Receive(intent, 0);
        Assert(after.Count == 3, "commit, detached and forwarded intent must survive ch2 lag");
        void Envelope(string type, ushort subtype, byte lane)
        {
            var env = Value(type);
            if (subtype != 0) env.GetType().GetField("SubType").SetValue(env, subtype);
            int count = after.Count;
            if (type == "WorldAdminEnvelopeMsg") Receive(env, lane);
            else
            {
                // On Mono this passes through HandleNativeConsumptionPacket, which JITs Unity
                // internal calls unavailable on desktop CLR. Enter the real scoped dispatcher here.
                var tag = env.GetType().GetProperty("Type").GetValue(env);
                Assert((bool)session.GetMethod("HandleScopedPacket", f).Invoke(client,
                    new object[] { tag, env, peer, lane, LiteNetLib.DeliveryMethod.ReliableOrdered, 7 }), "control handled");
            }
            Assert(after.Count == count + 1, "failed to enqueue subtype " + subtype);
        }
        Envelope("WorldAdminEnvelopeMsg", 180, 1);
        Envelope("BubbleControlEnvelopeMsg", 205, 0);
        Envelope("BubbleControlEnvelopeMsg", 207, 0);
        Envelope("BubbleControlEnvelopeMsg", 0x6851, 0);
        Envelope("VesselHandoverSnapshotMsg", 0, 0);
        Assert(after.Count == 8, "chart, lease controls, offer and handover must reach the same mailbox");
        var doorType = asm.GetType("SailwindCoop.Net.HouseDoorMsg", true);
        var doorTag = doorType.GetProperty("Type").GetValue(Value("HouseDoorMsg"));
        var dispatch = session.GetMethod("HandleScopedPacket", f);
        var hulls = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        void Cabin(int hull, int ordinal, bool open)
        {
            var door = Value("HouseDoorMsg");
            doorType.GetField("BoatIndex").SetValue(door, (ushort)(10000 + hull));
            doorType.GetField("VesselId").SetValue(door, hulls[hull]);
            doorType.GetField("Door").SetValue(door, (ushort)ordinal);
            doorType.GetField("Open").SetValue(door, open);
            Assert((bool)dispatch.Invoke(client, new object[] { doorTag, door, peer, (byte)0,
                LiteNetLib.DeliveryMethod.ReliableOrdered, 26 }), "buffer cabin while bulk is in flight");
        }
        var delivered = new List<object>();
        var callback = session.GetField("OnGameMessage");
        var args = callback.FieldType.GetMethod("Invoke").GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
        callback.SetValue(client, Expression.Lambda(callback.FieldType,
            Expression.Call(Expression.Constant(delivered), typeof(List<object>).GetMethod("Add"), args[1]), args).Compile());
        int bytes = (int)Field("_scopedBufferedBytes");
        for (int hull = 0; hull < hulls.Length; hull++)
            for (int ordinal = 0; ordinal < 256; ordinal++) Cabin(hull, ordinal, true);
        for (int i = 0; i < 5000; i++) Cabin(0, 4, i % 2 == 0);
        Assert(delivered.Count == 0 && after.Count == 8 && (int)Field("_scopedBufferedBytes") == bytes,
            "5120 distinct targets and a click burst wait outside the linear mailbox");
        Assert((bool)Gate("OnSnapshotBegin", new object[] { null }) &&
               (bool)Gate("OnSnapshotComplete", new object[] { null }) &&
               (bool)Gate("OnBarrier", (byte)2, 15u, (byte)2, 6u, null) &&
               (bool)gate.GetType().GetProperty("IsReadyToApplyRefresh", f).GetValue(gate),
            "bulk snapshot and barrier must close the cut before replay");
        var deferred = (System.Collections.IList)Activator.CreateInstance(after.GetType());
        State("Playing");
        Assert((bool)session.GetMethod("ReplayScoped", f).Invoke(client, new[] { ticket, after, deferred }) &&
               after.Count == 0 && deferred.Count == 8, "no early projection or double handling");
        Assert(delivered.Count == 5120 && delivered.Count(d => !(bool)doorType.GetField("Open").GetValue(d)) == 1 &&
            delivered.Any(d => (Guid)doorType.GetField("VesselId").GetValue(d) == hulls[0] &&
                (ushort)doorType.GetField("Door").GetValue(d) == 4 && !(bool)doorType.GetField("Open").GetValue(d)) &&
            ((System.Collections.IDictionary)Field("_refreshDoors")).Count == 0 &&
            (int)Field("_refreshDoorCount") == 0,
            "Every door replays once after bulk without copying into the linear queue, with the final close winning only on its own hull");

        // Verify the distinct refresh door address budget bounds unbounded GUID/slot floods while
        // keeping in-place replacement of existing addresses free.
        var capClient = Activator.CreateInstance(session, Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true)), null, null, null);
        session.GetProperty("SupportsScopedAuthorityV1", f).SetValue(capClient, true);
        session.GetProperty("InPlaceReconnectMode", f).SetValue(capClient, true);
        session.GetProperty("State", f).SetValue(capClient, Enum.Parse(session.GetProperty("State").PropertyType, "WaitingLiveGrant"));
        session.GetField("_serverPeer", f).SetValue(capClient, peer);
        var capAttempt = session.GetField("_joinAttempt", f).GetValue(capClient);
        capAttempt.GetType().GetField("_now", f).SetValue(capAttempt, new Func<double>(() => 0d));
        capAttempt.GetType().GetMethod("Begin", f).Invoke(capAttempt, null);
        var capGate = session.GetField("_scopedRefreshGate", f).GetValue(capClient);
        capGate.GetType().GetMethod("ArmInitial", f).Invoke(capGate, new object[] { 15u, 1u, 2u, 3u, null });
        Assert((bool)capGate.GetType().GetMethod("OnRefreshFence", f).Invoke(capGate,
                new object[] { 15u, 4u, 5u, 6u, new Func<bool>(() => true), null }) &&
            (bool)capGate.GetType().GetMethod("OnBarrier", f).Invoke(capGate,
                new object[] { (byte)0, 15u, (byte)0, 4u, null }),
            "cap test refresh gate must reach post-barrier interactive buffering");
        int doorCap = (int)session.GetField("MaxRefreshDoorTargets",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
        Assert(doorCap >= 5120 && doorCap <= 65536, "refresh door target cap must allow large worlds while bounding memory");
        var firstGuid = Guid.NewGuid();
        void CapDoor(Guid id, ushort ord, bool open)
        {
            var d = Value("HouseDoorMsg");
            doorType.GetField("BoatIndex").SetValue(d, (ushort)10040);
            doorType.GetField("VesselId").SetValue(d, id);
            doorType.GetField("Door").SetValue(d, ord);
            doorType.GetField("Open").SetValue(d, open);
            dispatch.Invoke(capClient, new object[] { doorTag, d, peer, (byte)0, LiteNetLib.DeliveryMethod.ReliableOrdered, 26 });
        }
        CapDoor(firstGuid, 0, true);
        session.GetField("_refreshDoorCount", f).SetValue(capClient, doorCap);
        CapDoor(firstGuid, 0, false);
        Assert(session.GetProperty("State", f).GetValue(capClient).ToString() == "WaitingLiveGrant" &&
            (int)session.GetField("_refreshDoorCount", f).GetValue(capClient) == doorCap,
            "replacing an existing refresh door address at the cap must stay free");
        CapDoor(Guid.NewGuid(), 0, true);
        Assert(session.GetProperty("State", f).GetValue(capClient).ToString() != "WaitingLiveGrant" &&
            ((System.Collections.IDictionary)session.GetField("_refreshDoors", f).GetValue(capClient)).Count == 0 &&
            (int)session.GetField("_refreshDoorCount", f).GetValue(capClient) == 0,
            "exceeding the distinct refresh door address cap must abort JoinRefresh and clear the buffer");
        // Control envelopes exercise routing only. The water packets carry valid endpoint revisions.
        authority.GetType().GetMethod("ApplyBubbleAssign").Invoke(authority,
            new object[] { 2u, 3u, 4u, 4u, Array.Empty<ushort>(), Array.Empty<ushort>(), true });
        session.GetField("_scopedLiveReceived", f).SetValue(client, true);
        session.GetField("_joinCommitted", f).SetValue(client, true);
        Assert((bool)session.GetMethod("ReplayPostGrantScoped", f).Invoke(client, new[] { ticket, deferred }) &&
               deferred.Count == 0 && ((System.Collections.IList)Field("_pendingNativeWaterCommits")).Count == 1 &&
               ((System.Collections.IList)Field("_pendingDetachedWater")).Count == 1 &&
               ((System.Collections.IList)Field("_pendingJoinWater")).Count == 0,
            "after route assignment the leader receives both live updates exactly once");
    });

    private static void TestScrollPresentationPostGrant() => WithRuntimeAssembly(asm =>
    {
        const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var session = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var client = Activator.CreateInstance(session, Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext")), null, null, null);
        object Field(string name) => session.GetField(name, f).GetValue(client);
        void Flag(string name, bool value) => session.GetField(name, f).SetValue(client, value);
        void Set(string name, object value) => session.GetProperty(name, f).SetValue(client, value);
        void State(string value) => Set("State", Enum.Parse(session.GetProperty("State").PropertyType, value));
        Set("SupportsScopedAuthorityV1", true);
        Set("SupportsWorldContentScrollPresentation", true);
        Set("InPlaceReconnectMode", true);
        State("WaitingLiveGrant");
        var peer = (LiteNetLib.NetPeer)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(LiteNetLib.NetPeer));
        typeof(LiteNetLib.NetPeer).GetFields(f).Single(x => x.FieldType == typeof(LiteNetLib.ConnectionState))
            .SetValue(peer, LiteNetLib.ConnectionState.Connected);
        session.GetField("_serverPeer", f).SetValue(client, peer);
        var login = Activator.CreateInstance(asm.GetType("SailwindCoop.WorldServer.SecureClientLogin", true), true);
        login.GetType().GetProperty("Transcript", f).SetValue(login, new byte[32]);
        session.GetField("_secure", f).SetValue(client, login);
        var attempt = Field("_joinAttempt");
        attempt.GetType().GetField("_now", f).SetValue(attempt, new Func<double>(() => 0d));
        var ticket = attempt.GetType().GetMethod("Begin", f).Invoke(attempt, null);
        var gate = Field("_scopedRefreshGate");
        object Gate(string name, params object[] args) => gate.GetType().GetMethod(name, f).Invoke(gate, args);
        Gate("ArmInitial", 15u, 1u, 2u, 3u, null);
        Assert((bool)Gate("OnRefreshFence", 15u, 4u, 5u, 6u, new Func<bool>(() => true), null) &&
               (bool)Gate("OnBarrier", (byte)0, 15u, (byte)0, 4u, null) &&
               (bool)Gate("OnBarrier", (byte)1, 15u, (byte)1, 5u, null) &&
               (bool)Gate("OnLiveGrant", 15u, 4u, 5u, 6u, false, false, null), "interactive LiveGranted overtakes bulk");
        var item = Activator.CreateInstance(asm.GetType("SailwindCoop.Net.ItemRequestMsg", true));
        var action = item.GetType().GetField("Action");
        action.SetValue(item, Enum.ToObject(action.FieldType, 14));
        var type = item.GetType().GetProperty("Type").GetValue(item);
        // Trace the classified packet before invoking Unity's unavailable desktop internal calls.
        Assert((bool)session.GetMethod("HandleScopedPacket", f).Invoke(client,
            new object[] { type, item, peer, (byte)0, LiteNetLib.DeliveryMethod.ReliableOrdered, 16 }),
            "valid scroll receipt enters the scoped join mailbox");
        var after = (System.Collections.IList)gate.GetType().GetProperty("AfterBarriers", f).GetValue(gate);
        Assert(after.Count == 1, "post-interactive-barrier replay must be retained while bulk is in flight");
        Assert((bool)session.GetMethod("IsPostGrantScopedPacket", f).Invoke(null, new[] { after[0] }),
            "Action14 must be classified for committed live replay, not dropped while projecting the refresh");
        after.Clear();
        var listener = (LiteNetLib.INetEventListener)client;
        var mgr = new LiteNetLib.NetManager(listener) { AutoRecycle = true };
        var write = asm.GetType("SailwindCoop.Net.Protocol").GetMethod("Write");
        void Receive(bool interaction, byte lane, LiteNetLib.DeliveryMethod method)
        {
            item.GetType().GetField("IsInteraction").SetValue(item, interaction);
            var reader = (LiteNetLib.NetPacketReader)Activator.CreateInstance(typeof(LiteNetLib.NetPacketReader),
                f, null, new object[] { mgr, null }, null);
            reader.SetSource((LiteNetLib.Utils.NetDataWriter)write.Invoke(null, new[] { item }));
            listener.OnNetworkReceive(peer, reader, lane, method);
        }
        Receive(true, 0, LiteNetLib.DeliveryMethod.ReliableOrdered);
        Receive(false, 1, LiteNetLib.DeliveryMethod.ReliableOrdered);
        Receive(false, 0, LiteNetLib.DeliveryMethod.Unreliable);
        Set("SupportsWorldContentScrollPresentation", false);
        Receive(false, 0, LiteNetLib.DeliveryMethod.ReliableOrdered);
        Assert(after.Count == 0, "legacy grant, wrong lane/method, or forwarded interaction cannot enter replay");
        Set("SupportsWorldContentScrollPresentation", true);
        Receive(false, 0, LiteNetLib.DeliveryMethod.ReliableOrdered);
        Assert(after.Count == 1, "real network receipt must reach the post-barrier queue");
        Assert((bool)Gate("OnSnapshotBegin", new object[] { null }) &&
               (bool)Gate("OnSnapshotComplete", new object[] { null }) &&
               (bool)Gate("OnBarrier", (byte)2, 15u, (byte)2, 6u, null) &&
               (bool)gate.GetType().GetProperty("IsReadyToApplyRefresh", f).GetValue(gate), "bulk closes actual refresh cut");
        var deferred = (System.Collections.IList)Activator.CreateInstance(after.GetType());
        State("Playing");
        Flag("_projectingScopedJoin", true);
        var canReceive = session.GetProperty("CanReceivePublicScrollPresentation", f);
        Assert(canReceive != null && !(bool)canReceive.GetValue(client), "provisional refresh cannot receive public scrolls");
        Assert((bool)session.GetMethod("ReplayScoped", f).Invoke(client, new[] { ticket, after, deferred }) &&
               after.Count == 0 && deferred.Count == 1, "receipt not applied prematurely");
        Flag("_scopedLiveReceived", true);
        Flag("_joinCommitted", true);
        Flag("_projectingScopedJoin", false);
        Assert((bool)canReceive.GetValue(client) && (bool)session.GetProperty("InPlaceReconnectMode", f).GetValue(client),
            "committed receive is allowed before reconnect UI unlocks gameplay input");
        Assert((bool)session.GetMethod("ReplayPostGrantScoped", f).Invoke(client, new[] { ticket, deferred }) && deferred.Count == 0,
            "exactly once post-grant replay");
        session.GetField("_serverPeer", f).SetValue(client, null);
        Assert(!(bool)canReceive.GetValue(client), "departed link cannot project a retained visual state");
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var methods = plugin.MainModule.Types.Single(t => t.Name == "DedicatedClientSession").Methods;
        bool Calls(string method, string target) => methods.Single(m => m.Name == method).Body.Instructions.Any(
            i => i.Operand is MethodReference call && call.Name == target);
        Assert(Calls("ReplayPostGrantScoped", "DispatchWorldContentScrollPresentation") &&
               Calls("HandleWorldContentScrollPresentationPacket", "DispatchWorldContentScrollPresentation") &&
               Calls("DispatchWorldContentScrollPresentation", "ReceiveWorldContentScrollPresentation") &&
               Calls("DispatchWorldContentScrollPresentation", "IsServerPeer") &&
               !Calls("DispatchWorldContentScrollPresentation", "HandleGameplayOrCatchUpFallback"),
            "only direct negotiated receipt reaches the visual-only projector, not generic gameplay during reconnect");
    });

    private static void TestRefreshReconnect() => WithRuntimeAssembly(asm =>
    {
        const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var session = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var client = Activator.CreateInstance(session, Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext")), null, null, null);
        session.GetProperty("InPlaceReconnectMode", f).SetValue(client, true);
        var grant = session.GetProperty("PendingSpawnGrant", f);
        var id = Guid.NewGuid();
        object Snapshot(bool removed, float distance)
        {
            var data = Activator.CreateInstance(asm.GetType("SailwindCoop.WorldServer.JoinBootstrapData"));
            var player = Activator.CreateInstance(asm.GetType("SailwindCoop.WorldServer.PlayerRecord"));
            var kind = player.GetType().GetField("SupportKind");
            kind.SetValue(player, Enum.Parse(kind.FieldType, removed ? "Shore" : "Vessel"));
            data.GetType().GetField("Player").SetValue(data, player);
            if (!removed)
            {
                player.GetType().GetField("SupportBoatIndex").SetValue(player, (ushort)40);
                player.GetType().GetField("SupportVesselId").SetValue(player, id);
                var vessel = Activator.CreateInstance(asm.GetType("SailwindCoop.WorldServer.VesselRecord"));
                vessel.GetType().GetField("BoatIndex").SetValue(vessel, (ushort)40);
                vessel.GetType().GetField("VesselId").SetValue(vessel, id);
                var pos = vessel.GetType().GetField("RealPos");
                pos.SetValue(vessel, Activator.CreateInstance(pos.FieldType, distance, 0f, 0f));
                ((System.Collections.IList)data.GetType().GetField("Vessels").GetValue(data)).Add(vessel);
            }
            return data;
        }
        object Boats(object d) => session.GetMethod("ConvertBoatsForRefreshPlan", f).Invoke(null,
            new[] { d.GetType().GetField("Vessels").GetValue(d) });
        var previous = Snapshot(false, 0);
        foreach (bool removed in new[] { false, true })
        {
            var fresh = Snapshot(removed, 500);
            var original = Activator.CreateInstance(grant.PropertyType);
            grant.PropertyType.GetField("BoatIndex").SetValue(original, (ushort)40);
            grant.PropertyType.GetField("SupportKind").SetValue(original, (byte)1);
            grant.SetValue(client, original);
            var plan = asm.GetType("SailwindCoop.Runtime.JoinRefreshPlan").GetMethod("Build", f)
                .Invoke(null, new[] { Boats(previous), Boats(fresh) });
            Assert((bool)session.GetMethod("ShouldRepositionPlayerAfterRefresh", f).Invoke(null, new[] { previous, fresh, plan }),
                "move or removal requires new placement");
            var consume = session.GetMethod("ConsumeRefreshedSpawnGrant", f);
            Assert(consume != null, "refresh must retire the original reconnect teleport");
            consume.Invoke(client, null);
            Assert(grant.GetValue(client) == null, "stale reconnect grant survived placement");
        }
    });

    private static void TestClientBootstrapSynthesizerRefreshAndFallback() => WithRuntimeAssembly(asm =>
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

        var synthType = asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
        var synth = Activator.CreateInstance(synthType);
        var jbdType = asm.GetType("SailwindCoop.WorldServer.JoinBootstrapData", true);
        var codecType = asm.GetType("SailwindCoop.WorldServer.JoinBootstrapCodec", true);
        var playerType = asm.GetType("SailwindCoop.WorldServer.PlayerRecord", true);
        var vesselType = asm.GetType("SailwindCoop.WorldServer.VesselRecord", true);
        var supportKindType = asm.GetType("SailwindCoop.WorldServer.SupportAnchorKind", true);
        var crcType = asm.GetType("SailwindCoop.Net.Crc32", true);
        var beginType = asm.GetType("SailwindCoop.Net.JoinBootstrapBeginMsg", true);
        var chunkType = asm.GetType("SailwindCoop.Net.JoinBootstrapChunkMsg", true);
        var endType = asm.GetType("SailwindCoop.Net.JoinBootstrapEndMsg", true);
        var worldDbType = asm.GetType("SailwindCoop.WorldServer.WorldDatabase", true);

        void SetField(object obj, string name, object val) => obj.GetType().GetField(name, flags).SetValue(obj, val);
        void SetProp(object obj, string name, object val) => obj.GetType().GetProperty(name, flags).SetValue(obj, val);
        object GetProp(object obj, string name) => obj.GetType().GetProperty(name, flags).GetValue(obj);

        // Prepare synthesizer as if initial bootstrap already completed
        SetField(synth, "_cachedTemplateBytes", new byte[16]);
        SetField(synth, "_bootstrapSessionId", 77UL);
        SetField(synth, "_expectedWorldId", "t22-client-world");
        SetField(synth, "_expectedWorldEpoch", 5UL);
        SetProp(synth, "BootstrapReady", true);

        var guest = Guid.NewGuid();
        object MakeBootstrap(ulong epoch, string worldId, long tick)
        {
            var d = Activator.CreateInstance(jbdType);
            SetField(d, "WorldId", worldId);
            SetField(d, "SchemaVersion", worldDbType.GetField("CurrentSchemaVersion", flags).GetValue(null));
            SetField(d, "WorldEpoch", epoch);
            SetField(d, "BaselineTick", tick);
            SetField(d, "DomainRevision", 42u);
            var p = Activator.CreateInstance(playerType);
            SetField(p, "PlayerId", guest);
            SetField(p, "Name", "RefreshGuest");
            SetField(d, "Player", p);
            return d;
        }

        byte[] Encode(object jbd) => (byte[])codecType.GetMethod("Encode", flags).Invoke(null, new[] { jbd });
        uint ComputeCrc(byte[] data) => (uint)crcType.GetMethod("Compute", flags, null, new[] { typeof(byte[]) }, null).Invoke(null, new object[] { data });

        var onBegin = synthType.GetMethod("OnJoinRefreshBegin", flags);
        var onChunk = synthType.GetMethod("OnJoinRefreshChunk", flags);
        var onEnd = synthType.GetMethod("OnJoinRefreshEnd", flags);
        var reset = synthType.GetMethod("Reset", flags);

        SetProp(synth, "LastBootstrap", MakeBootstrap(5UL, "t22-client-world", 90L));
        // 1. Damaged chunk (wrong index / invalid length) fails cleanly
        byte[] raw = Encode(MakeBootstrap(5UL, "t22-client-world", 100L));
        uint crc = ComputeCrc(raw);
        var hdr = Activator.CreateInstance(beginType);
        SetField(hdr, "SessionId", 77UL);
        SetField(hdr, "BaselineTick", 100L);
        SetField(hdr, "TotalBytes", raw.Length);
        SetField(hdr, "RawBytes", raw.Length);
        SetField(hdr, "ChunkCount", 1);
        SetField(hdr, "PayloadCrc32", crc);
        Assert((bool)onBegin.Invoke(synth, new[] { hdr }), "valid refresh header");
        var badChunk = Activator.CreateInstance(chunkType);
        SetField(badChunk, "SessionId", 77UL);
        SetField(badChunk, "ChunkIndex", 1); // wrong index (expected 0)
        SetField(badChunk, "Data", raw);
        Assert(!(bool)onChunk.Invoke(synth, new[] { badChunk }) && !string.IsNullOrEmpty((string)GetProp(synth, "LastError")),
            "damaged chunk index must fail");

        // 2. Wrong CRC fails on End
        Assert((bool)onBegin.Invoke(synth, new[] { hdr }), "re-begin after failed chunk");
        byte[] corrupted = (byte[])raw.Clone();
        corrupted[corrupted.Length - 1] ^= 0xFF;
        var corrChunk = Activator.CreateInstance(chunkType);
        SetField(corrChunk, "SessionId", 77UL);
        SetField(corrChunk, "ChunkIndex", 0);
        SetField(corrChunk, "Data", corrupted);
        Assert((bool)onChunk.Invoke(synth, new[] { corrChunk }), "accept byte-sized chunk");
        var endMsg = Activator.CreateInstance(endType);
        SetField(endMsg, "SessionId", 77UL);
        SetField(endMsg, "BaselineTick", 100L);
        SetField(endMsg, "Ok", true);
        var endArgs = new object[] { endMsg, null };
        Assert(!(bool)onEnd.Invoke(synth, endArgs) && endArgs[1] == null &&
               ((string)GetProp(synth, "LastError")).Contains("CRC"),
            "corrupted payload must fail CRC check");

        // 3. Valid multi-chunk assembly succeeds, and second refresh in the same join is rejected
        void SendPayload(object data)
        {
            var bytes = Encode(data);
            SetField(hdr, "TotalBytes", bytes.Length);
            SetField(hdr, "RawBytes", bytes.Length);
            SetField(hdr, "PayloadCrc32", ComputeCrc(bytes));
            SetField(hdr, "ChunkCount", (bytes.Length + 1023) / 1024);
            Assert((bool)onBegin.Invoke(synth, new[] { hdr }), "valid begin");
            for (int i = 0; i * 1024 < bytes.Length; i++)
            {
                var chunk = Activator.CreateInstance(chunkType);
                SetField(chunk, "SessionId", 77UL);
                SetField(chunk, "ChunkIndex", i);
                SetField(chunk, "Data", bytes.Skip(i * 1024).Take(1024).ToArray());
                Assert((bool)onChunk.Invoke(synth, new[] { chunk }), "valid chunk " + i);
            }
        }
        foreach (bool wrongPlayer in new[] { true, false })
        {
            var invalid = MakeBootstrap(5UL, "t22-client-world", wrongPlayer ? 100L : 99L);
            if (wrongPlayer) SetField(jbdType.GetField("Player").GetValue(invalid), "PlayerId", Guid.NewGuid());
            SendPayload(invalid);
            var rejected = new object[] { endMsg, null };
            Assert(!(bool)onEnd.Invoke(synth, rejected) && rejected[1] == null,
                "correct CRC must not mask wrong " + (wrongPlayer ? "player" : "inner baseline"));
        }
        var big = MakeBootstrap(5UL, "t22-client-world", 100L);
        var vessels = (System.Collections.IList)jbdType.GetField("Vessels").GetValue(big);
        for (ushort i = 1; i <= 16; ++i)
        {
            var vessel = Activator.CreateInstance(vesselType);
            SetField(vessel, "VesselId", Guid.NewGuid());
            SetField(vessel, "BoatIndex", i);
            vessels.Add(vessel);
        }
        Assert(Encode(big).Length > 2048, "fixture must span at least three chunks");
        SendPayload(big);
        var okArgs = new object[] { endMsg, null };
        Assert((bool)onEnd.Invoke(synth, okArgs) && okArgs[1] != null, "valid refresh must decode cleanly");
        Assert(!(bool)onBegin.Invoke(synth, new[] { hdr }), "second refresh in same join must be refused");

        // 4. Reset() clears _refreshReceived so a future join can refresh again.
        // ClearStagedLoadFile() touches UnityEngine.Application.persistentDataPath which throws SecurityException under pure .NET;
        // _refreshReceived is cleared before that call, so catch the Unity ECall and verify the flag was reset.
        try
        {
            reset.Invoke(synth, null);
        }
        catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is System.Security.SecurityException)
        {
        }
        Assert(!(bool)synthType.GetField("_refreshReceived", flags).GetValue(synth),
            "ClientBootstrapSynthesizer.Reset must clear _refreshReceived");

        // 5. TryResolveFreshJoinSpawnPose: missing boat with empty Vessels OR only a foreign boat -> falls back to pier (never false, never foreign boat!)
        var resolvePose = synthType.GetMethod("TryResolveFreshJoinSpawnPose", flags);
        var bEmpty = MakeBootstrap(5UL, "t22-client-world", 100L);
        var pEmpty = bEmpty.GetType().GetField("Player", flags).GetValue(bEmpty);
        SetField(pEmpty, "SupportKind", Enum.Parse(supportKindType, "Vessel"));
        SetField(pEmpty, "SupportVesselId", Guid.NewGuid());
        SetField(pEmpty, "SupportBoatIndex", (ushort)40);
        SetField(pEmpty, "SupportSceneKey", "Emerald");
        var emptyArgs = new object[] { bEmpty, null, null, (ushort)0 };
        bool okEmpty = (bool)resolvePose.Invoke(null, emptyArgs);
        Assert(okEmpty && (ushort)emptyArgs[3] == 0,
            "missing support boat with empty Vessels must return true with pier fallback, not false into water");

        // Foreign boat in another region must NOT be chosen as fallback
        var bForeign = MakeBootstrap(5UL, "t22-client-world", 100L);
        var pForeign = bForeign.GetType().GetField("Player", flags).GetValue(bForeign);
        SetField(pForeign, "SupportKind", Enum.Parse(supportKindType, "Vessel"));
        SetField(pForeign, "SupportVesselId", Guid.NewGuid());
        SetField(pForeign, "SupportBoatIndex", (ushort)40);
        SetField(pForeign, "SupportSceneKey", "Emerald");
        var foreignVessel = Activator.CreateInstance(vesselType);
        SetField(foreignVessel, "VesselId", Guid.NewGuid());
        SetField(foreignVessel, "BoatIndex", (ushort)1000);
        SetField(foreignVessel, "OwnerCrewId", Guid.NewGuid());
        var vesselsList = bForeign.GetType().GetField("Vessels", flags).GetValue(bForeign);
        vesselsList.GetType().GetMethod("Add").Invoke(vesselsList, new[] { foreignVessel });
        var foreignArgs = new object[] { bForeign, null, null, (ushort)0 };
        bool okForeign = (bool)resolvePose.Invoke(null, foreignArgs);
        Assert(okForeign && (ushort)foreignArgs[3] == 0,
            "missing support boat must fall back to pier rather than placing guest onto a foreign boat");
    });

    private static void VerifyJoinRefreshClientWiring()
    {
        using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Find(string type, string method) =>
            asm.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == method);
        bool Calls(MethodDefinition m, string name) =>
            m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == name);

        var sessionType = asm.MainModule.Types.Single(t => t.Name == "DedicatedClientSession");
        var finishRefresh = sessionType.Methods.SingleOrDefault(m => m.Name == "FinishScopedRefresh");
        Assert(finishRefresh != null, "DedicatedClientSession.FinishScopedRefresh missing");
        Assert(Calls(finishRefresh, "AcceptLiveGrant") &&
               Calls(finishRefresh, "ReplayScoped") &&
               Calls(finishRefresh, "ApplyScopedRefreshSnapshot") &&
               Calls(finishRefresh, "ReplayPostGrantScoped"),
            "FinishScopedRefresh must accept grant, replay pre-barrier, apply snapshot, replay post-barrier, publish, then replay post-grant leases/charts");

        var applySnap = Find("DedicatedClientSession", "ApplyScopedRefreshSnapshot");
        Assert(Calls(applySnap, "SeedDedicatedBootstrapVessels") && Calls(applySnap, "OnDedicatedVesselRemoved"),
            "Join refresh must reconcile removed vessels in the mod state mirror");
        Assert(Calls(applySnap, "ReconcileJoinRefreshInPlace") &&
               Calls(applySnap, "ApplyBootstrapPlayerInPlace") &&
               Calls(applySnap, "ReconcileDedicatedBootstrapItemsInPlace") &&
               Calls(applySnap, "ApplyFromBootstrap") &&
               Calls(applySnap, "TryResolveFreshJoinSpawnPose") &&
               Calls(applySnap, "EvacuateAndDisembarkVessel"),
            "ApplyScopedRefreshSnapshot must reuse existing in-place reconcile helpers and missing-boat recovery");

        var rebuild = Find("DynamicBoatCloneManager", "ApplyJoinRefreshRebuildSet");
        var ensure = rebuild.Body.Instructions.Single(i => i.Operand is MethodReference c && c.Name == "EnsureVesselFromManifest");
        Assert(ensure.Next.OpCode != Mono.Cecil.Cil.OpCodes.Pop && Calls(applySnap, "RequireRefreshScene") &&
               Calls(applySnap, "ConsumeRefreshedSpawnGrant") &&
               Find("DedicatedClientSession", "ApplyBootstrapPlayerInPlace").Parameters.Any(p => p.Name == "strict"),
            "projection must check scene, hull creation and player failures before Ready");
        var conflict = Find("DynamicBoatCloneManager", "HideConflictingUnownedStarterVanillaVessels");
        Assert(Calls(conflict, "UnhideStoredVanillaVessel"), "re-evaluate temporarily hidden hulls even with no vessels");
        var control = Find("DedicatedClientSession", "HandleScopedControl");
        Assert(Calls(control, "HandleScopedJoinRefresh"), "HandleScopedControl must dispatch JoinRefresh");
        var refreshHandler = Find("DedicatedClientSession", "HandleScopedJoinRefresh");
        var renew = Find("DedicatedClientSession", "RenewScopedLiveGrantWait");
        Assert(Calls(refreshHandler, "OnRefreshFence") && Calls(renew, "RenewLiveGrantWait"),
            "JoinRefresh handler must renew wait once");

        var liveGrantHandler = Find("DedicatedClientSession", "HandleScopedLiveGranted");
        Assert(Calls(liveGrantHandler, "EndLink"), "malformed or mismatched LiveGranted must call EndLink");

        var reposition = Find("DedicatedClientSession", "ShouldRepositionPlayerAfterRefresh");
        Assert(Calls(reposition, "IsRemoved") && Calls(reposition, "IsMovedOnly") && Calls(reposition, "NeedsRebuild"),
            "ShouldRepositionPlayerAfterRefresh must handle removed, moved and rebuilt boats");

        var onRecv = sessionType.Methods.Single(m => m.Name.EndsWith("OnNetworkReceive", StringComparison.Ordinal));
        Assert(Calls(onRecv, "HandleScopedPacket"), "OnNetworkReceive must forward pre-commit DeckChartWire to HandleScopedPacket");
    }
}
