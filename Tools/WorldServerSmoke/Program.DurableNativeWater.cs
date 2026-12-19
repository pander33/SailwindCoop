using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using static SailwindCoop.Net.NativeWaterProjection;

internal static partial class Program
{
    private static void RunDurableNativeWaterTests(string root)
    {
        Test("Durable native kettle refill survives crash after echo and before checkpoint",
            () => TestNativeWaterCrash(root, interruptAfterFlush: false));
        Test("Durable native soup refill replays the whole pair after uncertain flush",
            () => TestNativeWaterCrash(root, interruptAfterFlush: true));
    }

    private static void TestNativeWaterCrash(string root, bool interruptAfterFlush)
    {
        string key = interruptAfterFlush ? "water-durable-soup" : "water-durable-kettle";
        string world = Path.Combine(root, key);
        var config = new ServerConfig { WorldId = key, Port = 0, AtomicNativeWater = true,
            RequireScopedAuthorityV1 = true, DurableCommandWorld = true, CheckpointIntervalSeconds = 600 };
        var wire = new CapturingTransport();
        uint sourceId, targetId;
        ulong checkpointOp;
        System.Guid holder;
        using (var host = new WorldServerHost(world, wire, config))
        {
            Assert(host.Database.RequiresNativeWater &&
                DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(world)) == DurableWorldFeatures.NativeWaterV1 &&
                WalJournal.RequiredFeatureFor(WalOpKind.NativeWaterV1) == DurableWorldFeatures.NativeWaterV1,
                "fresh durable opt-in marks the WAL kind as required");
            var spot = host.Database.DefaultSpawnPos;
            WorldClientSession Join(uint sid)
            {
                var j = ScopedBegin(host, config, wire, sid, spot);
                ScopedSceneReady(host, j);
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, j)));
                var participant = host.Sessions.ById[sid];
                Assert(participant.Stage == PeerJoinStage.Playing, "fully admitted before pouring");
                return participant;
            }
            var a = Join(61);
            var b = Join(62);
            host.Tick(host.ClockMs + 500);
            var bubble = host.Clusterer.CurrentBubbles.Values.Single(x =>
                x.MemberNetIds.Contains(a.NetId) && x.MemberNetIds.Contains(b.NetId));
            var leader = a.NetId == bubble.LeaderNetId ? a : b;
            var actor = leader == a ? b : a;
            holder = actor.PlayerId;
            float initiallyInTarget = interruptAfterFlush ? 8f : 4f;
            float expectedInTarget = interruptAfterFlush ? 10f : 5f;
            var target = new ItemRecord
            {
                ItemId = targetId = host.Database.AllocateItemId(),
                PrefabIndex = interruptAfterFlush ? 156 : 382,
                Health = initiallyInTarget, Amount = 2,
                Placement = ItemPlacementKind.WorldShore, LocalPos = spot,
            };
            target.ExtraValues[0] = 1.75f; // Do not wipe existing soup ingredients / kettle tea.
            host.Database.Items[targetId] = target;
            if (interruptAfterFlush)
            {
                target.Placement = ItemPlacementKind.PlayerBelt;
                target.HolderPlayerId = holder;
                target.SlotKey = 2;
                host.Database.Players[holder].BeltItemIds[2] = targetId;
            }
            Assert(host.WriteEmbeddedCheckpoint() != null, "save stable profiles and older target before pickup");
            checkpointOp = host.Database.LastOperationId;
            var source = new ItemRecord
            {
                ItemId = sourceId = host.Database.AllocateItemId(), PrefabIndex = 40, Health = 2f, Amount = 1f,
                Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actor.PlayerId,
                LocalPos = spot, LastConfirmedPos = spot,
            };
            host.Database.Items[sourceId] = source; // Introduced after the previous checkpoint.
            if (interruptAfterFlush)
            {
                // In vanilla a held soup pot can be filled by clicking a source bottle;
                // kettles don't have this reverse direction (it is reserved for tea out).
                target.Placement = ItemPlacementKind.PlayerHand;
                target.HolderPlayerId = actor.PlayerId;
                target.ItemRevision++;
                target.SlotKey = 0;
                host.Database.Players[holder].BeltItemIds[2] = 0;
                source.Placement = ItemPlacementKind.WorldShore;
                source.HolderPlayerId = System.Guid.Empty;
            }

            var scope = new Scope(host.Database.WorldEpoch, bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId);
            var intent = new NativeWaterCommitWire.Intent(scope, actor.NetId, 20, sourceId, source.PrefabIndex, targetId, target.PrefabIndex);
            var proposal = new Proposal(scope, actor.NetId, 20,
                new Endpoint(sourceId, source.PrefabIndex, source.ItemRevision, source.Health),
                new Endpoint(targetId, target.PrefabIndex, target.ItemRevision, target.Health),
                NativeWaterWal.Capacity(target.PrefabIndex), interruptAfterFlush ? (float?)null : .8f);
            ScopedSend(host, actor.SessionId, NativeWaterCommitWire.Pack(intent), PeerExt.InteractiveChannel);
            wire.Sent.Clear();
            if (interruptAfterFlush)
                host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected termination after pair flush before apply");
            ScopedSend(host, leader.SessionId, NativeWaterCommitWire.Pack(proposal), PeerExt.InteractiveChannel);
            int sent = wire.Sent.Count(x => x.Msg is WorldAdminEnvelopeMsg env && NativeWaterCommitWire.TryCommit(env, out _));
            if (interruptAfterFlush)
                Assert(sent == 0 && host.RequiresStorageRecovery && source.Health == 2f && target.Health == initiallyInTarget,
                    "an uncertain flush exposes neither side and emits no confirmation");
            else
                Assert(sent == 2 && !host.RequiresStorageRecovery && host.Database.LastOperationId == checkpointOp + 1 &&
                    source.Health == 1f && target.Health == expectedInTarget,
                    "both peers get the pair only after one durable write");
            host.SimulateCrashDispose(); // No final checkpoint.
        }

        using var reload = new WorldServerHost(world, new CapturingTransport(), config);
        var from = reload.Database.Items[sourceId];
        var into = reload.Database.Items[targetId];
        Assert(reload.ReplayedWalRecords == 1 && reload.Database.LastOperationId == checkpointOp + 1 &&
            from.Health == (interruptAfterFlush ? 0f : 1f) && into.Health == (interruptAfterFlush ? 10f : 5f) &&
            from.Health + into.Health == (interruptAfterFlush ? 10f : 6f) &&
            from.Amount == 1 && into.Amount == 2 && into.ExtraValues[0] == 1.75f &&
            // Recovery then rehomes any offline hand to its last public support.
            into.Placement == ItemPlacementKind.WorldShore && from.Placement == ItemPlacementKind.WorldShore &&
            reload.Database.Players[holder].BeltItemIds[2] == 0,
            "replay restores both volumes, preserves contents, and clears a previous checkpoint's belt slot");
    }
}
