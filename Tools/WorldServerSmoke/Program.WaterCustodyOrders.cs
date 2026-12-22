using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using static SailwindCoop.Net.NativeWaterProjection;

internal static partial class Program
{
    // Drive the real packet parser, routing and checkpoint loader. No Unity frame or Steam login is simulated.
    private static void TestWaterCustodyOrders(string root, bool guestActor, bool stowFirst)
    {
        var cfg = new ServerConfig { WorldId = "water-order-" + guestActor + "-" + stowFirst, Port = 0,
            RequireScopedAuthorityV1 = true, AtomicNativeWater = true, DurableCommandWorld = true };
        string world = Path.Combine(root, cfg.WorldId);
        var wire = new CapturingTransport();
        Guid player;
        uint source, target;
        const int slot = 2;
        using (var host = new WorldServerHost(world, wire, cfg))
        {
            var spot = host.Database.DefaultSpawnPos;
            WorldClientSession Join(uint sid)
            {
                var key = ScopedBegin(host, cfg, wire, sid, spot, extraFeatures: HelloExtClientFeatures.ScopedItemStreamsV1);
                ScopedSceneReady(host, key);
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
                return host.Sessions.ById[sid];
            }
            var a = Join(61); var b = Join(62);
            host.Tick(host.ClockMs + 500);
            var active = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a.NetId) && x.MemberNetIds.Contains(b.NetId));
            var leader = a.NetId == active.LeaderNetId ? a : b;
            var peer = leader == a ? b : a;
            var actor = guestActor ? peer : leader;
            player = actor.PlayerId;
            var scope = new Scope(host.Database.WorldEpoch, active.BubbleId, active.BubbleEpoch, leader.NetId);
            source = host.Database.AllocateItemId(); target = host.Database.AllocateItemId();
            var bottle = host.Database.Items[source] = new ItemRecord { ItemId = source, PrefabIndex = 40,
                Health = 5, Amount = 1, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = player, LocalPos = spot };
            var kettle = host.Database.Items[target] = new ItemRecord { ItemId = target, PrefabIndex = 382,
                Health = 0, Placement = ItemPlacementKind.WorldShore, LocalPos = spot };
            int itemCount = host.Database.Items.Count;

            void Send(WorldClientSession s, INetMessage m, byte lane = PeerExt.InteractiveChannel) =>
                ScopedSend(host, s.SessionId, m, lane);
            void Request(ItemAction action, int where, uint sequence)
            {
                if (!guestActor) return;
                int before = wire.Sent.Count;
                Send(actor, new ItemRequestMsg { Action = action, InstanceId = (int)source, PrefabIndex = 40,
                    InventorySlot = where, RequestId = sequence, KnownRevision = bottle.ItemRevision, Sold = true,
                    Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = spot, Rot = Quaternion.identity });
                Assert(wire.Sent.Skip(before).Any(p => p.SessionId == leader.SessionId && p.Msg is RelayStampedEnvelopeMsg forwarded &&
                    forwarded.InnerMsgType == MsgType.ItemRequest && forwarded.TrueSenderNetId == actor.NetId),
                    "current simulator received the actual guest request: " + action);
            }
            ItemStateMsg State(int where, uint holder, uint rev, uint sequence) =>
                new ItemStateMsg { InstanceId = (int)source, PrefabIndex = 40, Revision = rev, InventorySlot = where,
                    HolderNetId = holder, Sold = true, Amount = 1, Health = 5, RequestId = guestActor ? sequence : 91u,
                    Requester = guestActor ? actor.NetId : peer.NetId, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
                    Pos = spot, Rot = Quaternion.identity };
            void AssertRow(ItemPlacementKind placement, uint revision, float water)
            {
                var slots = host.Database.Players[player].BeltItemIds;
                Assert(host.Database.Items.Count == itemCount && ReferenceEquals(bottle, host.Database.Items[source]) &&
                    ReferenceEquals(kettle, host.Database.Items[target]) && bottle.Placement == placement &&
                    bottle.ItemRevision == revision && bottle.Health == water && bottle.Health + kettle.Health == 5 &&
                    (placement == ItemPlacementKind.WorldShore ? bottle.HolderPlayerId == Guid.Empty : bottle.HolderPlayerId == player) &&
                    slots.Count(id => id == source) == (placement == ItemPlacementKind.PlayerBelt ? 1 : 0) &&
                    (placement != ItemPlacementKind.PlayerBelt || slots[slot] == source),
                    $"one identity, conserved water and exact custody: expected {placement}@{revision}/{water}, got {bottle.Placement}@{bottle.ItemRevision}/{bottle.Health}");
            }
            var intent = NativeWaterCommitWire.Pack(new NativeWaterCommitWire.Intent(scope, actor.NetId, 73, source, 40, target, 382));
            WorldAdminEnvelopeMsg ProposalAt(uint revision) => NativeWaterCommitWire.Pack(new Proposal(scope, actor.NetId, 73,
                new Endpoint(source, 40, revision, 5), new Endpoint(target, 382, 1, 0), 5, .8f));
            var beforePour = host.Database.LastOperationId;
            if (stowFirst)
            {
                Request(ItemAction.Inventory, slot, 20);
                Send(leader, State(slot, actor.NetId, 2, 20));
                AssertRow(ItemPlacementKind.PlayerBelt, 2, 5);
                wire.Sent.Clear();
                Send(actor, intent); Send(leader, ProposalAt(2));
                Assert(!wire.Sent.Any(p => p.Msg is WorldAdminEnvelopeMsg env && (NativeWaterCommitWire.TryIntent(env, out _) ||
                    NativeWaterCommitWire.TryCommit(env, out _))) && host.Database.LastOperationId == beforePour && kettle.Health == 0,
                    "an already stowed bottle cannot create a water transaction, even if a stale click arrives");
                AssertRow(ItemPlacementKind.PlayerBelt, 2, 5);
            }
            else
            {
                Send(actor, intent); Send(leader, ProposalAt(1));
                var pair = wire.Sent.Where(p => p.Msg is WorldAdminEnvelopeMsg env && NativeWaterCommitWire.TryCommit(env, out var c) &&
                    c.Source.Instance == source && c.Target.Instance == target && c.Source.Water == 0 && c.Target.Water == 5).ToArray();
                Assert(pair.Length == 2 && pair.Any(p => p.SessionId == a.SessionId) && pair.Any(p => p.SessionId == b.SessionId), "both peers get the committed pair");
                // Neither peer pumps an ACK between the input and stow. Also cover a 40ms participant delay.
                if (guestActor) host.Tick(host.CurrentLogicMsExternal() + 40);
                Request(ItemAction.Inventory, slot, 20);
                Send(leader, State(slot, actor.NetId, 2, 20));
                AssertRow(ItemPlacementKind.PlayerBelt, 2, 0);
                Request(ItemAction.Inventory, -1, 21);
                Send(leader, State(-1, actor.NetId, 3, 21));
                AssertRow(ItemPlacementKind.PlayerHand, 3, 0);
                // Preserve both accepted, successive placement changes even with the *pre-pour* scalar until the
                // withdrawn bottle's independent cut arrives. A bulk pose or unrelated guest echo must not qualify.
                WorldAdminEnvelopeMsg earlierPublicCut = null;
                if (!guestActor)
                {
                    host.Tick(host.CurrentLogicMsExternal() + 1600);
                    earlierPublicCut = wire.Sent.Where(p => p.SessionId == leader.SessionId).Select(p => p.Msg)
                        .OfType<WorldAdminEnvelopeMsg>().Single(e => NativeWaterCommitWire.TryDetached(e, out var d) &&
                            d.After.Instance == source && d.After.Revision == 3);
                }
                var staleDrop = State(-1, 0, 4, 22);
                Send(leader, State(-1, 0, 7, 22)); // A generic later revision is not the next custody cut.
                Send(peer, State(-1, 0, 4, 22)); // A non-simulator cannot publish the transition.
                Send(leader, staleDrop, PeerExt.BulkStateChannel);
                if (guestActor) Send(leader, staleDrop);
                else
                {
                    // BuildStateInto may echo the most recent guest's interaction on subsequent leader-local
                    // snapshots; only the tuple already observed on this own withdrawal can be that carried echo.
                    var unrelated = State(-1, 0, 4, 22); unrelated.RequestId++;
                    Send(leader, unrelated);
                    var wrongActor = State(-1, 0, 4, 22); wrongActor.Requester = uint.MaxValue;
                    Send(leader, wrongActor);
                }
                AssertRow(ItemPlacementKind.PlayerHand, 3, 0);
                Request(ItemAction.Drop, -1, 22);
                Send(leader, State(-1, 0, 4, 22));
                AssertRow(ItemPlacementKind.WorldShore, 4, 0);
                // The old exact pair still cannot release the independent withdrawal cut.
                Send(leader, pair[0].Msg);
                if (earlierPublicCut != null) Send(leader, earlierPublicCut);
                Send(leader, State(-1, 0, 5, 0)); // No custody transition: stale scalar stays fenced.
                AssertRow(ItemPlacementKind.WorldShore, 4, 0);
                Request(ItemAction.Pickup, -1, 23);
                Send(leader, State(-1, actor.NetId, 5, 23));
                AssertRow(ItemPlacementKind.PlayerHand, 5, 0);
                Assert(wire.Sent.Where(p => p.SessionId == peer.SessionId).Select(p => p.Msg).OfType<ItemStateMsg>().Any(s =>
                    s.InstanceId == source && s.HolderNetId == 0 && s.Revision == 4 && s.Health == 0) &&
                    wire.Sent.Where(p => p.SessionId == peer.SessionId).Select(p => p.Msg).OfType<ItemStateMsg>().Any(s =>
                    s.InstanceId == source && s.HolderNetId == actor.NetId && s.Revision == 5 && s.Health == 0),
                    "both custody corrections are relayed with canonical liquid, not the pre-pour body");
                Send(leader, State(-1, 0, 4, 22)); Send(leader, ProposalAt(1));
                AssertRow(ItemPlacementKind.PlayerHand, 5, 0);
                wire.Sent.Clear();
                host.Tick(host.CurrentLogicMsExternal() + 1600);
                var cut = wire.Sent.Single(p => p.SessionId == leader.SessionId && p.Msg is WorldAdminEnvelopeMsg e &&
                    NativeWaterCommitWire.TryDetached(e, out var next) && next.After.Instance == source && next.After.Revision == 5 && next.After.Water == 0);
                Send(leader, cut.Msg);
                Send(leader, State(-1, actor.NetId, 5, 23));
                AssertRow(ItemPlacementKind.PlayerHand, 5, 0);
                Assert(host.Database.LastOperationId == beforePour + 1, "replays never write a second pour");
            }
            Assert(host.WriteEmbeddedCheckpoint() != null, "publish the actual final checked world before restart");
            host.SimulateCrashDispose();
        }
        using var reopened = new WorldServerHost(world, new CapturingTransport(), cfg);
        var saved = reopened.Database.Items[source];
        var savedSlots = reopened.Database.Players[player].BeltItemIds;
        Assert(saved.Placement == (stowFirst ? ItemPlacementKind.PlayerBelt : ItemPlacementKind.WorldShore) &&
            saved.Health == (stowFirst ? 5 : 0) && reopened.Database.Items[target].Health == (stowFirst ? 0 : 5) &&
            savedSlots.Count(id => id == source) == (stowFirst ? 1 : 0) && (!stowFirst || savedSlots[slot] == source),
            "on restart the private slot remains exact or the offline hand is rehomed; no stale water or phantom belt");
    }
}
