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
    private static void TestLeaderlessShoreWitness()
    {
        var w = new SailwindCoop.Sync.ShoreDropWitness();
        object entry = new object(), link = new object();
        var original = new ItemRequestMsg { Action = ItemAction.Drop, IsInteraction = true, RequestId = 29,
            KnownRevision = 2, InstanceId = 320, PrefabIndex = 91, Tick = 61, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = new Vector3(12,2,-51), Rot = Quaternion.identity, Sold = true };
        ItemRequestMsg Receipt()
        {
            var bytes = new NetDataWriter(); original.Serialize(bytes);
            return (ItemRequestMsg)Protocol.ReadBody(MsgType.ItemRequest, new NetDataReader(bytes.CopyData()));
        }
        void Record(bool leaderless = true)
        {
            w.Remember(original, entry, link, 2, 4, 17, leaderless, 10.1f);
            if (!leaderless) w.Assigned(4, 18, 0);
            w.Assigned(4, leaderless ? 18u : 19u, 2);
        }
        ItemRequestMsg Take(ItemRequestMsg ack, uint epoch = 18, uint request = 29, bool released = true,
            float now = 11f, object item = null, object session = null) =>
            w.Take(ack, item ?? entry, session ?? link, 2, 4, epoch, request, released, now);
        Record();
        Assert(ReferenceEquals(Take(Receipt()), original), "newly elected holder rejected its original witnessed shore release");
        Assert(Take(Receipt()) == null, "receipt is consumed at most once");
        foreach (Action bad in new Action[] {
            () => Assert(Take(Receipt(), epoch:19) == null, "obsolete bubble epoch"),
            () => Assert(Take(Receipt(), request:30) == null, "subsequent player action"),
            () => Assert(Take(Receipt(), released:false) == null, "native re-pickup, slot or foreign custody"),
            () => Assert(Take(Receipt(), now:25f) == null, "expired native release"),
            () => Assert(Take(Receipt(), item:new object()) == null, "replacement item incarnation"),
            () => Assert(Take(Receipt(), session:new object()) == null, "new connection"),
            () => { var other = Receipt(); other.Pos += Vector3.up;
                Assert(Take(other) == null, "changed release position"); },
            () => { var other = Receipt(); other.Action = ItemAction.Consume;
                Assert(Take(other) == null, "not a self-command API"); }})
        { Record(); bad(); }
        Record(false); Assert(ReferenceEquals(Take(Receipt(),epoch:19),original), "receipt crossing in-flight loss of old leader");
        Record(); w.Clear(); Assert(Take(Receipt()) == null, "teardown revokes the native witness");
        w.Remember(original, entry, link, 2, 4, 17, true, 10.1f);
        w.Assigned(4, 18, 0); w.Assigned(4, 19, 0); w.Assigned(4, 20, 2);
        Assert(ReferenceEquals(Take(Receipt(),epoch:20),original), "contiguous same-bubble election gap");
        w.Remember(original, entry, link, 2, 4, 17, true, 10.1f);
        w.Assigned(9,18,0); w.Assigned(4,19,2);
        Assert(Take(Receipt(),epoch:19) == null, "leaving and returning to the same bubble revokes");
        w.Remember(original, entry, link, 2, 4, 17, true, 10.1f);
        w.Assigned(4,18,7); w.Assigned(4,19,0); w.Assigned(4,20,2);
        Assert(Take(Receipt(),epoch:20) == null, "only the first simulator can consume");
        w.Remember(original, entry, link, 2, 4, 17, true, 10.1f);
        var second = Receipt(); second.InstanceId = 900; second.RequestId = 30;
        w.Remember(second, new object(), link, 2, 4, 17, true, 10.1f); w.Assigned(4,18,2);
        Assert(ReferenceEquals(Take(Receipt()),original), "dropping another item does not cancel the first witness");
        var inv=Receipt(); inv.RequestId=27; inv.Action=ItemAction.Inventory;
        var pick=Receipt(); pick.RequestId=28; pick.Action=ItemAction.Pickup;
        void RecordBelt()
        {
            w.Clear(); w.RememberPart(inv,entry,link,501,2,4,9.9f);
            w.RememberPart(pick,entry,link,501,2,4,10f);
            w.Remember(original,entry,link,2,4,17,true,10.1f,501,5);
            w.Assigned(4,18,2);
        }
        ItemRequestMsg Act(ItemRequestMsg m, long ticket, uint revision, out ItemRequestMsg withdrawn, out ItemRequestMsg picked) =>
            w.TakeOriginals(m,entry,link,ticket,2,4,18,29,revision,true,11f,out withdrawn,out picked);
        RecordBelt(); Assert(Act(inv,501,5,out _,out _)==null && Act(pick,501,5,out _,out _)==null,
            "no intermediate hand publication from incomplete self acknowledgments");
        Assert(ReferenceEquals(Act(Receipt(),501,5,out var wi,out var pi),original) && ReferenceEquals(wi,inv) && ReferenceEquals(pi,pick),
            "self election replays only the three exact original native actions as one batch");
        RecordBelt(); Act(inv,501,5,out _,out _);
        Assert(Act(Receipt(),501,5,out _,out _)==null, "missing a stamped pickup cannot free a belt");
        RecordBelt(); Act(pick,501,5,out _,out _);
        Assert(Act(Receipt(),501,5,out _,out _)==null, "out-of-order self companion invalidates its batch");
        RecordBelt(); Assert(Act(Receipt(),502,5,out _,out _)==null && Act(Receipt(),501,6,out _,out _)==null,
            "an in-place reconnect or newer accepted revision invalidates the old release");
    }

    // Force only the election gap; packets, routing, custody, assignment and projection use production code.
    private static void TestLeaderlessShoreRelease(string root, bool electActor, bool belt = false)
    {
        var cfg = new ServerConfig { WorldId = "shore-release-" + electActor + "-belt-" + belt, Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        var shore = host.Database.DefaultSpawnPos;
        var peers = Enumerable.Range(86, 2).Select(n =>
        {
            var key = IdentityCrypto.GenerateIdentity();
            uint net = AuthenticateModClient(host, wire, (uint)n, key, "Drop" + n, null, out bool rejected);
            Assert(!rejected && host.Sessions.TryGetByNetId(net, out _), "release fixture admission");
            var s = host.Sessions.TryGetByNetId(net, out var playing) ? playing : null;
            SendModWireMsg(host, (uint)n, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                Pos = shore, Rot = Quaternion.identity });
            return s;
        }).ToArray();
        long now = host.ClockMs + 6000;
        host.StepClustering(now, forceRun: true);
        var b = host.Clusterer.CurrentBubbles.Values.Single(x => peers.All(p => x.MemberNetIds.Contains(p.NetId)));
        var leader = peers.Single(x => x.NetId == b.LeaderNetId);
        var holder = peers.Single(x => (x == leader) == electActor);
        var other = peers.Single(x => x != holder);
        var id = host.Database.AllocateItemId();
        var item = host.Database.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 91, ItemRevision = 1,
            Placement = ItemPlacementKind.WorldShore, LocalPos = shore, LocalRot = Quaternion.identity };
        var pos = shore + new Vector3(.3f, 1.8f, .5f);
        SendModWireMsg(host, leader.SessionId, new ItemStateMsg { InstanceId = (int)id, PrefabIndex = 91,
            Revision = 2, Tick = 60, HolderNetId = holder.NetId, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = pos, Rot = Quaternion.identity, Sold = true });
        Assert(item.Placement == ItemPlacementKind.PlayerHand && item.HolderPlayerId == holder.PlayerId,
            "original simulator established the player's exact public hand, not a local guess");
        var drop = new ItemRequestMsg { Action = ItemAction.Drop, IsInteraction = true, RequestId = 29,
            KnownRevision = 2, InstanceId = (int)id, PrefabIndex = 91, Tick = 61, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = pos, Rot = Quaternion.identity, Sold = true };

        void Gap()
        {
            b = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(holder.NetId));
            b.LeaderNetId = 0;
            foreach (var s in peers) s.Routing.IsBubbleLeader = false;
            wire.Sent.Clear();
        }
        void Elect() { now += 251; host.StepClustering(now, forceRun: true); }
        RelayStampedEnvelopeMsg[] Releases() => wire.Sent.Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
            .Where(m => m.InnerMsgType == MsgType.ItemRequest).ToArray();

        if (belt)
        {
            Assert(WorldServerHost.TrySetBeltPlacement(host.Database, item, holder.PlayerId, 1, allowLooseLeader:true),
                "seed a real canonical private belt slot");
            ItemRequestMsg Packet(ItemAction a, uint request) => new ItemRequestMsg { Action=a,
                IsInteraction=true, RequestId=request, KnownRevision=item.ItemRevision, InstanceId=(int)id,
                PrefabIndex=91, Tick=60+request, Frame=CoordFrame.World, BoatIndex=ushort.MaxValue, Pos=pos,
                Rot=Quaternion.identity, Sold=true };
            var inv=Packet(ItemAction.Inventory,31); var pick=Packet(ItemAction.Pickup,32); var free=Packet(ItemAction.Drop,33);
            Gap(); SendModWireMsg(host,holder.SessionId,free); Elect();
            Assert(Releases().Length==0 && item.Placement==ItemPlacementKind.PlayerBelt, "a drop cannot assert withdrawal");
            Gap(); SendModWireMsg(host,holder.SessionId,inv); SendModWireMsg(host,holder.SessionId,free); Elect();
            Assert(Releases().Length==0 && item.Placement==ItemPlacementKind.PlayerBelt, "an incomplete belt sequence is not replayed");
            Gap(); SendModWireMsg(host,holder.SessionId,inv); SendModWireMsg(host,holder.SessionId,pick); SendModWireMsg(host,holder.SessionId,free);
            Assert(item.Placement == ItemPlacementKind.PlayerBelt && host.Database.Players[holder.PlayerId].BeltItemIds[1] == id, "canonical belt remains until simulator confirmation");
            Elect();
            var results = Releases().Select(x=>(ItemRequestMsg)Protocol.ReadBody(MsgType.ItemRequest,new NetDataReader(x.InnerPayload))).ToArray();
            Assert(results.Select(x=>x.Action).SequenceEqual(new[]{ ItemAction.Inventory,ItemAction.Pickup,ItemAction.Drop }),
                "the full belt withdrawal, pickup and drop must reach the elected simulator exactly in their original order");
            Assert(results.Select(x=>x.RequestId).SequenceEqual(new uint[]{31,32,33}) &&
                Releases().All(x=>x.TrueSenderNetId==holder.NetId && x.BubbleEpoch==leader.Routing.BubbleEpoch) &&
                item.Placement==ItemPlacementKind.PlayerBelt, "no synthetic hand or unauthorized client write");
            var heldState = new ItemStateMsg { InstanceId=(int)id, PrefabIndex=91, Revision=item.ItemRevision+1,
                Tick=100, HolderNetId=holder.NetId, Frame=CoordFrame.World, BoatIndex=ushort.MaxValue, Pos=pos,
                Rot=Quaternion.identity, Sold=true, RequestId=31, Requester=holder.NetId };
            SendModWireMsg(host,leader.SessionId,heldState);
            Assert(item.Placement==ItemPlacementKind.PlayerHand && host.Database.Players[holder.PlayerId].BeltItemIds[1]==0,
                "only actual simulator withdrawal clears the canonical personal slot");
            heldState.HolderNetId=0; heldState.RequestId=33; heldState.Revision++; heldState.Tick=101;
            SendModWireMsg(host,leader.SessionId,heldState);
            Assert(item.Placement==ItemPlacementKind.WorldShore && item.HolderPlayerId==Guid.Empty,
                "simulator release commits one loose item, not an item duplicated in the belt");
            return;
        }

        Gap();
        var before = host.Database.LastOperationId;
        holder.SupportsDeckHandoverFence = true;
        SendModWireMsg(host, holder.SessionId, new ItemRequestMsg { Action = ItemAction.Consume, IsInteraction = true,
            RequestId = 28, InstanceId = (int)id, PrefabIndex = 91, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = pos, Rot = Quaternion.identity, Sold = true });
        Assert(wire.Sent.Any(p => p.SessionId == holder.SessionId && p.Msg is BubbleControlEnvelopeMsg e &&
            DeckFenceWire.TryReadItemRequestRejected(e, out var nack) && nack.InstanceId == (int)id &&
            nack.RequestId == 28 && nack.Action == ItemAction.Consume && nack.Reason == ItemRejectReason.HandoverFence),
            "a member may retry a physical use that no simulator received");
        SendModWireMsg(host, holder.SessionId, drop);
        SendModWireMsg(host, holder.SessionId, drop);
        SendModWireMsg(host, holder.SessionId, new ItemRequestMsg { Action=ItemAction.Pickup, IsInteraction=true, RequestId=30,
            InstanceId=(int)id+1, PrefabIndex=71, Tick=62, Frame=CoordFrame.World,
            BoatIndex=ushort.MaxValue, Pos=pos, Rot=Quaternion.identity, Sold=true });
        // A roster change while nobody leads keeps the epoch.
        host.FlushLeaderlessShoreReleases(b);
        Assert(holder.LeaderlessShoreDrops?.Count == 1, "a roster change without a leader keeps the waiting release");
        // A leader who came and went between two steps moves it by one.
        b.BubbleEpoch++;
        foreach (var s in peers) s.Routing.BubbleEpoch = b.BubbleEpoch;
        host.FlushLeaderlessShoreReleases(b);
        Assert(holder.LeaderlessShoreDrops?.Count == 1, "same-bubble leaderless epoch and unrelated item retain only one release");
        Assert(Releases().Length == 0 && item.Placement == ItemPlacementKind.PlayerHand && host.Database.LastOperationId == before,
            "a leaderless request is not a trusted client placement and cannot clear custody");
        Elect();
        var deliveries = Releases();
        Assert(deliveries.Length == 1, "the release disappeared while no bubble leader existed; the elected simulator must receive it once");
        var sent = deliveries[0];
        var reader = new NetDataReader(sent.InnerPayload);
        var original = Protocol.ReadBody(MsgType.ItemRequest, reader) as ItemRequestMsg;
        var packet = wire.Sent.Single(p => ReferenceEquals(p.Msg, sent));
        Assert(original != null && reader.EndOfData && original.RequestId == drop.RequestId && original.Pos == pos &&
            original.InstanceId == (int)id && sent.TrueSenderNetId == holder.NetId && packet.SessionId == leader.SessionId &&
            sent.BubbleEpoch == leader.Routing.BubbleEpoch && packet.Method == DeliveryMethod.ReliableOrdered &&
            wire.Sent.FindIndex(p => p.SessionId == packet.SessionId && p.Msg is BubbleAssignMsg) < wire.Sent.IndexOf(packet),
            "the elected simulator must receive the original correlated release after its own assignment");
        Elect();
        Assert(Releases().Length == 1 && item.Placement == ItemPlacementKind.PlayerHand,
            "no duplicate delivery or invented world state before simulator response");
        Gap();
        SendModWireMsg(host, other.SessionId, drop);
        Elect();
        Assert(Releases().Length == 0, "another player cannot queue someone else's release");
        Gap(); SendModWireMsg(host, holder.SessionId, drop);
        holder.LeaderlessShoreDrops.Single().Received -= LeaderlessShoreRelease.MaxAgeMs;
        SendModWireMsg(host, holder.SessionId, drop);
        Elect(); Assert(Releases().Length == 0, "expired receipt and its duplicate cannot replay");
        Gap(); SendModWireMsg(host, holder.SessionId, drop);
        var pickup = new ItemRequestMsg { Action=ItemAction.Pickup, IsInteraction=true, RequestId=31,
            InstanceId=(int)id, PrefabIndex=91, Tick=62, Frame=CoordFrame.World, BoatIndex=ushort.MaxValue,
            Pos=pos, Rot=Quaternion.identity, Sold=true };
        SendModWireMsg(host, holder.SessionId, pickup);
        Elect(); Assert(Releases().Length == 0, "a fresh pickup of this item revokes the old throw");
        Gap(); SendModWireMsg(host, holder.SessionId, drop);
        uint sub=holder.SubscriptionId; holder.SubscriptionId=sub+1;
        Elect(); Assert(Releases().Length == 0, "a replaced subscription cannot replay the old hand"); holder.SubscriptionId=sub;
        Gap(); SendModWireMsg(host, holder.SessionId, drop); item.ItemRevision++;
        Elect(); Assert(Releases().Length == 0, "changed item incarnation/revision revokes the release");
        Gap(); drop.KnownRevision = item.ItemRevision; SendModWireMsg(host, holder.SessionId, drop);
        item.HolderPlayerId = other.PlayerId;
        Elect(); Assert(Releases().Length == 0, "a hand transfer revokes an old actor's release");
        item.HolderPlayerId = holder.PlayerId;
        Gap(); SendModWireMsg(host, holder.SessionId, drop); item.LifecycleRevision++;
        Elect(); Assert(Releases().Length == 0, "another lifecycle invalidates the original hand");
        Gap(); SendModWireMsg(host, holder.SessionId, drop); Elect();
        Assert(Releases().Length == 1, "current receipt can still reach the designated simulator");
        var settled = new ItemStateMsg { InstanceId=(int)id, PrefabIndex=91, Revision=item.ItemRevision+1,
            Tick=63, HolderNetId=0, Frame=CoordFrame.World, BoatIndex=ushort.MaxValue, Pos=pos,
            Rot=Quaternion.identity, Sold=true, RequestId=drop.RequestId, Requester=holder.NetId };
        SendModWireMsg(host, leader.SessionId, settled);
        Assert(item.Placement == ItemPlacementKind.WorldShore && item.HolderPlayerId == Guid.Empty && item.LocalPos == pos,
            "only simulator confirmation commits a loose item");
        Gap(); Elect();
        Assert(!wire.Sent.Any(p => p.Msg is SpawnObjectMsg snapshot && PublicHandSnapshot.IsSnapshot(snapshot) &&
            snapshot.InstanceId==(int)id), "later simulator election cannot resurrect a released hand");

        var use = new ItemRequestMsg { Action = ItemAction.Consume, IsInteraction = true, RequestId = 32,
            InstanceId = (int)id, PrefabIndex = 91, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = pos, Rot = Quaternion.identity, Sold = true };
        SendModWireMsg(host, leader.SessionId, use);
        Assert(item.Placement == ItemPlacementKind.WorldShore, "a promoted holder cannot retire a loose copy through hand recovery");
        SendModWireMsg(host, leader.SessionId, new ItemStateMsg { InstanceId = (int)id, PrefabIndex = 91,
            Revision = item.ItemRevision + 1, Tick = 70, HolderNetId = holder.NetId, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = pos, Rot = Quaternion.identity, Sold = true });
        wire.Sent.Clear();
        SendModWireMsg(host, holder.SessionId, use);
        if (electActor)
            Assert(item.Placement == ItemPlacementKind.Tombstone && wire.Sent.Any(p => p.Msg is DespawnObjectMsg d &&
                d.InstanceId == (int)id && p.SessionId == holder.SessionId), "the new leader can finish its own confirmed hand without a copy");
        else
        {
            int hand = wire.Sent.FindIndex(p => p.SessionId == leader.SessionId && p.Msg is SpawnObjectMsg s &&
                s.InstanceId == (int)id && s.HolderNetId == holder.NetId);
            Assert(hand >= 0 && wire.Sent.FindIndex(p => p.SessionId == leader.SessionId && p.Msg is RelayStampedEnvelopeMsg m &&
                m.InnerMsgType == MsgType.ItemRequest) > hand, "the new leader must know the hand before accepting its use");
        }
    }
}
