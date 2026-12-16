using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestLooseItemPoseOrder(string temp)
    {
        var cfg = new ServerConfig { WorldId = "loose-anchor-order", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(temp, "loose-anchor-order"), tx, cfg);
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        uint first = AuthenticateModClient(host, tx, 80, a, "A", null, out bool rejected);
        Assert(!rejected, "first observer joined");
        uint second = AuthenticateModClient(host, tx, 81, b, "B", null, out rejected);
        Assert(!rejected, "second observer joined");
        Vector3 shore = host.Database.DefaultSpawnPos;
        SendModWireMsg(host, 80, new PlayerStateMsg { NetId = first, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        SendModWireMsg(host, 81, new PlayerStateMsg { NetId = second, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(first) && x.MemberNetIds.Contains(second));
        uint leader = bubble.LeaderNetId == first ? 80u : 81u;
        uint observer = leader == 80 ? 81u : 80u;
        Assert(bubble.LeaderNetId != 0, "active leader");
        var boat = host.Database.Vessels.Values.First(v => bubble.SimulatedBoatIndices.Contains(v.BoatIndex));

        int id = (int)host.Database.AllocateItemId();
        SendModWireMsg(host, leader, new SpawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id,
            PrefabIndex = 53, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = shore,
            Rot = Quaternion.identity, Sold = true, Amount = 1, Health = 100, MissionIndex = -1,
            CargoPort = -1, InventorySlot = -1 });
        var item = host.Database.Items[(uint)id];

        ItemStateMsg Pose(bool deck, long tick) => new ItemStateMsg
        {
            InstanceId = id, PrefabIndex = 53, Frame = deck ? CoordFrame.Boat : CoordFrame.World,
            BoatIndex = deck ? boat.BoatIndex : ushort.MaxValue,
            Pos = deck ? new Vector3(1, 2, 1) : shore, Rot = Quaternion.identity,
            Tick = tick, PoseTick = long.MinValue, Revision = 5, Sold = true, Amount = 1, Health = 100,
            CargoPort = -1, InventorySlot = -1
        };
        void Deliver(ItemStateMsg packet, DeliveryMethod method)
        {
            var w = new NetDataWriter();
            packet.Serialize(w);
            host.OnPacketReceived(leader, PeerExt.ChannelFor(packet.Type), method, packet.Type, new ArraySegment<byte>(w.CopyData()));
        }
        Deliver(Pose(true, 100), DeliveryMethod.ReliableOrdered);
        Assert(item.Placement == ItemPlacementKind.VesselDeck && item.VesselId == boat.VesselId,
            "original vessel anchor applied");
        Deliver(Pose(false, 120), DeliveryMethod.ReliableOrdered);
        Assert(item.Placement == ItemPlacementKind.WorldShore && item.VesselId == Guid.Empty,
            "newer reliable shore state applies with unchanged semantic revision");

        // A fast moving sample can overtake or lag the reliable resting transition.
        tx.Sent.Clear();
        Deliver(Pose(true, 110), DeliveryMethod.Unreliable);
        Assert(item.Placement == ItemPlacementKind.WorldShore && item.LastConfirmedVesselId == Guid.Empty &&
            item.LastConfirmedKind == SupportAnchorKind.Shore &&
            !tx.Sent.Any(s=>s.SessionId==observer && s.Msg is ItemStateMsg m && m.InstanceId == id),
            "late same-revision motion may not restore a previous anchor or reach observers");

        Deliver(Pose(true, 121), DeliveryMethod.Unreliable);
        Assert(item.Placement == ItemPlacementKind.VesselDeck && item.VesselId == boat.VesselId,
            "legitimate same-revision movement in the active lease still works");

        tx.Sent.Clear();
        var delayed = Pose(false, 120);
        var deckPos = item.LocalPos;
        Deliver(delayed, DeliveryMethod.ReliableOrdered);
        Assert(item.Placement == ItemPlacementKind.VesselDeck && item.VesselId == boat.VesselId &&
            item.LastConfirmedVesselId == boat.VesselId && item.LocalPos == deckPos && item.LastConfirmedPos == deckPos &&
            !tx.Sent.Any(s => s.SessionId == observer && s.Msg is ItemStateMsg m && m.InstanceId == id),
            "reliable settle may not rewind newer unreliable deck motion or its recovery anchor");
        delayed.Requester = leader == 80 ? second : first;
        delayed.RequestId = 42;
        Deliver(delayed, DeliveryMethod.ReliableOrdered);
        Assert(item.Placement == ItemPlacementKind.VesselDeck && item.LocalPos == deckPos &&
            tx.Sent.Any(s => s.SessionId == observer && s.Msg is ItemStateMsg m && m.InstanceId == id &&
                m.RequestId == 42 && m.Requester == delayed.Requester && m.Frame == CoordFrame.Boat &&
                m.BoatIndex == boat.BoatIndex && m.SampleTick == 121 && (m.Pos - Pose(true, 121).Pos).sqrMagnitude < 0.0001f),
            "late correlated acknowledgement carries the current pose, never the outdated shore position");

        var checkpointPos = deckPos + new Vector3(1, 0, 0);
        var checkpoint = new BubbleCheckpointMsg
        {
            BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch, Tick = 120,
            SettledItems = new[] { new SettledItemPoseDto { ItemId = (uint)id, ItemRevision = 5,
                VesselId = boat.VesselId, LocalPos = checkpointPos, LocalRot = Quaternion.identity, Amount = 1, Health = 100 } }
        };
        SendModWireMsg(host, leader, checkpoint);
        Assert(item.LocalPos == deckPos && item.LastConfirmedPos == deckPos,
            "old checkpoint cannot rewind the newer live pose");
        checkpoint.Tick = 130;
        SendModWireMsg(host, leader, checkpoint);
        Assert(item.LocalPos == checkpointPos, "newer settled checkpoint accepted");
        Deliver(Pose(false, 128), DeliveryMethod.ReliableOrdered);
        Assert(item.LocalPos == checkpointPos && item.LastConfirmedPos == checkpointPos &&
            item.VesselId == boat.VesselId, "older motion cannot undo a newer settled checkpoint");

        // A new bubble authority lease must establish its own loose stream base.
        bubble.BubbleEpoch++;
        Deliver(Pose(false, 60), DeliveryMethod.ReliableOrdered);
        Assert(item.Placement == ItemPlacementKind.WorldShore && item.VesselId == Guid.Empty,
            "new authority epoch does not inherit the previous stream high-water mark");

        // Holder ticks are generated by another peer. Its historical sample
        // belongs to the client's held-pose interpolation, not the loose stream.
        var held = Pose(false, 125);
        held.HolderNetId = leader == 80 ? second : first;
        held.PoseTick = 10;
        held.Revision = 6;
        Deliver(held, DeliveryMethod.ReliableOrdered);
        Assert(item.Placement == ItemPlacementKind.PlayerHand &&
            item.HolderPlayerId == (leader == 80 ? b.PlayerId : a.PlayerId),
            "historical holder sample is not compared with loose-pose order");
        tx.Sent.Clear();
        held.Tick = 126;
        held.PoseTick = 9;
        Deliver(held, DeliveryMethod.Unreliable);
        Assert(tx.Sent.Any(s=>s.SessionId==observer && s.Msg is ItemStateMsg m && m.InstanceId == id),
            "held interpolation still receives historical holder samples");

        Guid holderId = item.HolderPlayerId;
        item.AccessMode = ItemAccessMode.Personal;
        item.OwnerPlayerId = leader == 80 ? a.PlayerId : b.PlayerId;
        held.InventorySlot = 1;
        held.Revision++;
        Deliver(held, DeliveryMethod.ReliableOrdered);
        Assert(item.Placement == ItemPlacementKind.PlayerBelt, "another player's item can enter the belt");
        held.InventorySlot = -1;
        held.Revision++;
        held.Pos = shore + new Vector3(0, 1.5f, 0);
        Deliver(held, DeliveryMethod.ReliableOrdered);
        Assert(item.Placement == ItemPlacementKind.PlayerHand, "belt withdrawal restores custody");
        var snapshot = new WorldDatabase();
        snapshot.LoadWorldState(host.Database.SerializeWorldState());
        var released = snapshot.ReleaseDisconnectedPlayerHands(holderId).Single(x => x.ItemId == (uint)id);
        Assert(released.Placement == ItemPlacementKind.WorldShore && released.LocalPos == shore &&
            released.OwnerPlayerId == item.OwnerPlayerId && released.SceneKey == "" &&
            released.LastConfirmedPos == shore && released.HolderPlayerId == Guid.Empty,
            "withdrawal followed by restart and disconnect restores original shore support, not hand height");

        held.InventorySlot = 1;
        held.Revision++;
        Deliver(held, DeliveryMethod.ReliableOrdered);
        var feet = new Vector3(1, 0, 1);
        SendModWireMsg(host, observer, new PlayerStateMsg { NetId = held.HolderNetId, Frame = CoordFrame.Boat,
            BoatIndex = boat.BoatIndex, Pos = feet, Rot = Quaternion.identity });
        held.InventorySlot = -1;
        held.Frame = CoordFrame.Boat;
        held.BoatIndex = boat.BoatIndex;
        held.Pos = feet + new Vector3(0, 1.5f, 0);
        held.Revision++;
        Deliver(held, DeliveryMethod.ReliableOrdered);
        WorldPortCatalog.ConvertHullLocalToBodyLocal(boat.PrefabIndex, feet, Quaternion.identity, out var body, out _);
        released = host.Database.ReleaseDisconnectedPlayerHands(holderId).Single(x => x.ItemId == (uint)id);
        Assert(released.Placement == ItemPlacementKind.VesselDeck && released.VesselId == boat.VesselId &&
            released.LocalPos == body && released.LastConfirmedPos == body && released.HolderPlayerId == Guid.Empty,
            "belt transfer across supports uses the holder's body-local support, not old shore or hand height");

        int fresh = (int)host.Database.AllocateItemId();
        SendModWireMsg(host, leader, new SpawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = fresh,
            PrefabIndex = 53, Frame = CoordFrame.Boat, BoatIndex = boat.BoatIndex, Pos = held.Pos,
            HolderNetId = held.HolderNetId, Rot = Quaternion.identity, Sold = true, Amount = 1, Health = 100,
            MissionIndex = -1, CargoPort = -1, InventorySlot = -1 });
        released = host.Database.ReleaseDisconnectedPlayerHands(holderId).Single(x => x.ItemId == (uint)fresh);
        Assert(released.VesselId == boat.VesselId && released.LocalPos == body,
            "a held spawn is recoverable even before the first state arrives");
    }
}
