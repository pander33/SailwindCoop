using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using static SailwindCoop.Net.NativeWaterProjection;

internal static partial class Program
{
    private static void RunNativeWaterSmoke(string root)
    {
        RunDurableNativeWaterTests(root);
        Test("Native water exact scoped proposal, commit before playing peers' echo", () => TestAtomicNativeWater(root));
        Test("Native water accepted endpoints converge after splitting scopes", () => TestAtomicNativeWater(root, split: true));
        Test("Native water receipt cannot disclose an endpoint moved to a private belt", () => TestAtomicNativeWater(root, privateBelt: true));
        Test("Native water parks long-unrouted endpoints and reprojects on return", () => TestAtomicNativeWater(root, noRoute: true));
        Test("Native water retires unacknowledged paired slot with a live route", () => TestAtomicNativeWater(root, nominalNoAck: true));
    }

    private static void TestAtomicNativeWater(string root, bool split = false, bool privateBelt = false, bool noRoute = false, bool nominalNoAck = false)
    {
        var cfg = new ServerConfig { WorldId = split ? "atomic-native-water-split" : privateBelt ? "atomic-native-water-private" : noRoute ? "atomic-native-water-no-route" : nominalNoAck ? "atomic-native-water-unacked" : "atomic-native-water", Port = 0, RequireScopedAuthorityV1 = true, AtomicNativeWater = true };
        var wire = new CapturingTransport();
        uint fromId, intoId;
        string world = Path.Combine(root, cfg.WorldId);
        using (var host = new WorldServerHost(world, wire, cfg))
        {
            Vector3 spot = host.Database.DefaultSpawnPos;
            WorldClientSession Join(uint sid)
            {
                var key = ScopedBegin(host, cfg, wire, sid, spot);
                ScopedSceneReady(host, key);
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
                var session = host.Sessions.ById[sid];
                Assert(session.Stage == PeerJoinStage.Playing, "fully admitted water participant");
                return session;
            }

            var a = Join(61);
            var b = Join(62);
            host.Tick(host.ClockMs + 500);
            var active = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a.NetId) && x.MemberNetIds.Contains(b.NetId));
            var leader = a.NetId == active.LeaderNetId ? a : b;
            var actor = leader == a ? b : a;
            var scope = new Scope(host.Database.WorldEpoch, active.BubbleId, active.BubbleEpoch, active.LeaderNetId);
            fromId = host.Database.AllocateItemId();
            intoId = host.Database.AllocateItemId();
            var from = new ItemRecord { ItemId = fromId, PrefabIndex = 40, Health = 4f, Amount = 1f,
                Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actor.PlayerId };
            var into = new ItemRecord { ItemId = intoId, PrefabIndex = 382, Health = 4f,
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
            const uint operation = 18;
            var intent = new NativeWaterCommitWire.Intent(scope, actor.NetId, operation, fromId, from.PrefabIndex, intoId, into.PrefabIndex);
            var proposal = new Proposal(scope, actor.NetId, operation,
                new Endpoint(fromId, from.PrefabIndex, from.ItemRevision, from.Health),
                new Endpoint(intoId, into.PrefabIndex, into.ItemRevision, into.Health), 5f, .8f);
            var proposed = NativeWaterCommitWire.Pack(proposal);
            void Send(WorldClientSession s, WorldAdminEnvelopeMsg msg) => ScopedSend(host, s.SessionId, msg, PeerExt.MarketChannel);
            Send(actor, NativeWaterCommitWire.Pack(intent));
            Assert(wire.Sent.Any(x => x.SessionId == leader.SessionId && x.Msg is WorldAdminEnvelopeMsg env &&
                NativeWaterCommitWire.TryIntent(env, out var got) && got.Matches(proposal) &&
                x.Channel == PeerExt.MarketChannel), "authenticated intent reaches the exact leader");
            Assert(from.Health == 4f && into.Health == 4f, "forwarding cannot alter either endpoint");
            Send(actor, proposed);
            Assert(from.Health == 4f && into.Health == 4f, "non-leader proposal refused");
            wire.Sent.Clear();
            Send(leader, proposed);
            Assert(from.Health == 3f && into.Health == 5f && from.ItemRevision == 2 && into.ItemRevision == 2,
                "after-images committed before any observer is sent a receipt");
            Assert(actor.PublicHands.Single().State.Revision == from.ItemRevision &&
                actor.PublicHands.Single().State.Health == from.Health,
                "same server commit updates the exact prior public hand sample without losing its pose");
            var receipts = wire.Sent.Where(x => x.Msg is WorldAdminEnvelopeMsg env &&
                NativeWaterCommitWire.TryCommit(env, out var receipt) && receipt.Source.Water == 3f && receipt.Target.Water == 5f &&
                receipt.Heat.GetValueOrDefault() < .8f).ToArray();
            Assert(receipts.Length == 2 && receipts.Any(x => x.SessionId == leader.SessionId) &&
                receipts.Any(x => x.SessionId == actor.SessionId) && receipts.All(x => x.Channel == PeerExt.MarketChannel),
                "same accepted pair reaches proposer and other playing member on one ordered lane");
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