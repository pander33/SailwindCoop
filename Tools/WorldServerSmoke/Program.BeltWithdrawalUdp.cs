using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestBeltWithdrawalUdp(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "belt-freeze", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        using var transport = new LiteNetLibWorldTransport(10, 10000);
        Assert(transport.Start("127.0.0.1", 0, 16), "belt UDP bind failed");
        using var host = new WorldServerHost(Path.Combine(tempRoot, "belt-freeze"), transport, cfg);
        using var first = new TestUdpClient();
        using var second = new TestUdpClient();
        var vessel = host.Database.AddStarterVessel(101, new Vector3(20, 0, 15));
        foreach (var client in new[] { first, second })
        {
            var owner = host.Database.GetOrCreatePlayer(client.Identity.PlayerId, "Sailor", "");
            owner.HasCompletedInitialSpawn = true;
            owner.SupportKind = SupportAnchorKind.Vessel;
            owner.SupportVesselId = vessel.VesselId;
            owner.SupportBoatIndex = vessel.BoatIndex;
        }

        void Wait(Func<bool> done, string reason)
        {
            try { PumpUntilAll(done, 5000, host, first, second); }
            catch (Exception ex) { throw new Exception("Belt UDP: " + reason, ex); }
        }
        JoinReturningClient(host, transport.BoundPort, cfg, first, "First");
        PumpUntilAll(() => host.PlayingCount == 1, 5000, host, first);
        JoinReturningClient(host, transport.BoundPort, cfg, second, "Second", first);
        Wait(() => host.PlayingCount == 2 && first.LeaderNetId != 0 && first.LeaderNetId == second.LeaderNetId,
            "both peers must join the same bubble");
        CompleteFixtureStarterHandover(host, vessel.BoatIndex, first, second);

        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.SimulatedBoatIndices.Contains(vessel.BoatIndex));
        var leader = first.AssignedNetId == bubble.LeaderNetId ? first : second;
        var member = leader == first ? second : first;
        var session = host.SessionsByNetIdInternal[member.AssignedNetId];
        Assert(session.AboardBoatIndex == vessel.BoatIndex, "member did not return to the expected vessel");
        var player = host.Database.Players[member.Identity.PlayerId];
        var item = new ItemRecord
        {
            ItemId = 8811, PrefabIndex = 161, ItemRevision = 43, Placement = ItemPlacementKind.PlayerBelt,
            HolderPlayerId = member.Identity.PlayerId, SlotKey = 2, IsSold = true,
        };
        player.BeltItemIds[item.SlotKey] = item.ItemId;
        host.Database.Items[item.ItemId] = item;

        PendingHandover Offer()
        {
            var t = host.Handovers.BeginHandover(vessel.BoatIndex, vessel.VesselId, bubble.BubbleId,
                bubble.BubbleEpoch, 0, leader.AssignedNetId, host.ClockMs - 2000);
            Wait(() => leader.ReceivedAll.OfType<VesselHandoverSnapshotMsg>().Any(m => m.HandoverId == t.HandoverId),
                "leader did not receive pending offer");
            Assert(host.Handovers.TryGetActive(vessel.BoatIndex, out var transfer) && transfer.HandoverId == t.HandoverId,
                "handshake must have exactly the expected active proposal");
            return transfer;
        }
        void Commit(PendingHandover t)
        {
            leader.Send(new VesselHandoverCommitMsg { HandoverId = t.HandoverId, NewEpoch = t.NewEpoch,
                BoatIndex = t.BoatIndex, EngagedAtTick = host.Database.ServerTick });
            Wait(() => leader.ReceivedAll.OfType<VesselHandoverCommitMsg>().Any(m => m.HandoverId == t.HandoverId),
                "leader did not receive server commit");
        }
        void Send(ItemAction action, uint request, int id = 8811, uint revision = 0)
        {
            member.Send(new ItemRequestMsg
            {
                Action = action, RequestId = request, KnownRevision = revision, IsInteraction = true, Sold = true,
                InstanceId = id, PrefabIndex = item.PrefabIndex, Tick = host.Database.ServerTick,
                Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex, InventorySlot = -1,
                Pos = new Vector3(1, 2, 3), Rot = Quaternion.identity,
            });
        }
        int Count() => leader.StampedEnvelopes.Count(e => e.InnerMsgType == MsgType.ItemRequest);
        int Restores() => leader.ReceivedAll.OfType<SpawnObjectMsg>().Count(m => m.InstanceId == (int)item.ItemId);

        var stale = Offer();
        Send(ItemAction.Inventory, 1);
        Send(ItemAction.Pickup, 2);
        Wait(() => session.BeltWithdrawal?.Pickup != null, "inventory and pickup were not held together");
        Send(ItemAction.Pickup, 3, 8812);
        Wait(() => session.BeltWithdrawal == null, "another pickup must cancel the sequence");
        Send(ItemAction.Drop, 4);
        Send(ItemAction.Inventory, 5, revision: item.ItemRevision);
        Send(ItemAction.Pickup, 6);
        Send(ItemAction.Drop, 7);
        Wait(() => session.BeltWithdrawal?.Drop != null, "a new valid chain should replace the cancelled one");
        var q = session.BeltWithdrawal;
        Assert(!q.IsCurrent(session, q.Started + 3000), "the first deadline must not be extended by drop");
        session.SubscriptionId++;
        Assert(!q.IsCurrent(session, q.Started), "new bootstrap subscription must invalidate old requests");
        session.SubscriptionId--;
        session.ScopedResnapshotSent = true;
        Assert(!q.IsCurrent(session, q.Started), "a resnapshot must invalidate pending withdrawal");
        session.ScopedResnapshotSent = false;
        item.Placement = ItemPlacementKind.Tombstone;
        Assert(!q.Matches(stale, vessel, item), "retired items cannot be revived");
        item.Placement = ItemPlacementKind.PlayerBelt;
        vessel.Generation++;
        Assert(!q.Matches(stale, vessel, item), "new hull generation must invalidate pending withdrawal");
        vessel.Generation--;
        item.ItemRevision++;
        Commit(stale);
        Assert(session.BeltWithdrawal == null && Count() == 0 && Restores() == 0, "superseded belt state leaked a deferred action");

        var current = Offer();
        Send(ItemAction.Inventory, 8);
        Send(ItemAction.Pickup, 9);
        Send(ItemAction.Drop, 10);
        Wait(() => session.BeltWithdrawal?.Drop != null, "fresh chain missing");
        Assert(Count() == 0 && Restores() == 0 && item.Placement == ItemPlacementKind.PlayerBelt,
            "an unconfirmed takeover must neither relay nor apply a withdrawal");
        Commit(current);
        Wait(() => Count() >= 3, "committed lease did not replay the exact chain");
        var relayed = leader.StampedEnvelopes.Where(e => e.InnerMsgType == MsgType.ItemRequest).ToArray();
        int commitIndex = leader.ReceivedAll.FindIndex(m => m is VesselHandoverCommitMsg c && c.HandoverId == current.HandoverId);
        int spawnIndex = leader.ReceivedAll.FindIndex(m => m is SpawnObjectMsg s && s.InstanceId == (int)item.ItemId);
        Assert(session.BeltWithdrawal == null && Count() == 3 && Restores() == 1 && commitIndex >= 0 &&
            spawnIndex > commitIndex && leader.ReceivedAll.IndexOf(relayed[0]) > spawnIndex,
            "commit, direct replica and original requests must arrive exactly once in order");
        var actions = new[] { ItemAction.Inventory, ItemAction.Pickup, ItemAction.Drop };
        for (int index = 0; index < actions.Length; index++)
        {
            var e = relayed[index];
            var m = (ItemRequestMsg)Protocol.ReadBody(e.InnerMsgType, new NetDataReader(e.InnerPayload));
            Assert(e.TrueSenderNetId == member.AssignedNetId && e.BubbleEpoch == current.NewEpoch &&
                m.InstanceId == item.ItemId && m.Action == actions[index] && m.RequestId == 8u + index,
                "original action, request, holder and epoch must survive deferral");
        }
        Assert(item.Placement == ItemPlacementKind.PlayerBelt && player.BeltItemIds[2] == item.ItemId,
            "relaying a request alone grants no persistent state change");
        void Reply(uint requestId, uint revision, uint holder)
        {
            leader.Send(new ItemStateMsg
            {
                InstanceId = (int)item.ItemId, PrefabIndex = item.PrefabIndex, Sold = true,
                Revision = revision, HolderNetId = holder, RequestId = requestId, Requester = member.AssignedNetId,
                Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex, Pos = new Vector3(1, 2, 3), Rot = Quaternion.identity,
                InventorySlot = -1, Amount = 1, Health = 100,
            });
        }
        Reply(8, 45, member.AssignedNetId);
        Wait(() => item.Placement == ItemPlacementKind.PlayerHand, "authorized response did not withdraw the item");
        Assert(item.HolderPlayerId == player.PlayerId && player.BeltItemIds[2] == 0,
            "holder and slot disagree after leader accepted withdrawal");
        Reply(9, 46, member.AssignedNetId);
        Reply(10, 47, 0);
        Wait(() => item.Placement == ItemPlacementKind.VesselDeck && item.ItemRevision == 47 &&
            member.ReceivedAll.OfType<ItemStateMsg>().Any(m => m.InstanceId == item.ItemId && m.RequestId == 10),
            "authoritative drop was not persisted and echoed to the original requester");
        Assert(item.HolderPlayerId == Guid.Empty && item.VesselId == vessel.VesselId && player.BeltItemIds[2] == 0,
            "drop must release the correct holder and leave the slot empty");
        Console.WriteLine("PASS Dedicated loopback UDP belt withdrawal across takeover, unrelated pickup and stale revision");
    }
}
