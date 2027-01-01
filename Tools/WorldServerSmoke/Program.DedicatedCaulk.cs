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
    private static void RunDedicatedCaulkSmoke(string root)
    {
        Test("Native caulk arithmetic spends only the hull capacity it actually fills", TestCaulkConservation);
        Test("Dedicated sends one current caulk intent and commits the exact pair, never a delayed or duplicate receipt",
            () => TestDedicatedCaulkRoute(root));
        Test("Dedicated leader uses the same server-stamped pair; disconnect before commit writes neither half",
            () => TestDedicatedCaulkRoute(root, self: true));
    }

    private static void TestCaulkConservation()
    {
        Assert(CaulkMath.TrySpend(0.25f, 40f, 8f, 10f, 2f, out float filled, out float remaining, out float spent) &&
            (filled, remaining, spent) == (10f, 8f, 2f), "native capacity is hullDamage*waterUnitsCapacity");
        Assert(!CaulkMath.TrySpend(0.25f, 40f, filled, 10f, 2f, out float final, out float spare, out spent) &&
            (final, spare, spent) == (10f, 10f, 0f), "second concurrent player does not overfill or spend");
        Assert(CaulkMath.TrySpend(0.25f, 40f, 8f, 0.5f, 2f, out filled, out remaining, out spent) &&
            (filled, remaining, spent) == (8.5f, 0f, 0.5f), "limited valid source applies a partial repair");
        Assert(CaulkMath.TrySpend(0.25f, 40f, 9.5f, 10f, 2f, out filled, out remaining, out spent) &&
            (filled, remaining, spent) == (10f, 9.5f, 0.5f), "unused request remains in the source stack");
        Assert(CaulkMath.TrySpend(0.25f, 40f, 9.9f, 0.1f, 0.1f, out filled, out remaining, out spent) &&
            filled <= 10f && remaining >= 0f && spent <= 0.1f && Math.Abs((filled - 9.9f) - (0.1f - remaining)) < 1e-6f,
            "non-integral native unit sizes do not overfill, overspend or waste a usable fractional stack");
        foreach (float invalid in new[] { -1f, 0f, 0.01f, float.NaN, float.PositiveInfinity })
            Assert(!CaulkMath.TrySpend(0.25f, 40f, 8f, 10f, invalid, out _, out _, out _),
                "invalid or negligible input is not a debit");
    }

    private static void TestDedicatedCaulkRoute(string root, bool self = false)
    {
        const uint leaderSid = 81, actorSid = 82, secondSid = 83, observerSid = 84;
        var cfg = new ServerConfig { WorldId = self ? "dedicated-caulk-self" : "dedicated-caulk-v1", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        var center = new Vector3(20f, 0f, 15f);
        var vessel = host.Database.AddStarterVessel(10, center);
        vessel.HullDamage = 0.25f;
        vessel.Oakum = 8f;
        WorldClientSession Join(uint sid, string name, bool enabled = true, string proof = NativeCaulkCatalog.ContractDigest,
            string version = "1.0.5", bool expectCaulk = true)
        {
            var identity = IdentityCrypto.GenerateIdentity();
            var actor = host.Database.GetOrCreatePlayer(identity.PlayerId, name, "");
            actor.SupportKind = SupportAnchorKind.Shore;
            actor.SupportPos = center;
            uint netId = AuthenticateModClient(host, tx, sid, identity, name, null,
                out bool denied, gameVersion: version,
                coreFeatures: enabled ? HelloExtClientFeatures.DedicatedCaulkV1 : HelloExtClientFeatures.None,
                nativeCaulkCatalog: proof);
            Assert(!denied && netId != 0, "client joins");
            var session = host.SessionsByIdInternal[sid];
            var ack = tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Last(a => a.Mode == 1);
            var writer = new NetDataWriter();
            ack.Serialize(writer);
            var copy = new HelloExtAckMsg();
            copy.Deserialize(new NetDataReader(writer.CopyData()));
            Assert(session.SupportsDedicatedCaulk == expectCaulk && copy.DedicatedCaulkV1 == expectCaulk,
                "CAP11 is negotiated, serialized, and optional for an old observer");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = center, Rot = Quaternion.identity });
            return session;
        }
        var leader = Join(leaderSid, "Hull simulator");
        var first = Join(actorSid, "First caulker");
        var second = Join(secondSid, "Second caulker");
        Join(85, "Missing prefab evidence", proof: "", expectCaulk: false);
        var mismatch = Join(86, "Changed caulking evidence", proof: new string('a',64), expectCaulk: false);
        Join(87, "Compatible patch", version: "1.0.71");
        Join(88, "Original CAP11", proof: NativeCaulkCatalog.Legacy104Digest, version: "1.0.4");
        Join(89, "Old proof is not a new game proof", proof: NativeCaulkCatalog.Legacy104Digest, expectCaulk: false);
        Join(90, "Different native family", version: "1.1.0", expectCaulk: false);
        host.Tick(host.ClockMs + 2000L);
        ActiveBubble Bubble() => host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(first.NetId));
        Assert(Bubble().LeaderNetId == leader.NetId && Bubble().SimulatedBoatIndices.Contains(vessel.BoatIndex),
            "all interact with the same authority and native hull");
        ItemRecord Own(WorldClientSession holder, uint item) => host.Database.Items[item] = new ItemRecord
        {
            ItemId = item, PrefabIndex = NativeCaulkCatalog.OakumPrefab, Amount = 10f, HolderPlayerId = holder.PlayerId,
            Placement = ItemPlacementKind.PlayerHand, IsSold = true,
        };
        var oakum1 = Own(first, 801);
        var oakum2 = Own(second, 802);
        ItemOperationRequestMsg Intent(uint request, ItemRecord oakum) => new ItemOperationRequestMsg
        {
            WorldEffects = ItemOperationBody.Caulk, OperationId = request, CaulkAmount = 2,
            CaulkTarget = new CaulkIntent(host.Database.WorldEpoch, Bubble().BubbleId, Bubble().BubbleEpoch,
                vessel.BoatIndex, vessel.Generation, 1345, (int)oakum.ItemId, oakum.PrefabIndex),
        };
        ItemOperationResultMsg Simulate(ItemOperationRequestMsg request, ItemRecord oakum, uint stampedActor)
        {
            var result = new ItemOperationResultMsg { WorldEffects = ItemOperationBody.Caulk,
                CaulkTarget = request.CaulkTarget, OperationId = request.OperationId, Actor = stampedActor,
                Status = ItemOperationBody.MissingTarget };
            if (CaulkMath.TrySpend(vessel.HullDamage, 40f, vessel.Oakum, oakum.Amount, request.CaulkAmount,
                out float filled, out float remaining, out float spent))
            {
                result.Status = ItemOperationBody.Applied;
                result.CaulkAmount = spent;
                result.CaulkUnits = 40f;
                result.Changed = new[] { new ItemStateMsg
                {
                    InstanceId = (int)oakum.ItemId, PrefabIndex = oakum.PrefabIndex, Sold = true,
                    Amount = remaining, Revision = oakum.ItemRevision + 1, InventorySlot = -1, CargoPort = -1, HolderNetId = stampedActor,
                    Requester = stampedActor, RequestId = request.OperationId, Tick = 2, Rot = Quaternion.identity
                }};
                result.Hull = new[] { new BoatDamageStateMsg
                {
                    Generation = request.CaulkTarget.Generation, BoatIndex = request.CaulkTarget.Boat,
                    LayoutHash = request.CaulkTarget.LayoutHash, Revision = 5, Tick = 2, HullDamage = vessel.HullDamage, Oakum = filled
                }};
            }
            return result;
        }
        RelayStampedEnvelopeMsg[] Requests() => tx.Sent.Where(p => p.SessionId == leaderSid).Select(p => p.Msg)
            .OfType<RelayStampedEnvelopeMsg>().Where(env => env.InnerMsgType == MsgType.ItemOperationRequest).ToArray();
        ItemOperationResultMsg[] Results() => tx.Sent.Select(p => p.Msg).OfType<ItemOperationResultMsg>().ToArray();
        var unverifiedOakum = Own(mismatch, 805);
        tx.Sent.Clear();
        SendModWireMsg(host, 86, Intent(199, unverifiedOakum));
        Assert(Requests().Length == 0 && unverifiedOakum.Amount == 10f && vessel.Oakum == 8f,
            "a joined observer with mismatched caulking evidence cannot debit its own stack or the hull");
        if (self)
        {
            var held = Own(leader, 803);
            var paid = Intent(200, held);
            tx.Sent.Clear();
            SendModWireMsg(host, leaderSid, paid);
            var toSelf = Requests().Single();
            Assert(toSelf.TrueSenderNetId == leader.NetId && toSelf.BubbleId == Bubble().BubbleId &&
                toSelf.BubbleEpoch == Bubble().BubbleEpoch && held.Amount == 10f && vessel.Oakum == 8f,
                "leader's own action reaches it as an authenticated server grant with no pre-spend");
            var request = (ItemOperationRequestMsg)Protocol.ReadBody(MsgType.ItemOperationRequest, new NetDataReader(toSelf.InnerPayload));
            var settled = Simulate(request, held, leader.NetId);
            SendModWireMsg(host, leaderSid, settled);
            Assert(held.Amount == 8f && vessel.Oakum == 10f &&
                tx.Sent.Any(p => p.SessionId == leaderSid && p.Msg is ItemOperationResultMsg q && q.HasCaulk &&
                    q.OperationId == paid.OperationId && q.Status == ItemOperationBody.Applied),
                "leader receives the committed absolute pair through the same receipt path");

            SendModWireMsg(host, leaderSid, new ItemOperationResultMsg
            {
                WorldEffects = ItemOperationBody.Caulk, OperationId = paid.OperationId, Actor = leader.NetId,
                CaulkTarget = paid.CaulkTarget, Status = ItemOperationBody.CaulkProjected,
                CaulkProjectionTick = 10, CaulkHullRevision = settled.Hull[0].Revision,
                CaulkSourceRevision = settled.Changed[0].Revision,
            });
            vessel.Oakum = 8f;
            var interrupted = Intent(201, held);
            tx.Sent.Clear();
            SendModWireMsg(host, leaderSid, interrupted);
            Assert(Requests().Length == 1, "second leader-owned stack transaction was granted");
            var uncommitted = Simulate(interrupted, held, leader.NetId);
            host.OnPeerDisconnected(leaderSid, "fixture simulator leaves before proposal");
            host.Tick(host.ClockMs + 2000L);
            SendModWireMsg(host, leaderSid, uncommitted);
            Assert(held.Amount == 8f && vessel.Oakum == 8f,
                "disconnect and delayed delivery cannot debit the stack or fill the hull separately");
            return;
        }
        var food = Own(first, 804);
        food.PrefabIndex = 54; // verified native food, also in the durable-consumption allowlist
        tx.Sent.Clear();
        SendModWireMsg(host, actorSid, Intent(100, food));
        Assert(Requests().Length == 0 && Results().Single().Status == ItemOperationBody.MissingTarget &&
            food.Amount == 10f && vessel.Oakum == 8f,
            "non-oakum held consumable cannot obtain a grant, even with exact identity and a verified client");
        // A remote actor can disconnect after the grant, before the active leader submits its proposal.
        var departed = host.SessionsByIdInternal[87];
        var departedOakum = Own(departed, 807);
        var interruptedRemote = Intent(201, departedOakum);
        tx.Sent.Clear();
        SendModWireMsg(host, 87, interruptedRemote);
        Assert(Requests().Length == 1, "remote actor receives a grant before disconnect");
        var uncommittedRemote = Simulate(interruptedRemote, departedOakum, departed.NetId);
        host.OnPeerDisconnected(87, "fixture actor leaves before proposal");
        tx.Sent.Clear();
        SendModWireMsg(host, leaderSid, uncommittedRemote);
        Assert(departedOakum.Amount == 10f && vessel.Oakum == 8f &&
            tx.Sent.Any(p => p.SessionId == leaderSid && p.Msg is ItemOperationResultMsg q &&
                q.OperationId == interruptedRemote.OperationId && q.Actor == departed.NetId &&
                q.CaulkTarget.Equals(interruptedRemote.CaulkTarget) && q.Status == ItemOperationBody.MissingTarget),
            "current simulator receives terminal rejection without spending departed actor material");
        // If the actor is temporarily no longer Playing, retire only this exact admission.
        var resync = host.SessionsByIdInternal[88];
        var resyncOakum = Own(resync, 808);
        var interruptedResync = Intent(201, resyncOakum);
        tx.Sent.Clear();
        SendModWireMsg(host, 88, interruptedResync);
        Assert(Requests().Length == 1, "resynchronizing actor was granted before its stage changed");
        var resyncProposal = Simulate(interruptedResync, resyncOakum, resync.NetId);
        resync.Stage = PeerJoinStage.WaitingCatchUpAck;
        tx.Sent.Clear();
        SendModWireMsg(host, leaderSid, resyncProposal);
        Assert(resync.PendingCaulkOperation == 0 && resyncOakum.Amount == 10f && vessel.Oakum == 8f &&
            tx.Sent.Any(p => p.SessionId == leaderSid && p.Msg is ItemOperationResultMsg q &&
                q.OperationId == interruptedResync.OperationId && q.Actor == resync.NetId &&
                q.Status == ItemOperationBody.MissingTarget),
            "terminal rejection retires only the exact pending admission during resync");
        resync.Stage = PeerJoinStage.Playing;
        var a = Intent(101, oakum1);
        var b = Intent(103, oakum2);
        tx.Sent.Clear();
        SendModWireMsg(host, actorSid, a);
        SendModWireMsg(host, secondSid, b);
        SendModWireMsg(host, actorSid, a); // duplicate must not cause another dispatch
        var sent = Requests();
        Assert(sent.Length == 2 && sent[0].TrueSenderNetId == first.NetId && sent[1].TrueSenderNetId == second.NetId &&
            sent.All(p => p.BubbleEpoch == Bubble().BubbleEpoch), "server derives the real actor and relays two distinct intents once");
        var wire = (ItemOperationRequestMsg)Protocol.ReadBody(MsgType.ItemOperationRequest, new NetDataReader(sent[0].InnerPayload));
        Assert(wire.CaulkTarget.Equals(a.CaulkTarget) && wire.Changes.Length == 0 && wire.Damage.Length == 0 &&
            oakum1.Amount == 10f && oakum2.Amount == 10f && vessel.Oakum == 8f, "requests pre-spend nothing");
        var accepted = Simulate(wire, oakum1, first.NetId);
        accepted.CaulkLease = 9;
        SendModWireMsg(host, leaderSid, accepted);
        Assert(Results().Length == 0 && oakum1.Amount == 10f && vessel.Oakum == 8f,
            "a result from a different transfer, even at the same epoch, cannot spend");
        accepted.CaulkLease = 0;
        SendModWireMsg(host, leaderSid, accepted);
        SendModWireMsg(host, leaderSid, Simulate(b, oakum2, second.NetId));
        Assert(oakum1.Amount == 8f && oakum2.Amount == 10f && vessel.Oakum == 10f && vessel.HullDamage == 0.25f &&
            Results().Any(p => p.Actor == second.NetId && p.Status == ItemOperationBody.MissingTarget),
            "capacity ten with initial eight and two requests for two fills ten, consumes two total, and leaves hull damage unchanged");
        tx.Sent.Clear();
        SendModWireMsg(host, leaderSid, accepted);
        Assert(Results().Length == 1 && tx.Sent.Single(p => p.Msg is ItemOperationResultMsg).SessionId == leaderSid &&
            oakum1.Amount == 8f, "a duplicate proposal only re-echoes to the simulator, never spends or publishes twice");
        var echo = new ItemOperationResultMsg
        {
            WorldEffects = ItemOperationBody.Caulk, OperationId = a.OperationId, Actor = first.NetId,
            CaulkTarget = a.CaulkTarget, Status = ItemOperationBody.CaulkProjected,
            CaulkProjectionTick = 10, CaulkHullRevision = accepted.Hull[0].Revision,
            CaulkSourceRevision = accepted.Changed[0].Revision,
        };
        SendModWireMsg(host, leaderSid, echo);
        void Checkpoint(long tick, float witnessed) => SendModWireMsg(host, leaderSid, new BubbleCheckpointMsg
        {
            BubbleId = Bubble().BubbleId, BubbleEpoch = Bubble().BubbleEpoch, Tick = tick,
            Vessels = new[] { new VesselCheckpointDto
            {
                VesselId = vessel.VesselId, BoatIndex = vessel.BoatIndex, Generation = vessel.Generation,
                RealPos = center, Rot = Quaternion.identity, Damage = new BoatDamageDto
                { HullDamage = 0.25f, Oakum = witnessed }
            }}
        });
        Checkpoint(9, 8f);
        Assert(vessel.Oakum == 10f, "a checkpoint queued before the echo cannot undo just the hull half");
        Checkpoint(11, 9.5f);
        Assert(vessel.Oakum == 9.5f, "later genuine hull changes are not held behind the projection fence");
        SendModWireMsg(host, leaderSid, new ItemStateMsg
        {
            InstanceId = (int)oakum1.ItemId, PrefabIndex = oakum1.PrefabIndex, Sold = true,
            Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Amount = 10f,
            Revision = oakum1.ItemRevision, Tick = 9, InventorySlot = -1, CargoPort = -1,
        });
        Assert(oakum1.Amount == 8f && oakum1.Placement == ItemPlacementKind.WorldShore,
            "a stale stack sample may publish placement but cannot refund the consumed scalar after echo");

        // A normal placement/spawn and periodic settled checkpoint can still carry the simulator's
        // earlier stack image at this revision because they cross different streams.
        tx.Sent.Clear();
        SendModWireMsg(host, leaderSid, new SpawnObjectMsg
        {
            Kind = (byte)NetObjKind.Item, InstanceId = (int)oakum1.ItemId, PrefabIndex = oakum1.PrefabIndex, Sold = true,
            Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex, Pos = new Vector3(1f, 0f, 1f),
            Rot = Quaternion.identity, Amount = 10f, Health = 100f, Tick = 11, Revision = oakum1.ItemRevision,
        });
        Assert(oakum1.Amount == 8f && oakum1.Placement == ItemPlacementKind.VesselDeck &&
            tx.Sent.Any(p => p.SessionId == actorSid && p.Msg is SpawnObjectMsg spawn &&
                spawn.InstanceId == (int)oakum1.ItemId && spawn.Amount == 8f && spawn.Frame == CoordFrame.Boat),
            "placement remains usable while both the stored and relayed stack retain the accepted amount");
        var deckPos = new Vector3(2f, 0f, 1f);
        SendModWireMsg(host, leaderSid, new BubbleCheckpointMsg
        {
            BubbleId = Bubble().BubbleId, BubbleEpoch = Bubble().BubbleEpoch, Tick = 12,
            SettledItems = new[] { new SettledItemPoseDto
            {
                ItemId = oakum1.ItemId, VesselId = vessel.VesselId, LocalPos = deckPos,
                ItemRevision = oakum1.ItemRevision, Health = 95f, Amount = 10f,
            }}
        });
        Assert(oakum1.Amount == 8f && oakum1.LocalPos.Equals(deckPos) && oakum1.Health == 95f,
            "a settled checkpoint updates valid pose and unrelated health without undoing an accepted debit");

        oakum1.Placement = ItemPlacementKind.PlayerHand;
        oakum1.HolderPlayerId = first.PlayerId;

        vessel.Oakum = 8f;
        tx.Sent.Clear();
        var changedRevision = Intent(104, oakum1);
        SendModWireMsg(host, actorSid, changedRevision);
        var invalid = Simulate(changedRevision, oakum1, first.NetId);
        ++oakum1.ItemRevision; // a newer content image, even with the same amount
        SendModWireMsg(host, leaderSid, invalid);
        Assert(vessel.Oakum == 8f && oakum1.Amount == 8f &&
            Results().Any(p => p.Status == ItemOperationBody.MissingTarget), "late proposal cannot use a different source revision");
        tx.Sent.Clear();
        var impossible = Intent(105, oakum1);
        SendModWireMsg(host, actorSid, impossible);
        invalid = Simulate(impossible, oakum1, first.NetId);
        invalid.Changed[0].Amount += 1f;
        SendModWireMsg(host, leaderSid, invalid);
        Assert(vessel.Oakum == 8f && oakum1.Amount == 8f &&
            Results().Any(p => p.Status == ItemOperationBody.MissingTarget), "hull gain must equal the exact source debit");
        tx.Sent.Clear();
        var overCap = Intent(106, oakum1);
        SendModWireMsg(host, actorSid, overCap);
        invalid = Simulate(overCap, oakum1, first.NetId);
        invalid.CaulkUnits = 36f; // actual cap nine, not the proposed ten
        SendModWireMsg(host, leaderSid, invalid);
        Assert(vessel.Oakum == 8f && oakum1.Amount == 8f &&
            Results().Any(p => p.Status == ItemOperationBody.MissingTarget), "the proposal cannot exceed the measured native hull capacity");
        tx.Sent.Clear();

        var wrongSource = Intent(107, oakum2);
        SendModWireMsg(host, actorSid, wrongSource);
        Assert(Requests().Length == 0 && Results().Single().Status == ItemOperationBody.MissingTarget,
            "only the held stack from the authenticated requester qualifies");
        tx.Sent.Clear();
        SendModWireMsg(host, actorSid, new DamageRequestMsg
        {
            BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, LayoutHash = 1345,
            Action = DamageAction.AddOakum, Amount = 2f
        });
        Assert(!tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.DamageRequest),
            "no legacy hull-only oakum delta");

        vessel.Oakum = 8f;
        var stale = Intent(108, oakum1);
        SendModWireMsg(host, actorSid, stale);
        Assert(Requests().Length == 1, "old epoch admitted before handover");
        var late = Simulate(stale, oakum1, first.NetId);
        Join(observerSid, "Legacy observer", enabled: false, expectCaulk: false);
        host.Tick(host.ClockMs + 2000L);
        Assert(Bubble().BubbleEpoch == stale.CaulkTarget.Epoch, "changing live membership keeps the current bubble lease");
        ForceSameLeaderNewRoute(host, host.Sessions.ById[leaderSid]);
        Assert(Bubble().BubbleEpoch != stale.CaulkTarget.Epoch, "a real route change produces a new bubble lease");
        tx.Sent.Clear();
        SendModWireMsg(host, leaderSid, late);
        Assert(Results().Length == 0 && oakum1.Amount == 8f && vessel.Oakum == 8f, "late receipt cannot touch the next lease");
        var current = Intent(109, oakum1);
        SendModWireMsg(host, actorSid, current);
        Assert(Requests().Length == 1, "old pending state cannot hold the new lease");
        SendModWireMsg(host, leaderSid, Simulate(current, oakum1, first.NetId));
        Assert(oakum1.Amount == 6f && vessel.Oakum == 10f &&
            tx.Sent.Any(p => p.SessionId == observerSid && p.Msg is ItemOperationResultMsg r && !r.HasCaulk &&
                r.Changed.Single().Amount == 6f && r.Hull.Single().Oakum == 10f),
            "the legacy observer receives absolute compatible state, not the new wire trailer");
    }
}
