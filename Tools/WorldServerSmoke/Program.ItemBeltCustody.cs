using System;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void AuditSaleOnlyItemOwnership()
    {
        Guid ownerId = Guid.NewGuid(), carrierId = Guid.NewGuid();
        var db = new WorldDatabase();
        var owner = new PlayerRecord { PlayerId = ownerId, CrewId = Guid.NewGuid() };
        var carrier = new PlayerRecord { PlayerId = carrierId, CrewId = Guid.NewGuid() };
        db.Players[ownerId] = owner;
        db.Players[carrierId] = carrier;
        var item = new ItemRecord
        {
            ItemId = 41u, PrefabIndex = 19, ItemRevision = 24u, HolderPlayerId = carrierId,
            Placement = ItemPlacementKind.PlayerHand, OwnerPlayerId = ownerId, AccessMode = ItemAccessMode.Personal
        };
        db.Items[item.ItemId] = item;
        Assert(!WorldServerHost.TrySetBeltPlacement(db, item, ownerId, 0, allowLooseLeader: false),
            "Economic owner cannot claim an item in another player's hand");
        Assert(WorldServerHost.TrySetBeltPlacement(db, item, carrierId, 0, allowLooseLeader: false) &&
            item.ItemId == 41u && item.OwnerPlayerId == ownerId && item.Placement == ItemPlacementKind.PlayerBelt &&
            item.HolderPlayerId == carrierId && carrier.BeltItemIds[0] == item.ItemId && item.ItemRevision == 24u,
            "The carrier can belt another player's item without changing economics or identity");
        var second = new ItemRecord
        {
            ItemId = 42u, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = carrierId,
        };
        db.Items[second.ItemId] = second;
        Assert(!WorldServerHost.TrySetBeltPlacement(db, second, carrierId, 0, allowLooseLeader: false) &&
            second.Placement == ItemPlacementKind.PlayerHand && carrier.BeltItemIds[0] == item.ItemId,
            "A full slot must not be overwritten");
        Assert(WorldServerHost.TrySetBeltPlacement(db, item, carrierId, 1, allowLooseLeader: false) &&
            carrier.BeltItemIds[0] == 0u && carrier.BeltItemIds[1] == item.ItemId, "Moving slots cannot duplicate belt references");

        var released = db.ReleaseDisconnectedPlayerHands(carrierId);
        Assert(released.Count == 1 && released[0].ItemId == second.ItemId &&
            item.Placement == ItemPlacementKind.PlayerBelt && carrier.BeltItemIds[1] == item.ItemId,
            "Ordinary disconnect releases only the hand-held item, not the belt item");

        var reloaded = new WorldDatabase();
        reloaded.LoadWorldState(db.SerializeWorldState());
        reloaded.LoadProfiles(db.SerializeProfiles(Array.Empty<OperationReceiptRecord>()));
        var recovered = reloaded.Items[item.ItemId];
        Assert(recovered.OwnerPlayerId == ownerId && recovered.HolderPlayerId == carrierId &&
            recovered.Placement == ItemPlacementKind.PlayerBelt && recovered.SlotKey == 1 &&
            reloaded.Players[carrierId].BeltItemIds[1] == item.ItemId, "Owner and holder survive the world roundtrip");
        var ownJoin = JoinBootstrapCodec.Decode(reloaded.BuildJoinBootstrapRaw(carrierId, 0));
        var otherJoin = JoinBootstrapCodec.Decode(reloaded.BuildJoinBootstrapRaw(ownerId, 0));
        Assert(ownJoin.Items.Count(x => x.ItemId == item.ItemId) == 1 &&
            !otherJoin.Items.Any(x => x.ItemId == item.ItemId), "Only the holder receives the stored item on rejoin");
        Assert(!WorldServerHost.CanWithdrawBelt(recovered, carrierId, recovered.ItemRevision) &&
            !WorldServerHost.CanWithdrawBelt(recovered, ownerId, recovered.ItemRevision + 1u) &&
            WorldServerHost.CanWithdrawBelt(recovered, carrierId, recovered.ItemRevision + 1u),
            "Only a newer revision from the restored belt's current holder can withdraw");
        Assert(!ItemAccessPolicyEngine.CanSellCargo(reloaded, ItemOwnershipPolicy.CoopProtected, carrier, recovered) &&
            ItemAccessPolicyEngine.CanSellCargo(reloaded, ItemOwnershipPolicy.CoopProtected, owner, recovered),
            "Belt custody cannot launder the market owner");
        Assert(!new ItemRequestMsg { Action = ItemAction.Consume }.IsPhysicalConsumption &&
            new ItemRequestMsg { Action = ItemAction.Consume, IsInteraction = true, RequestId = 1u }.IsPhysicalConsumption,
            "Held food/hook use is not the legacy sale/removal request");
    }
}
