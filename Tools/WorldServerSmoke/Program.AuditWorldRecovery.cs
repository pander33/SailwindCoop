using System;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void AuditWorldRecovery()
    {
        Guid owner = Guid.NewGuid(), missing = Guid.NewGuid();
        var db = new WorldDatabase { DefaultSpawnPos = new Vector3(100, 8, 40) };
        var ship = new VesselRecord
        {
            VesselId = Guid.NewGuid(), BoatIndex = 21, IsStored = true,
            RealPos = new Vector3(17, 1, 21), Rot = new Quaternion(0, 1, 0, 0)
        };
        db.Vessels[ship.VesselId] = ship;
        db.VesselByBoatIndex[ship.BoatIndex] = ship.VesselId;
        var held = new ItemRecord
        {
            ItemId = 90, PrefabIndex = 55, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = owner,
            LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = ship.VesselId,
            LastConfirmedPos = new Vector3(1, 2, 3), ItemRevision = 4
        };
        db.Items[held.ItemId] = held;
        db.Players[owner] = new PlayerRecord { PlayerId = owner, SupportPos = db.DefaultSpawnPos };
        ItemRecord exported = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(Guid.Empty, 0, true)).Items.Single();
        ItemRecord ownedExport = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(owner, 0, true)).Items.Single();
        ItemRecord reconnect = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(owner, 0)).Items.Single();
        Assert(reconnect.Placement == ItemPlacementKind.PlayerHand && reconnect.HolderPlayerId == owner,
            "ordinary reconnect did not preserve the owner's hand");
        Assert(held.Placement == ItemPlacementKind.PlayerHand && held.HolderPlayerId == owner &&
            held.LastConfirmedVesselId == ship.VesselId && held.ItemRevision == 4, "export mutated live hand");
        ItemRecord released = db.ReleaseDisconnectedPlayerHands(owner).Single();
        Assert(released.ItemRevision == 5 && db.ReleaseDisconnectedPlayerHands(owner).Count == 0,
            "release must be idempotent");
        foreach (var item in new[] { exported, ownedExport, released })
            Assert(item.Placement == ItemPlacementKind.WorldShore && item.VesselId == Guid.Empty &&
                item.HolderPlayerId == Guid.Empty && item.LastConfirmedKind == SupportAnchorKind.Shore &&
                item.LastConfirmedVesselId == Guid.Empty && item.LocalPos == new Vector3(16, 3, 18) &&
                item.LastConfirmedPos == item.LocalPos && Math.Abs(item.LocalRot.y - 1f) < 0.0001f,
                "stored deck position or rotation not transformed to real space");

        held.Placement = ItemPlacementKind.PlayerHand;
        held.HolderPlayerId = owner;
        held.LastConfirmedKind = SupportAnchorKind.Vessel;
        held.LastConfirmedVesselId = missing;
        Assert(db.ReleaseDisconnectedPlayerHands(owner).Single().LocalPos == db.DefaultSpawnPos,
            "missing vessel must recover at known world spawn");
        held.Placement = ItemPlacementKind.PlayerHand;
        held.HolderPlayerId = owner;
        held.LastConfirmedPos = Vector3.zero;
        Assert(db.ReleaseDisconnectedPlayerHands(owner).Single().LocalPos == Vector3.zero,
            "a legitimate world origin must remain valid");

        ship.IsStored = false;
        held.Placement = ItemPlacementKind.VesselDeck;
        held.VesselId = ship.VesselId;
        var nested = held.Clone();
        nested.ItemId = 91;
        nested.Placement = ItemPlacementKind.Container;
        nested.ParentItemId = held.ItemId;
        db.Items[nested.ItemId] = nested;
        VesselHandoverSnapshotMsg RoundTrip(VesselHandoverSnapshotMsg snapshot)
        {
            var reader = new NetDataReader(Protocol.Write(snapshot).CopyData());
            var decoded = Protocol.ReadBody((MsgType)reader.GetByte(), reader) as VesselHandoverSnapshotMsg;
            Assert(decoded != null && reader.AvailableBytes == 0, "handover wire round-trip failed");
            return decoded;
        }

        var coordinator = new HandoverCoordinator();
        var cold = new PendingHandover { BoatIndex = ship.BoatIndex, HandoverId = 1, NewEpoch = 2 };
        float oldWater = ship.WaterLevel;
        var oldRot = ship.Rot;
        var tilted = new Quaternion(0.15f, 0.25f, 0.05f, 0.9552487f);
        ship.WaterLevel = 1f;
        ship.Rot = tilted;
        var wreck = RoundTrip(HandoverCoordinator.SynthesizeFromDatabase(cold, db));
        Assert(wreck.Sunk && wreck.SunkTime == 1f && wreck.WaterIntakeChunk == 0f &&
               Math.Abs(wreck.SinkRotation.x - tilted.x) < 1e-5f && Math.Abs(wreck.SinkRotation.w - tilted.w) < 1e-5f,
            "cold wreck replays sinking or lost sink rotation");
        ship.Rot = new Quaternion(0f, 0f, 0f, 0f);
        var zeroRotWreck = RoundTrip(HandoverCoordinator.SynthesizeFromDatabase(cold, db));
        Assert(zeroRotWreck.Sunk && zeroRotWreck.SinkRotation == Quaternion.identity,
            "cold wreck with degenerate DB rotation must fall back to identity sink rotation");
        ship.Rot = oldRot;
        ship.WaterLevel = .9999f;
        var afloat = RoundTrip(HandoverCoordinator.SynthesizeFromDatabase(cold, db));
        Assert(!afloat.Sunk && afloat.SunkTime == 0f && afloat.SinkRotation == Quaternion.identity,
            "cold takeover sank a nearly full hull");
        ship.WaterLevel = oldWater;
        var freeze = coordinator.BeginHandover(ship.BoatIndex, ship.VesselId, 1, 2, 10, 11, 0);
        var transfer = RoundTrip(HandoverCoordinator.SynthesizeFromDatabase(new PendingHandover
        {
            BoatIndex = ship.BoatIndex, HandoverId = freeze.HandoverId, NewEpoch = freeze.NewEpoch,
        }, db));
        transfer.WaterIntakeChunk = .625f;
        transfer.Sunk = true;
        transfer.Damage.WaterLevel = 1f;
        transfer.SunkTime = .25f;
        transfer.SinkRotation = tilted;
        Assert(coordinator.OnSnapshotReceived(10, RoundTrip(transfer), 100, out uint recipient, out var forwarded) &&
               forwarded.WaterIntakeChunk == .625f && forwarded.Sunk && forwarded.SunkTime == .25f &&
               Math.Abs(forwarded.SinkRotation.x - tilted.x) < 1e-5f && Math.Abs(forwarded.SinkRotation.w - tilted.w) < 1e-5f &&
               recipient == 11 && forwarded.LiveItems.Single().ItemId == held.ItemId &&
               forwarded.LiveItems[0].ItemRevision == held.ItemRevision && forwarded.LiveItems[0].LocalPos == held.LocalPos,
            "handover must forward the loose pose, not nested cargo, before commit");
        Assert(coordinator.OnCommitReceived(11, new VesselHandoverCommitMsg
        {
            BoatIndex = ship.BoatIndex, HandoverId = freeze.HandoverId, NewEpoch = freeze.NewEpoch,
        }, out _) && coordinator.ActiveCount == 0, "cargo handover did not complete");

        // Insert in reverse order to ensure the fallback limit does not depend on dictionary order.
        const int cap = VesselHandoverSnapshotMsg.MaxLiveItems;
        for (int i = cap; i >= 1; i--)
        {
            var deck = held.Clone();
            deck.ItemId = (uint)(100 + i);
            db.Items.Add(deck.ItemId, deck);
        }
        coordinator.BeginHandover(ship.BoatIndex, ship.VesselId, 1, 3, 11, 12, 1000);
        var fallback = coordinator.PollTimeouts(2500, 1500, db).Single();
        var poses = RoundTrip(fallback.Value).LiveItems;
        Assert(fallback.Key == 12 && poses.Length == cap && poses[0].ItemId == held.ItemId &&
               poses.Skip(1).Select(p => p.ItemId).SequenceEqual(Enumerable.Range(101, cap - 1).Select(i => (uint)i)) &&
               db.Items.Count == cap + 2 && db.Items[100 + cap].Placement == ItemPlacementKind.VesselDeck &&
               db.Items[nested.ItemId].ParentItemId == held.ItemId,
            "failover must cap poses deterministically without detaching or removing cargo");

        Assert(VesselSpawnService.TryGetSurveyedAnchorage(0, out var anchorage) &&
            anchorage.BaseDist == 40f && anchorage.ColOffsets != null &&
            anchorage.ColOffsets.SequenceEqual(new float[] { 0, -28, 28, 56 }), "catalogue lost anchorage geometry");
        anchorage.ColOffsets[0] = 9;
        Assert(VesselSpawnService.TryGetSurveyedAnchorage(0, out var copy) && copy.ColOffsets[0] == 0,
            "public anchorage aliases survey data");
    }
}
