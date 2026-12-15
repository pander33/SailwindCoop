using System;
using System.Linq;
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
        var transfer = HandoverCoordinator.SynthesizeFromDatabase(new PendingHandover { BoatIndex = ship.BoatIndex }, db);
        Assert(transfer.LiveItems.Single().ItemId == held.ItemId, "handover changed deck membership");

        Assert(VesselSpawnService.TryGetSurveyedAnchorage(0, out var anchorage) &&
            anchorage.BaseDist == 40f && anchorage.ColOffsets != null &&
            anchorage.ColOffsets.SequenceEqual(new float[] { 0, -28, 28, 56 }), "catalogue lost anchorage geometry");
        anchorage.ColOffsets[0] = 9;
        Assert(VesselSpawnService.TryGetSurveyedAnchorage(0, out var copy) && copy.ColOffsets[0] == 0,
            "public anchorage aliases survey data");
    }
}
