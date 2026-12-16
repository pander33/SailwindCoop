using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPendingDeckAuthority(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "pending-deck", UseRealStarterWorld = false, Port = 0, ShareMods = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "pending-deck"), transport, config);
        var id1 = IdentityCrypto.GenerateIdentity();
        var id2 = IdentityCrypto.GenerateIdentity();
        var vessel = host.Database.AddStarterVessel(101, new Vector3(20, 0, 15));
        var independent = host.Database.AddStarterVessel(101, new Vector3(30, 0, 25));
        foreach (var id in new[] { id1, id2 })
        {
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor", "");
            player.SupportKind = SupportAnchorKind.Vessel;
            player.SupportVesselId = vessel.VesselId;
            player.SupportBoatIndex = vessel.BoatIndex;
        }

        uint a = AuthenticateModClient(host, transport, 91, id1, "First", Array.Empty<ModRegistrationRecord>(), out var rejected);
        Assert(!rejected && a != 0, "first client missing");
        uint b = AuthenticateModClient(host, transport, 92, id2, "Second", Array.Empty<ModRegistrationRecord>(), out rejected);
        Assert(!rejected && b != 0, "second client missing");

        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.SimulatedBoatIndices.Contains(vessel.BoatIndex));
        Assert(bubble.SimulatedBoatIndices.Contains(independent.BoatIndex) &&
            (bubble.LeaderNetId == a || bubble.LeaderNetId == b), "test must have an unrelated boat in the same bubble");
        uint leader = bubble.LeaderNetId, prior = leader == a ? b : a;
        uint leaderSession = leader == a ? 91u : 92u, priorSession = leader == a ? 92u : 91u;
        Guid leaderProfile = leader == a ? id1.PlayerId : id2.PlayerId;
        // Hold fixtures only at this injected deterministic transfer boundary.
        // Admission, ordinary frames, checkpoints, receipts and manifests go through the real dispatcher.
        var deck = new ItemRecord
        {
            ItemId = 1001, PrefabIndex = 5, Placement = ItemPlacementKind.VesselDeck, VesselId = vessel.VesselId,
            LocalPos = new Vector3(1, 0, 2), LocalRot = Quaternion.identity, ItemRevision = 1, Amount = 2,
        };
        var nested = new ItemRecord
        {
            ItemId = 1002, PrefabIndex = 5, Placement = ItemPlacementKind.Container, ParentItemId = deck.ItemId,
            LocalPos = Vector3.zero, LocalRot = Quaternion.identity, ItemRevision = 1, Amount = 2,
        };
        var outside = new ItemRecord
        {
            ItemId = 1003, PrefabIndex = 5, Placement = ItemPlacementKind.WorldShore,
            LocalPos = vessel.RealPos, LocalRot = Quaternion.identity, ItemRevision = 1, Amount = 2,
        };
        var held = new ItemRecord
        {
            ItemId = 1004, PrefabIndex = 5, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = leaderProfile,
            LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = vessel.VesselId,
            LocalPos = vessel.RealPos, LocalRot = Quaternion.identity, ItemRevision = 1, Amount = 2,
        };
        foreach (var ir in new[] { deck, nested, outside, held }) host.Database.Items[ir.ItemId] = ir;

        var basePos = vessel.RealPos;
        var deckPos = deck.LocalPos;
        var movedPos = new Vector3(125, 25, 115);
        var transfer = host.Handovers.BeginHandover(vessel.BoatIndex, vessel.VesselId, bubble.BubbleId,
            bubble.BubbleEpoch, prior, leader, host.ClockMs);
        var commit = new VesselHandoverCommitMsg
        {
            BoatIndex = vessel.BoatIndex, NewEpoch = bubble.BubbleEpoch, HandoverId = transfer.HandoverId
        };
        SendModWireMsg(host, leaderSession, commit);
        Assert(host.Handovers.HasActiveHandover(vessel.BoatIndex), "early commit released the frozen deck");
        transport.Sent.Clear();

        ItemStateMsg State(ItemRecord item, ushort boat = 0, int crate = 0, uint holder = 0) => new ItemStateMsg
        {
            InstanceId = (int)item.ItemId, PrefabIndex = item.PrefabIndex, Sold = true, Amount = item.Amount,
            Revision = 2, Pos = movedPos, Rot = Quaternion.identity, CrateId = crate, HolderNetId = holder,
            Frame = boat == 0 ? CoordFrame.World : CoordFrame.Boat, BoatIndex = boat
        };
        // Same actor, current routing epoch: optimistic deck frames are normal
        // during reparent and apply on the committed route, not on this one.
        SendModWireMsg(host, leaderSession, State(deck));
        SendModWireMsg(host, leaderSession, State(nested));
        SendModWireMsg(host, leaderSession, State(outside, vessel.BoatIndex));
        SendModWireMsg(host, leaderSession, State(outside, crate: (int)deck.ItemId));
        SendModWireMsg(host, leaderSession, new FarBoatStateMsg
        {
            BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, RealPos = movedPos, Rot = Quaternion.identity
        });
        var cp = new BubbleCheckpointMsg
        {
            BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch,
            Tick = Math.Max(vessel.LastCheckpointTick, host.Database.ServerTick) + 1,
            Vessels = new[] {
                new VesselCheckpointDto { BoatIndex = vessel.BoatIndex, VesselId = vessel.VesselId,
                    Generation = vessel.Generation, RealPos = movedPos, Rot = Quaternion.identity },
                new VesselCheckpointDto { BoatIndex = independent.BoatIndex, VesselId = independent.VesselId,
                    Generation = independent.Generation, RealPos = new Vector3(31, 0, 25), Rot = Quaternion.identity }
            },
            SettledItems = new[] { new SettledItemPoseDto { ItemId = deck.ItemId, ItemRevision = 2,
                VesselId = vessel.VesselId, LocalPos = movedPos, LocalRot = Quaternion.identity } }
        };
        SendModWireMsg(host, leaderSession, cp);
        Assert(vessel.RealPos == basePos && deck.LocalPos == deckPos && deck.ItemRevision == 1 &&
            deck.Placement == ItemPlacementKind.VesselDeck && nested.ParentItemId == deck.ItemId &&
            outside.Placement == ItemPlacementKind.WorldShore &&
            independent.RealPos == new Vector3(31, 0, 25) &&
            !transport.Sent.Any(s => s.Msg is FarBoatStateMsg || s.Msg is ItemStateMsg),
            "pending state wrote/relayed the frozen deck or stopped unrelated boat updates");

        SendModWireMsg(host, leaderSession, State(outside));
        SendModWireMsg(host, leaderSession, State(held, holder: leader));
        Assert(outside.LocalPos == movedPos && held.HolderPlayerId == leaderProfile && held.ItemRevision == 2,
            "the fence affected shore/held items not attached to the deck");

        var snapshot = new VesselHandoverSnapshotMsg
        {
            HandoverId = transfer.HandoverId, NewEpoch = transfer.NewEpoch, BoatIndex = transfer.BoatIndices[0],
            Generation = vessel.Generation, Tick = cp.Tick, RealPos = basePos + Vector3.one, Rot = Quaternion.identity,
            LiveItems = new[] { new DeckItemPoseDto { ItemId = deck.ItemId, PrefabIndex = deck.PrefabIndex,
                ItemRevision = 2, LocalPos = deckPos + Vector3.one, LocalRot = Quaternion.identity } }
        };
        transport.Sent.Clear();
        SendModWireMsg(host, priorSession, snapshot);
        var offer = transport.Sent.Single(s => s.SessionId == leaderSession && s.Msg is VesselHandoverSnapshotMsg);
        Assert(((VesselHandoverSnapshotMsg)offer.Msg).LiveItems.Single().ItemId == deck.ItemId &&
            host.BuildVesselManifestExternal(vessel).DeckItems.Single(x => x.ItemId == deck.ItemId).LocalPos == deckPos &&
            vessel.RealPos == basePos && deck.LocalPos == deckPos, "staged transfer leaked into canonical manifest");
        var retry = host.Handovers.PollTimeouts(host.ClockMs + 4000, 1500, host.Database).Single();
        Assert(retry.Value.HandoverId == transfer.HandoverId && retry.Key == leader,
            "timeout dropped the server transfer instead of retrying it");
        SendModWireMsg(host, leaderSession, commit);
        Assert(!host.Handovers.HasActiveHandover(vessel.BoatIndex) &&
            transport.Sent.Any(s => s.SessionId == leaderSession && s.Msg is VesselHandoverCommitMsg ack &&
                ack.HandoverId == transfer.HandoverId) &&
            vessel.RealPos == snapshot.RealPos && deck.LocalPos == deckPos + Vector3.one && deck.ItemRevision == 2,
            "commit did not atomically release and promote the staged pose, or did not echo to new leader");
        SendModWireMsg(host, leaderSession, State(deck));
        Assert(deck.Placement == ItemPlacementKind.WorldShore && deck.LocalPos == movedPos,
            "ordinary updates are still fenced after commit");

        var verification = host.Handovers.BeginHandover(vessel.BoatIndex, vessel.VesselId, bubble.BubbleId,
            bubble.BubbleEpoch, prior, leader, host.ClockMs);
        snapshot.HandoverId = verification.HandoverId;
        snapshot.LiveItems = Array.Empty<DeckItemPoseDto>();
        SendModWireMsg(host, priorSession, snapshot);
        // A superseding local canonical write invalidates a previously
        // offered pose. The stale confirmation must not grant authority.
        vessel.LastCheckpointTick = snapshot.Tick + 1;
        commit.HandoverId = verification.HandoverId;
        transport.Sent.Clear();
        SendModWireMsg(host, leaderSession, commit);
        Assert(host.Handovers.TryGetActive(vessel.BoatIndex, out var updated) &&
            updated.HandoverId != verification.HandoverId &&
            !transport.Sent.Any(s => s.Msg is VesselHandoverCommitMsg),
            "stale accepted pose released the deck without a new canonical offer");
    }
}
