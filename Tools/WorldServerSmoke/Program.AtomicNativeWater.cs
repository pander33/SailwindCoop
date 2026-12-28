using System.IO;
using LiteNetLib;
using System;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using static SailwindCoop.Net.NativeWaterProjection;

internal static partial class Program
{
    private static void TestSameFrameWaterUdp(WorldServerHost host, TestUdpClient leader, TestUdpClient guest,
        VesselRecord vessel)
    {
        var scope = new Scope(host.Database.WorldEpoch, leader.BubbleId, leader.BubbleEpoch, leader.AssignedNetId);
        foreach (var actor in new[] { guest, leader })
        {
            uint source = host.Database.AllocateItemId(), target = host.Database.AllocateItemId();
            var bottle = host.Database.Items[source] = new ItemRecord { ItemId = source, PrefabIndex = 40,
                Amount = 1, Health = 5, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actor.Identity.PlayerId };
            var kettle = host.Database.Items[target] = new ItemRecord { ItemId = target, PrefabIndex = 382,
                Health = 0, Placement = ItemPlacementKind.VesselDeck, VesselId = vessel.VesselId };
            var intent = new NativeWaterCommitWire.Intent(scope, actor.AssignedNetId, 1, source, 40, target, 382);
            var proposal = new Proposal(scope, actor.AssignedNetId, 1,
                new Endpoint(source, 40, bottle.ItemRevision, 5), new Endpoint(target, 382, kettle.ItemRevision, 0), 5, .8f);
            int start = leader.ReceivedAll.Count;
            actor.Send(NativeWaterCommitWire.Pack(intent));
            if (actor == guest)
            {
                // No network pump or ACK between the guest's actions.
                actor.Send(new ItemRequestMsg { Action = ItemAction.Inventory, InstanceId = (int)source,
                    PrefabIndex = 40, InventorySlot = 1, RequestId = 21, KnownRevision = 1, Sold = true,
                    Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = vessel.RealPos, Rot = Quaternion.identity });
                bool Inventory(INetMessage m) => m is RelayStampedEnvelopeMsg relay &&
                    relay.TrueSenderNetId == guest.AssignedNetId && relay.InnerMsgType == MsgType.ItemRequest;
                PumpUntilAll(() => leader.ReceivedAll.Skip(start).Any(Inventory), 5000, host, leader, guest);
                Assert(leader.ReceivedAll.Skip(start).TakeWhile(m => !Inventory(m)).Any(m =>
                    m is WorldAdminEnvelopeMsg env && NativeWaterCommitWire.TryIntent(env, out var first) &&
                    first.Matches(proposal)), "leader sees the pour before the same-frame guest stow");
            }
            // Simulator emits its calculated proposal and stale placement back-to-back.
            leader.Send(NativeWaterCommitWire.Pack(proposal));
            leader.Send(new ItemStateMsg { InstanceId = (int)source, PrefabIndex = 40, Revision = 2,
                InventorySlot = 1, HolderNetId = actor.AssignedNetId, Amount = 1, Health = 5, Sold = true,
                Requester = actor == guest ? actor.AssignedNetId : 0u, RequestId = actor == guest ? 21u : 0u,
                Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = vessel.RealPos, Rot = Quaternion.identity });
            bool Received(TestUdpClient c) => c.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(env =>
                NativeWaterCommitWire.TryCommit(env, out var pair) && pair.Source.Instance == source &&
                pair.Source.Water == 0 && pair.Target.Instance == target && pair.Target.Water == 5);
            PumpUntilAll(() => Received(leader) && Received(guest) && bottle.Placement == ItemPlacementKind.PlayerBelt,
                5000, host, leader, guest);
            Assert(bottle.Health == 0 && kettle.Health == 5 &&
                host.Database.Players[actor.Identity.PlayerId].BeltItemIds[1] == source,
                "same-frame stow on canonical Dedicated UDP keeps the empty bottle and full kettle");
        }
    }

    private static void RunNativeWaterSmoke(string root)
    {
        RunDurableNativeWaterTests(root);
        RunWaterCustodyVariants(root);
        foreach (bool guest in new[] { false, true })
        {
            Test("Water custody: pour, stow, withdraw, drop and pickup before ACK; guest=" + guest,
                () => TestWaterCustodyOrders(root, guest, stowFirst: false));
            Test("Water custody: belt before input creates no pour; guest=" + guest,
                () => TestWaterCustodyOrders(root, guest, stowFirst: true));
        }
        Test("Native water exact scoped proposal, commit before playing peers' echo", () => TestAtomicNativeWater(root));
        Test("Durable pour orders drop and pickup, ignores a market ACK and catches up a joining viewer",
            () => TestAtomicNativeWater(root, delayedPlacement: true));
        Test("Native water accepted endpoints converge after splitting scopes", () => TestAtomicNativeWater(root, split: true));
        Test("Native water receipt cannot disclose an endpoint moved to a private belt", () => TestAtomicNativeWater(root, privateBelt: true));
        Test("Native water parks long-unrouted endpoints and reprojects on return", () => TestAtomicNativeWater(root, noRoute: true));
        Test("Native water retires unacknowledged paired slot with a live route", () => TestAtomicNativeWater(root, nominalNoAck: true));
        Test("Leader and guest belt moves preserve canonical water across both ordered lanes", () =>
        {
            TestAtomicNativeWater(root, fastStow: true);
            TestAtomicNativeWater(root, fastStow: true, acknowledgeFirst: true);
            TestAtomicNativeWater(root, fastStow: true, guestBelt: true);
            TestAtomicNativeWater(root, fastStow: true, acknowledgeFirst: true, guestBelt: true);
        });
    }

    private static void TestAtomicNativeWater(string root, bool split = false, bool privateBelt = false,
        bool noRoute = false, bool nominalNoAck = false, bool fastStow = false, bool acknowledgeFirst = false,
        bool guestBelt = false, bool delayedPlacement = false)
    {
        var cfg = new ServerConfig { WorldId = fastStow ? "atomic-native-water-stow-" + acknowledgeFirst + "-" + guestBelt :
            split ? "atomic-native-water-split" : privateBelt ? "atomic-native-water-private" :
            noRoute ? "atomic-native-water-no-route" : nominalNoAck ? "atomic-native-water-unacked" : "atomic-native-water",
            Port = 0, RequireScopedAuthorityV1 = true, AtomicNativeWater = true, DurableCommandWorld = delayedPlacement || fastStow };
        if (delayedPlacement)
        {
            cfg.WorldId = "water-ordered-pickup";
            cfg.DurableNativeConsumptionV1 = true;
        }
        var wire = new CapturingTransport();
        uint fromId, intoId;
        string world = Path.Combine(root, cfg.WorldId);
        using (var host = new WorldServerHost(world, wire, cfg))
        {
            Vector3 spot = host.Database.DefaultSpawnPos;
            WorldClientSession Join(uint sid)
            {
                var key = ScopedBegin(host, cfg, wire, sid, spot, extraFeatures: fastStow
                    ? HelloExtClientFeatures.ScopedItemStreamsV1 : delayedPlacement
                        ? HelloExtClientFeatures.NativeConsumptionV1 : HelloExtClientFeatures.None);
                ScopedSceneReady(host, key);
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
                var session = host.Sessions.ById[sid];
                Assert(session.Stage == PeerJoinStage.Playing &&
                    session.Routing.SupportsScopedItemStreams == fastStow,
                    "fully admitted water participant negotiated the expected item lane");
                return session;
            }

            var a = Join(61);
            var b = Join(62);
            host.Tick(host.ClockMs + 500);
            var active = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a.NetId) && x.MemberNetIds.Contains(b.NetId));
            var leader = a.NetId == active.LeaderNetId ? a : b;
            var observer = leader == a ? b : a;
            // A live simulator answers its offers. Unanswered, they expire in the split variant's jump and it stops leading.
            if (split) foreach (ushort boat in active.SimulatedBoatIndices) AcquireScopedLease(host, wire, leader.SessionId, boat);
            var actor = delayedPlacement || fastStow && !guestBelt ? leader : observer;
            var scope = new Scope(host.Database.WorldEpoch, active.BubbleId, active.BubbleEpoch, active.LeaderNetId);
            fromId = host.Database.AllocateItemId();
            intoId = host.Database.AllocateItemId();
            // Same-frame regression uses the full native 5 -> 0 bottle and 0 -> 5 kettle.
            float sourceBefore = fastStow && !acknowledgeFirst ? 5f : 4f;
            float targetBefore = sourceBefore == 5f ? 0f : 4f;
            float sourceAfter = sourceBefore + targetBefore - 5f;
            var from = new ItemRecord { ItemId = fromId, PrefabIndex = 40, Health = sourceBefore, Amount = 1f,
                Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actor.PlayerId };
            var into = new ItemRecord { ItemId = intoId, PrefabIndex = 382, Health = targetBefore,
                Placement = ItemPlacementKind.WorldShore, LocalPos = spot };
            host.Database.Items[fromId] = from;
            host.Database.Items[intoId] = into;
            actor.PublicHands = new System.Collections.Generic.List<PublicHandSample>
            {
                new PublicHandSample
                {
                    Producer = leader.NetId,
                    State = new ItemStateMsg { InstanceId = (int)fromId, PrefabIndex = from.PrefabIndex, Sold = true,
                        Revision = from.ItemRevision, Health = from.Health, Amount = from.Amount,
                        HolderNetId = actor.NetId, Frame = CoordFrame.World, Pos = spot, Rot = Quaternion.identity },
                },
            };
            // Ordinary ItemRequest/ItemState are not among the six optional
            // instrument/orb/chart streams. Client sends the body directly;
            // the server stamps the guest request when routing to the leader.
            void ItemStream(WorldClientSession sender, INetMessage item, byte lane = PeerExt.InteractiveChannel) =>
                ScopedSend(host, sender.SessionId, item, lane);

            void Inventory(uint sequence, int slot)
            {
                if (!guestBelt) return;
                int n = wire.Sent.Count;
                ItemStream(actor, new ItemRequestMsg
                {
                    Action = ItemAction.Inventory, InstanceId = (int)fromId, PrefabIndex = from.PrefabIndex,
                    InventorySlot = slot, RequestId = sequence, KnownRevision = from.ItemRevision, Sold = true,
                    Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = spot, Rot = Quaternion.identity,
                });
                Assert(wire.Sent.Skip(n).Any(x => x.SessionId == leader.SessionId &&
                    x.Channel == PeerExt.InteractiveChannel && x.Method == DeliveryMethod.ReliableOrdered &&
                    x.Msg is RelayStampedEnvelopeMsg relay && relay.BubbleId == active.BubbleId &&
                    relay.BubbleEpoch == active.BubbleEpoch && relay.InnerMsgType == MsgType.ItemRequest &&
                    relay.TrueSenderNetId == actor.NetId),
                    "ordinary guest inventory request actually forwarded to current simulator");
            }

            const uint operation = 18;
            var intent = new NativeWaterCommitWire.Intent(scope, actor.NetId, operation, fromId, from.PrefabIndex, intoId, into.PrefabIndex);
            var proposal = new Proposal(scope, actor.NetId, operation,
                new Endpoint(fromId, from.PrefabIndex, from.ItemRevision, from.Health),
                new Endpoint(intoId, into.PrefabIndex, into.ItemRevision, into.Health), 5f, .8f);
            var proposed = NativeWaterCommitWire.Pack(proposal);
            void Send(WorldClientSession s, WorldAdminEnvelopeMsg msg) => ScopedSend(host, s.SessionId, msg,
                PeerExt.InteractiveChannel);
            Send(actor, NativeWaterCommitWire.Pack(intent));
            Assert((actor != leader) == wire.Sent.Any(x => x.SessionId == leader.SessionId && x.Msg is WorldAdminEnvelopeMsg env &&
                NativeWaterCommitWire.TryIntent(env, out var got) && got.Matches(proposal) &&
                x.Channel == PeerExt.InteractiveChannel), "guest intent precedes inventory, local proposal needs no loopback");
            Assert(from.Health == sourceBefore && into.Health == targetBefore, "forwarding cannot alter either endpoint");
            if (!fastStow && !delayedPlacement)
            {
                Send(actor, proposed);
                Assert(from.Health == sourceBefore && into.Health == targetBefore, "non-leader proposal refused");
            }
            if (guestBelt && !acknowledgeFirst) Inventory(21, 1); // item request can reach the server before water proposal
            var joining = delayedPlacement ? ScopedBegin(host, cfg, wire, 63, spot,
                extraFeatures: HelloExtClientFeatures.NativeConsumptionV1) : default;
            wire.Sent.Clear();
            Send(leader, proposed);
            Assert(from.Health == sourceAfter && into.Health == 5f && from.ItemRevision == 2 && into.ItemRevision == 2,
                "after-images committed before any observer is sent a receipt");
            Assert(actor.PublicHands.Single().State.Revision == from.ItemRevision &&
                actor.PublicHands.Single().State.Health == from.Health,
                "same server commit updates the exact prior public hand sample without losing its pose");
            var receipts = wire.Sent.Where(x => x.Msg is WorldAdminEnvelopeMsg env &&
                NativeWaterCommitWire.TryCommit(env, out var receipt) && receipt.Source.Water == sourceAfter && receipt.Target.Water == 5f &&
                receipt.Heat.GetValueOrDefault() < .8f).ToArray();
            Assert(receipts.Length == 2 && receipts.Any(x => x.SessionId == leader.SessionId) &&
                receipts.Any(x => x.SessionId == observer.SessionId) && receipts.All(x => x.Channel == PeerExt.MarketChannel),
                "same accepted pair reaches simulator and other playing member on one ordered lane");
            if (delayedPlacement)
            {
                var ack = (WorldAdminEnvelopeMsg)receipts.Single(x => x.SessionId == leader.SessionId).Msg;
                ScopedSend(host, leader.SessionId, ack, PeerExt.MarketChannel);
                ItemStateMsg Stale(uint revision, uint owner) => new ItemStateMsg
                {
                    InstanceId = (int)fromId, PrefabIndex = from.PrefabIndex, Revision = revision,
                    HolderNetId = owner, InventorySlot = -1, Sold = true, Amount = 1f, Health = 4f,
                    Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = spot, Rot = Quaternion.identity,
                };
                ItemStream(leader, Stale(2, 0));
                Assert(from.Placement == ItemPlacementKind.WorldShore && from.Health == 3, "pending drop keeps new water");
                ItemStream(leader, Stale(3, actor.NetId));
                Assert(from.Placement == ItemPlacementKind.PlayerHand && from.ItemRevision == 3 &&
                    from.Health == 3 && into.Health == 5, "pickup succeeds without undoing a pour");
                Send(leader, ack);
                ItemStream(leader, Stale(4, actor.NetId), PeerExt.BulkStateChannel);
                Assert(from.Health == 3 && into.Health == 5, "a late bulk sample cannot cross the ordered ACK");
                ScopedSceneReady(host, joining);
                var projected = wire.Sent.Where(x => x.SessionId == joining.Session && x.Msg is WorldAdminEnvelopeMsg body &&
                    NativeWaterCommitWire.TryDetached(body, out _)).ToArray();
                Assert(projected.Length == 1 && projected[0].Channel == PeerExt.InteractiveChannel &&
                    NativeWaterCommitWire.TryDetached((WorldAdminEnvelopeMsg)projected[0].Msg, out var end) &&
                    end.After.Instance == intoId && end.After.Water == 5, "only the visible kettle is in catch-up");
                host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(),host.Receipts.Snapshot());
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world,out var reopened,out _,out _) &&
                    reopened.Items[fromId].Health == 3 && reopened.Items[intoId].Health == 5, "checkpoint conserves water");
                var drink = EatDrink(NativeEatDrinkKind.Drink, host.Database.WorldEpoch, actor.SessionId,
                    actor.ConsumeOperation, 1, from);
                ScopedSend(host, actor.SessionId, ConsumeIntent(drink));
                Assert(host.Database.Items[fromId].Health < 3 && !wire.Sent.Any(x => x.SessionId == joining.Session &&
                    x.Msg is BubbleControlEnvelopeMsg e && e.SubType == NativeConsumptionWire.PublicItem),
                    "drink after fence commits without leaking the private hand");
                ScopedSend(host, joining.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, joining)));
                Assert(host.Sessions.ById[joining.Session].Stage == PeerJoinStage.Playing, "pour and drink did not invalidate join");
                return;
            }
            if (fastStow)
            {
                var ack = (WorldAdminEnvelopeMsg)receipts.Single(x => x.SessionId == leader.SessionId).Msg;
                if (acknowledgeFirst) Send(leader, ack); // simulator projected before the later belt action
                wire.Sent.Clear();
                if (acknowledgeFirst) Inventory(21, 1);
                ItemStateMsg BeltSnapshot(uint revision, int slot, uint sequence, float water) => new ItemStateMsg
                {
                    InstanceId = (int)fromId, PrefabIndex = from.PrefabIndex, Revision = revision,
                    HolderNetId = actor.NetId, InventorySlot = slot, Sold = true, Amount = 1f, Health = water,
                    Requester = guestBelt ? actor.NetId : 0u, RequestId = guestBelt ? sequence : 0u,
                    Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = spot, Rot = Quaternion.identity,
                };
                ItemStream(leader, BeltSnapshot(acknowledgeFirst ? 1u : 2u, 1, 21, sourceBefore));
                var relayed = wire.Sent.Where(x => x.Msg is ItemStateMsg row && row.InstanceId == (int)fromId).ToArray();
                Assert(relayed.Length == 1 && relayed[0].SessionId == observer.SessionId &&
                    relayed[0].Channel == PeerExt.InteractiveChannel && relayed[0].Method == DeliveryMethod.ReliableOrdered &&
                    relayed[0].Msg is ItemStateMsg corrected && corrected.Health == sourceAfter && corrected.Revision == 2 &&
                    corrected.InventorySlot == 1 && corrected.HolderNetId == actor.NetId,
                    "ordinary corrected placement relays canonical water to the other peer, never as an owner-only private echo");
                Assert(from.Placement == ItemPlacementKind.PlayerBelt &&
                    host.Database.Players[actor.PlayerId].BeltItemIds[1] == fromId &&
                    from.ItemRevision == 2 && from.Health == sourceAfter && into.Health == 5f,
                    "local or correlated guest stow updates the exact owner's belt without restoring pre-pour water");
                var saved = host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
                Assert(saved != null && CheckpointWriter.TryLoadLatestValidReadOnly(world, out var reopened, out _, out _) &&
                    reopened.Players[actor.PlayerId].BeltItemIds[1] == fromId &&
                    reopened.Items[fromId].Placement == ItemPlacementKind.PlayerBelt &&
                    reopened.Items[fromId].HolderPlayerId == actor.PlayerId && reopened.Items[fromId].Health == sourceAfter,
                    "verified checkpoint retains the stowed bottle and the committed quantity for rejoin");

                host.Tick(host.ClockMs + 1600);
                Assert(!wire.Sent.Any(x => x.Msg is WorldAdminEnvelopeMsg env &&
                    NativeWaterCommitWire.TryDetached(env, out var part) && part.After.Instance == fromId),
                    "no private belt scalar is broadcast while its owner has it stowed");
                Inventory(22, -1);
                ItemStream(leader, BeltSnapshot(3, -1, 22, sourceBefore));
                Assert(from.Placement == ItemPlacementKind.PlayerHand && from.HolderPlayerId == actor.PlayerId &&
                    host.Database.Players[actor.PlayerId].BeltItemIds[1] == 0 &&
                    from.ItemRevision == 3 && from.Health == sourceAfter,
                    "same-session withdrawal keeps both legal new custody and the committed scalar");

                if (!acknowledgeFirst) Send(leader, ack);
                ItemStream(leader, BeltSnapshot(4, -1, 22, sourceBefore));
                Assert(from.ItemRevision == 3 && from.Health == sourceAfter,
                    "unfinished public withdrawal replay cannot be unfenced by the old pair ACK or a larger revision");
                CapturingTransport.CapturedPacket MarketCutAfterTick()
                {
                    wire.Sent.Clear();
                    // ClockMs is wall elapsed time; previous fixture Tick calls
                    // already advanced the host's monotonic logical offset.
                    host.Tick(host.CurrentLogicMsExternal() + 1600);
                    var live = host.Clusterer.CurrentBubbles[actor.Routing.BubbleId];
                    var current = new Scope(host.Database.WorldEpoch, live.BubbleId, live.BubbleEpoch, live.LeaderNetId);
                    var cut = wire.Sent.Single(x => x.SessionId == leader.SessionId && x.Msg is WorldAdminEnvelopeMsg env &&
                        NativeWaterCommitWire.TryDetached(env, out var part) && part.After.Instance == fromId &&
                        part.After.Revision == 3 && part.After.Water == sourceAfter);
                    NativeWaterCommitWire.TryDetached((WorldAdminEnvelopeMsg)cut.Msg, out var exact);
                    Assert(cut.Channel == PeerExt.MarketChannel && cut.Method == DeliveryMethod.ReliableOrdered,
                        $"withdrawal cut uses ordered market lane (got channel={cut.Channel}, method={cut.Method})");
                    Assert(exact.Actor == actor.NetId && exact.Operation == operation && exact.After.Prefab == from.PrefabIndex,
                        $"withdrawal cut binds exact actor, operation and prefab (got {exact.Actor}/{exact.Operation}/{exact.After.Prefab}, expected {actor.NetId}/{operation}/{from.PrefabIndex})");
                    Assert(exact.Authority.Matches(current), $"withdrawal cut scope current (got {exact.Authority.Bubble}:{exact.Authority.Epoch}/{exact.Authority.Leader}, expected {current.Bubble}:{current.Epoch}/{current.Leader})");
                    Assert(from.Placement == ItemPlacementKind.PlayerHand && from.VesselId == Guid.Empty &&
                        from.HolderPlayerId == actor.PlayerId && from.Health == sourceAfter,
                        "the exact public shore-held owner and committed volume survive replay routing");
                    return cut;
                }

                var firstCut = MarketCutAfterTick();
                var cut = MarketCutAfterTick(); // simulate still waiting for the first observation
                Assert(((WorldAdminEnvelopeMsg)firstCut.Msg).Payload.SequenceEqual(((WorldAdminEnvelopeMsg)cut.Msg).Payload),
                    "unobserved public shore-held withdrawal retries the exact same scoped after-image");
                ScopedSend(host, leader.SessionId, cut.Msg, PeerExt.MarketChannel);
                ItemStream(leader, BeltSnapshot(4, -1, 22, sourceBefore));
                Assert(from.ItemRevision == 3 && from.Health == sourceAfter,
                    "an ACK on the independently ordered market lane cannot release a custody cut");
                Send(leader, (WorldAdminEnvelopeMsg)cut.Msg);

                ItemStream(leader, BeltSnapshot(3, -1, 22, sourceBefore));
                Assert(from.ItemRevision == 3 && from.Health == sourceAfter,
                    "an equal-cut delayed snapshot cannot overwrite the acknowledged public quantity");
                ItemStream(leader, BeltSnapshot(4, -1, 22, sourceBefore), PeerExt.BulkStateChannel);
                Assert(from.ItemRevision == 3 && from.Health == sourceAfter,
                    "an earlier semantic snapshot detached from Interactive ordering cannot advance the scalar after ACK");
                ItemStream(leader, BeltSnapshot(5, -1, 22, 2f));
                Assert(from.ItemRevision == 5 && from.Health == 2f,
                    "an observed withdrawal does not permanently block later native water changes");
                return;
            }
            Send(leader, proposed);
            Assert(from.Health == 3f && into.Health == 5f && from.ItemRevision == 2 && into.ItemRevision == 2,
                "proposal replay cannot repeat the transfer");
            wire.Sent.Clear();
            Send(actor, NativeWaterCommitWire.Pack(intent));
            Assert(!wire.Sent.Any(x => x.Msg is WorldAdminEnvelopeMsg env && NativeWaterCommitWire.TryIntent(env, out _)),
                "duplicate intent cannot replace the original pair while its acknowledgement is pending");
            var late = new ItemStateMsg { InstanceId = (int)intoId, PrefabIndex = into.PrefabIndex, Sold = true,
                Revision = 3, Frame = CoordFrame.World, Pos = spot, Rot = Quaternion.identity, Details = new ItemDetails
                { RecipeKind = 2, Water = 4f, HasCookable = true, CookHeat = .8f } };
            ScopedSend(host, leader.SessionId, late);
            Assert(into.Health == 5f && into.ItemRevision == 2,
                "same producer cannot use a later revision to rewrite committed water before the echo ACK");
            wire.Sent.Clear();
            host.Tick(host.ClockMs + 1600);
            var replay = wire.Sent.Where(x => x.Msg is WorldAdminEnvelopeMsg env &&
                NativeWaterCommitWire.TryCommit(env, out var receipt) && receipt.Source.Water == 3f &&
                receipt.Target.Water == 5f).ToArray();
            Assert(replay.Length == 2 && from.ItemRevision == 2 && into.ItemRevision == 2,
                "no leader ACK replays the original committed after-image without another transfer");
            if (nominalNoAck)
            {
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var pending = (System.Collections.IDictionary)typeof(WorldServerHost).GetField("_pendingNativeWaterEchoes", flags).GetValue(host);
                var parked = (System.Collections.Generic.ISet<uint>)typeof(WorldServerHost).GetField("_parkedNativeWater", flags).GetValue(host);
                host.Tick(host.ClockMs + 19000);
                Assert(pending.Count == 1 && parked.Count == 0,
                    "live route continues receiving paired retries during normal ACK grace");
                host.Tick(host.ClockMs + 33000);
                Assert(pending.Count == 0 && parked.Contains(fromId) && parked.Contains(intoId) &&
                    from.Health == 3f && into.Health == 5f,
                    "loaded-status uncertainty cannot occupy the bounded paired queue forever");
                ActiveBubble liveBubble = host.Clusterer.CurrentBubbles.Values.Single(x =>
                    x.MemberNetIds.Contains(a.NetId) && x.MemberNetIds.Contains(b.NetId));
                var currentProducer = a.NetId == liveBubble.LeaderNetId ? a : b;
                ScopedSend(host, currentProducer.SessionId, late);
                Assert(into.Health == 5f && into.ItemRevision == 2,
                    "demoted endpoint continues fencing conflicting newer scalar pictures");
                wire.Sent.Clear();
                host.Tick(host.ClockMs + 35000);
                var detached = wire.Sent.Where(x => x.SessionId == currentProducer.SessionId).Select(x => x.Msg)
                    .OfType<WorldAdminEnvelopeMsg>().Where(e => NativeWaterCommitWire.TryDetached(e, out _)).ToArray();
                Assert(detached.Length == 2 && !wire.Sent.Any(x => x.Msg is WorldAdminEnvelopeMsg e &&
                    NativeWaterCommitWire.TryCommit(e, out _)), "demotion retries only independently fenced after-images");
                foreach (var e in detached) Send(currentProducer, e);
                Assert(parked.Count == 0 && pending.Count == 0 && from.Health == 3f && into.Health == 5f,
                    "absolute ACKs release both item fences without committing the operation again");
            }
            else if (noRoute)
            {
                from.Placement = ItemPlacementKind.WorldShore;
                from.HolderPlayerId = System.Guid.Empty;
                from.LocalPos = spot + new Vector3(15000, 0, 0);
                wire.Sent.Clear();
                host.Tick(host.ClockMs + 5000);
                var publicEcho = wire.Sent.Where(x => x.SessionId == leader.SessionId).Select(x => x.Msg)
                    .OfType<WorldAdminEnvelopeMsg>().Single(e => NativeWaterCommitWire.TryDetached(e, out var d) && d.Target);
                // Both routes can briefly return before an independently delivered receipt is acknowledged.
                var far = from.LocalPos;
                from.LocalPos = spot;
                wire.Sent.Clear();
                host.Tick(host.ClockMs + 6900);
                Assert(!wire.Sent.Any(x => x.Msg is WorldAdminEnvelopeMsg e &&
                        NativeWaterCommitWire.TryCommit(e, out _)) &&
                    wire.Sent.Count(x => x.SessionId == leader.SessionId && x.Msg is WorldAdminEnvelopeMsg e &&
                        NativeWaterCommitWire.TryDetached(e, out _)) == 2,
                    "an independently delivered endpoint cannot be reblocked by a combined retry");
                from.LocalPos = far;
                Send(leader, publicEcho);
                host.Tick(host.ClockMs + 8600);

                wire.Sent.Clear();
                host.Tick(host.ClockMs + 25000);
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var pending = (System.Collections.IDictionary)typeof(WorldServerHost).GetField("_pendingNativeWaterEchoes", flags).GetValue(host);
                var parked = (System.Collections.Generic.ISet<uint>)typeof(WorldServerHost).GetField("_parkedNativeWater", flags).GetValue(host);
                Assert(pending.Count == 0 && parked.Contains(fromId) && from.Health == 3f && into.Health == 5f,
                    "absent side releases paired slot without changing either accepted amount");
                Assert(!wire.Sent.Any(x => x.Msg is WorldAdminEnvelopeMsg e &&
                    NativeWaterCommitWire.TryDetached(e, out var d) && d.After.Instance == fromId),
                    "no route does not send an endpoint into the wrong bubble");

                from.Placement = ItemPlacementKind.PlayerHand;
                from.HolderPlayerId = actor.PlayerId;
                wire.Sent.Clear();
                host.Tick(host.ClockMs + 27000);
                var resumed = wire.Sent.Where(x => x.SessionId == leader.SessionId).Select(x => x.Msg)
                    .OfType<WorldAdminEnvelopeMsg>().Single(e => NativeWaterCommitWire.TryDetached(e, out var d) &&
                        !d.Target && d.After.Instance == fromId && d.After.Water == 3f);
                Assert(NativeWaterCommitWire.TryDetached(resumed, out var recovered), "restored route echo decodes");
                Send(recovered.Authority.Leader == a.NetId ? a : b, resumed);
                Assert(!parked.Contains(fromId) && pending.Count == 0,
                    "canonical endpoint echo on route return releases its parked fence");
                host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            }
            else if (privateBelt)
            {
                from.Placement = ItemPlacementKind.PlayerBelt;
                from.SlotKey = 0;
                host.Database.Players[actor.PlayerId].BeltItemIds[0] = fromId;
                wire.Sent.Clear();
                host.Tick(host.ClockMs + 4300);
                Assert(!wire.Sent.Any(x => x.Msg is WorldAdminEnvelopeMsg env &&
                    (NativeWaterCommitWire.TryCommit(env, out _) ||
                        NativeWaterCommitWire.TryDetached(env, out var d) && d.After.Instance == fromId)),
                    "replay never puts the private endpoint ID back on a bubble channel");
                var publicEcho = wire.Sent.Where(x => x.SessionId == leader.SessionId).Select(x => x.Msg)
                    .OfType<WorldAdminEnvelopeMsg>().Single(e => NativeWaterCommitWire.TryDetached(e, out var d) &&
                        d.Target && d.After.Instance == intoId && d.After.Water == 5f);
                Send(leader, publicEcho);
                Assert(from.Health == 3f && host.Database.Players[actor.PlayerId].BeltItemIds[0] == fromId,
                    "private owner checkpoint still contains the canonical after-image");
                var saved = host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
                Assert(saved != null && CheckpointWriter.TryLoadLatestValidReadOnly(world,
                        out var reopened, out _, out var selected) && selected.Generation == saved.Generation &&
                    reopened.Players[actor.PlayerId].BeltItemIds[0] == fromId &&
                    reopened.Items[fromId].Placement == ItemPlacementKind.PlayerBelt &&
                    reopened.Items[fromId].HolderPlayerId == actor.PlayerId &&
                    reopened.Items[fromId].Health == 3f && reopened.Items[intoId].Health == 5f,
                    "reopening the verified checkpoint preserves private ownership and both canonical after-images");

                // Restore public custody in the fixture, using the existing canonical revision.
                // A second no-op on the full kettle proves the private endpoint did not pin the pair.
                from.Placement = ItemPlacementKind.PlayerHand;
                host.Database.Players[actor.PlayerId].BeltItemIds[0] = 0;
                var again = new NativeWaterCommitWire.Intent(scope, actor.NetId, 20, fromId, from.PrefabIndex, intoId, into.PrefabIndex);
                Send(actor, NativeWaterCommitWire.Pack(again));
                Send(leader, NativeWaterCommitWire.Pack(new Proposal(scope, actor.NetId, 20,
                    new Endpoint(fromId, from.PrefabIndex, from.ItemRevision, from.Health),
                    new Endpoint(intoId, into.PrefabIndex, into.ItemRevision, into.Health), 5f, .64f)));
                Assert(from.ItemRevision == 3 && into.ItemRevision == 3 && from.Health == 3f && into.Health == 5f,
                    "parking the receipt did not hold either endpoint hostage");
                return;
            }
            if (!noRoute && !nominalNoAck && split)
            {
                actor.Routing.RealPos = spot + new Vector3(5000, 0, 0);
                host.StepClustering(5000, forceRun: true);
                host.StepClustering(20000, forceRun: true);
                Assert(actor.Routing.BubbleId != leader.Routing.BubbleId, "source holder actually split from the shore target");
                wire.Sent.Clear();
                host.Tick(host.ClockMs + 25000);
                var detach = wire.Sent.Where(x => x.Msg is WorldAdminEnvelopeMsg env &&
                    NativeWaterCommitWire.TryDetached(env, out _)).ToArray();
                var outSource = (WorldAdminEnvelopeMsg)detach.Single(x => x.SessionId == actor.SessionId).Msg;
                var outTarget = (WorldAdminEnvelopeMsg)detach.Single(x => x.SessionId == leader.SessionId).Msg;
                Assert(NativeWaterCommitWire.TryDetached(outSource, out var ds) && !ds.Target &&
                    ds.After.Instance == fromId && ds.After.Water == 3f && ds.Authority.Bubble == actor.Routing.BubbleId &&
                    NativeWaterCommitWire.TryDetached(outTarget, out var dt) && dt.Target &&
                    dt.After.Instance == intoId && dt.After.Water == 5f && dt.Authority.Bubble == leader.Routing.BubbleId,
                    "both detached echoes target the endpoint's new actual scope, retaining canonical water");
                Send(actor, outSource);
                wire.Sent.Clear();
                host.Tick(host.ClockMs + 27000);
                Assert(!wire.Sent.Any(x => x.SessionId == actor.SessionId && x.Msg is WorldAdminEnvelopeMsg e &&
                        NativeWaterCommitWire.TryDetached(e, out _)) &&
                    wire.Sent.Any(x => x.SessionId == leader.SessionId && x.Msg is WorldAdminEnvelopeMsg e &&
                        NativeWaterCommitWire.TryDetached(e, out _)),
                    "one split ACK clears only its own scalar fence");
                Send(leader, outTarget);
            }
            else if (!noRoute && !nominalNoAck) Send(leader, (WorldAdminEnvelopeMsg)replay.Single(x => x.SessionId == leader.SessionId).Msg);
            wire.Sent.Clear();
            host.Tick(host.ClockMs + (nominalNoAck ? 37000 : split ? 29000 : 1600));
            Assert(!wire.Sent.Any(x => x.Msg is WorldAdminEnvelopeMsg env && (NativeWaterCommitWire.TryCommit(env, out _) || NativeWaterCommitWire.TryDetached(env, out _))),
                "exact ack terminates scoped receipt replay");
            if (!split && !privateBelt && !noRoute && !nominalNoAck)
            {
                Send(actor, NativeWaterCommitWire.Pack(intent));
                Assert(!wire.Sent.Any(x => x.Msg is WorldAdminEnvelopeMsg env && NativeWaterCommitWire.TryIntent(env, out _)),
                    "the last accepted operation still cannot be repeated after the pair acknowledgement");
                Send(actor, NativeWaterCommitWire.Pack(new NativeWaterCommitWire.Intent(scope, actor.NetId, operation + 1,
                    fromId, from.PrefabIndex, intoId, into.PrefabIndex)));
                Assert(wire.Sent.Any(x => x.Msg is WorldAdminEnvelopeMsg env && NativeWaterCommitWire.TryIntent(env, out var next) &&
                    next.Operation == operation + 1), "a legitimate next request can use the settled pair");
            }
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
        }
        using var reloaded = new WorldServerHost(world, new CapturingTransport(), cfg);
        Assert(reloaded.Database.Items[fromId].Health == 3f && reloaded.Database.Items[intoId].Health == 5f,
            "restart restores both quantities together");
    }
}
