using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNativeLampSocketIngress(string root, bool walls = false, bool wallHook = false)
    {
        string worldId = wallHook ? "socket-on-wall" : walls ? "native-walls-qualified-ingress" : "native-lamp-qualified-ingress";
        var features = DurableWorldFeatures.NativeLampSocketsV1 |
            (walls ? DurableWorldFeatures.NativeWallsV1 : DurableWorldFeatures.None);
        string world = Path.Combine(root, worldId);
        using (var seed = new CheckpointWriter(world))
        {
            seed.AcquireWorldLock();
            seed.CreateFreshDurableCommandLayout(features);
            seed.EnsureTemplate();
            var db = WorldDatabase.CreateDefault(worldId);
            db.InitializeDurableCommandWorld(features);
            seed.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }
        var config = new ServerConfig { WorldId = worldId, RequireScopedAuthorityV1 = true, DurableCommandWorld = true, Port = 0 };
        var transport = new CapturingTransport();
        using var host = new WorldServerHost(world, transport, config, prelockedCheckpoints: null,
            qualifyNativeLampLayoutForTests: true);
        host.Tick(50);
        Assert(host.NativeLampSocketRuntime, "only the qualified headless harness opens the adapter");
        var vessel = host.Database.AddStarterVessel(10, new Vector3(20, 0, 20)); // exact surveyed vanilla hull transform
        ScopedHello(host, config, transport, 69, IdentityCrypto.GenerateIdentity(), ScopedTestFeatures, requiresScope: true);
        Assert(!host.Sessions.TryGetBySessionId(69, out _),
            "D4-scoped capability without D5 proof cannot start even a template download");

        if (walls)
        {
            ScopedHello(host, config, transport, 68, IdentityCrypto.GenerateIdentity(),
                ScopedTestFeatures | HelloExtClientFeatures.NativeLampSocketsV1, true);
            Assert(!host.Sessions.TryGetBySessionId(68, out _), "lamp-only peers cannot enter a native wall world");
        }

        void AckLatest(uint sid, bool exact = true)
        {
            Assert(host.Sessions.TryGetBySessionId(sid, out var s), "snapshot recipient known");
            uint bubble = s.Routing.BubbleId, epoch = s.Routing.BubbleEpoch;
            var last = transport.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
                .Last(e => NativeLampSocketWire.TryDelivery(e, true, s.ScopedJoin, bubble, epoch,
                    out _, out ushort part, out ushort parts, out _) && part + 1 == parts);
            Assert(NativeLampSocketWire.TryDelivery(last, true, s.ScopedJoin, bubble, epoch, out ulong cut, out _, out _, out _),
                "actual current snapshot endpoint is used for acknowledgement");
            ScopedSend(host, sid, NativeLampSocketWire.BaselineApplied(s.ScopedJoin, bubble, epoch, exact ? cut : cut + 1),
                PeerExt.InteractiveChannel);
        }

        WorldClientSession Join(uint sid, out ScopedJoinKey joined, bool replaceCutBeforeAck = false)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var profile = host.Database.GetOrCreatePlayer(id.PlayerId, "Lamp sailor", "npc:auto|scoped");
            profile.SupportKind = SupportAnchorKind.Vessel;
            profile.SupportVesselId = vessel.VesselId;
            profile.SupportBoatIndex = vessel.BoatIndex;
            profile.SupportPos = Vector3.zero;
            profile.HasCompletedInitialSpawn = true;
            ScopedHello(host, config, transport, sid, id, ScopedTestFeatures | HelloExtClientFeatures.NativeLampSocketsV1 |
                (walls ? HelloExtClientFeatures.NativeWallsV1 : HelloExtClientFeatures.None), true);
            ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            var begin = ScopedSent(transport, sid, ScopedAuthorityOp.JoinBegin).Single();
            Assert(ScopedAuthorityWire.TryKey(begin, out var key), "scope exists before D5 Mode");
            joined = key;
            var modeFrame = transport.Sent.Where(p => p.SessionId == sid && p.Msg is BubbleControlEnvelopeMsg e &&
                NativeLampSocketWire.TryMode(e, true, out _, walls)).Single();
            Assert(modeFrame.Channel == PeerExt.BulkStateChannel &&
                   !transport.Sent.Any(p => p.SessionId == sid && p.Msg is JoinBootstrapBeginMsg),
                "scope and typed D5 mode are not a cold-baseline acceptance until the exact peer confirms");
            ScopedSend(host, sid, NativeLampSocketWire.Mode(key, confirmed: true, walls), PeerExt.MarketChannel);
            ScopedSceneReady(host, key);
            Assert(!transport.Sent.Any(p => p.SessionId == sid && (p.Msg is JoinBootstrapBeginMsg || p.Msg is SpawnGrantMsg)),
                "wrong channel or premature scene-ready cannot bypass the D5 mode proof");
            if (walls)
            {
                ScopedSend(host, sid, NativeLampSocketWire.Mode(key, confirmed: true), PeerExt.InteractiveChannel);
                Assert(!transport.Sent.Any(p => p.SessionId == sid && p.Msg is JoinBootstrapBeginMsg),
                    "a lamp-only acceptance cannot consume the native wall challenge");
            }
            ScopedSend(host, sid, NativeLampSocketWire.Mode(key, confirmed: true, walls), PeerExt.InteractiveChannel);
            Assert(transport.Sent.Any(p => p.SessionId == sid && p.Msg is JoinBootstrapBeginMsg),
                "typed ack on the authenticated interactive lane releases the cold snapshot");
            ScopedSceneReady(host, key);
            var fence = ScopedFence(transport, key);
            int graph = transport.Sent.FindIndex(p => p.SessionId == sid && p.Channel == PeerExt.InteractiveChannel &&
                p.Msg is BubbleControlEnvelopeMsg e && NativeLampSocketWire.TryDelivery(e, true, key, fence.Bubble, fence.Epoch,
                    out _, out _, out _, out _));
            int barrier = transport.Sent.FindIndex(p => p.SessionId == sid && p.Channel == PeerExt.InteractiveChannel &&
                p.Msg is CatchUpBarrierMsg);
            Assert(graph >= 0 && graph < barrier, "typed fitting baseline is part of the actual applied interactive prefix");
            if (replaceCutBeforeAck)
            {
                Assert(host.Sessions.TryGetBySessionId(sid, out var waiting) && waiting.Stage == PeerJoinStage.WaitingCatchUpAck,
                    "staged native cut awaiting its ACK");
                // Inject the routing transition between the frozen join fence
                // and the corresponding native ACK to exercise the ingress fallback.
                waiting.Routing.BubbleEpoch = fence.Epoch + 1;
                var unrelated = new ScopedJoinFence(key, fence.Bubble, fence.Epoch + 1, fence.Interactive, fence.Market, fence.Bulk);
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, unrelated));
                Assert(ScopedSent(transport, sid, ScopedAuthorityOp.Resnapshot).Length == 0,
                    "a reply not matching the offered fence cannot restart the subscription");
                var applied = ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence);
                ScopedSend(host, sid, applied);
                ScopedSend(host, sid, applied);
                var retry = ScopedSent(transport, sid, ScopedAuthorityOp.Resnapshot).Single();
                Assert(ScopedAuthorityWire.TryKey(retry, out var replaced) && replaced.Equals(key) &&
                    ScopedSent(transport, sid, ScopedAuthorityOp.LiveGranted).Length == 0,
                    "only one fresh subscription requested for the replaced cut, even without the old native ACK");
                return waiting;
            }
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(host.Sessions.TryGetBySessionId(sid, out var s) && s.Stage == PeerJoinStage.WaitingCatchUpAck,
                "D4 markers alone cannot confirm a missing mandatory fitting snapshot");
            AckLatest(sid, exact: false);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(s.Stage == PeerJoinStage.WaitingCatchUpAck, "an ack for a different cut cannot open native writing");
            AckLatest(sid);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(s.Stage == PeerJoinStage.Playing, "the exact protected cut plus D4 join receipt admits");
            return s;
        }

        const uint peer = 70;
        var actor = Join(peer, out var actorKey);
        host.Tick(100);
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(transport, peer, ScopedAuthorityOp.LeasePrepare).Last(), out var lease),
            "lease prepare for the real hull");
        AckLatest(peer);
        ScopedSend(host, peer, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        Assert(host.CanPublishScopedVessel(actor, vessel.BoatIndex), "applied join has a distinct current holder lease");
        var hook = new ItemRecord
        {
            ItemId = 4012, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.VesselDeck,
            Nailed = true, VesselId = vessel.VesselId, LocalPos = Vector3.zero,
        };
        var lamp = new ItemRecord
        {
            ItemId = 4013, PrefabIndex = 110, Placement = ItemPlacementKind.PlayerHand, VesselId = vessel.VesselId,
            HolderPlayerId = actor.PlayerId, OwnerPlayerId = Guid.NewGuid(), Amount = 0.6f,
        };
        host.Database.Items.Add(hook.ItemId, hook);
        host.Database.Items.Add(lamp.ItemId, lamp);
        long poseTick = 0;
        void Pose(Vector3 pos) => ScopedSend(host, peer, new PlayerStateMsg
        {
            NetId = actor.NetId, Tick = ++poseTick, Frame = CoordFrame.Boat,
            BoatIndex = lease.Boat, Pos = pos, Rot = Quaternion.identity,
        });
        NativeLampSocketIntent Intent(NativeLampSocketAction kind) => new NativeLampSocketIntent(actorKey, Guid.NewGuid(),
            lease.Vessel, kind, lease.Boat, lease.Generation, lease.Bubble, lease.Epoch, lamp.ItemId, hook.ItemId);
        void Act(NativeLampSocketIntent intent) => ScopedSend(host, peer, NativeLampSocketWire.Intent(intent), PeerExt.InteractiveChannel);
        void Witness(ScopedLease scope, NativeLampSocketIntent intent, NativeLampSocketChange change, byte channel = PeerExt.InteractiveChannel) =>
            ScopedSend(host, peer, NativeLampSocketWire.Witness(scope, actor.NetId, intent.Request, change), channel);
        NativeLampSocketChange LastProbe(NativeLampSocketIntent intent)
        {
            var probe = transport.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
                .Last(e => NativeLampSocketWire.TryProbe(e, out _, out _, out Guid nonce, out _) && nonce == intent.Request);
            Assert(NativeLampSocketWire.TryProbe(probe, out var exact, out uint probeActor, out _, out var change) &&
                   exact.Equals(lease) && probeActor == actor.NetId, "the native witness route belongs to the exact current lease");
            return change;
        }

        if (walls)
        {
            var wall = new ItemRecord
            {
                ItemId = 4014, PrefabIndex = wallHook ? NativeLampSocketCatalog.LampHook : 115, Placement = ItemPlacementKind.PlayerHand, VesselId = vessel.VesselId,
                HolderPlayerId = actor.PlayerId, OwnerPlayerId = Guid.NewGuid(), AccessMode = ItemAccessMode.Personal,
            };
            host.Database.Items.Remove(lamp.ItemId);
            host.Database.Items.Add(wall.ItemId, wall);
            var wallPose = new NativeWallHullPose(new Vector3(1, 1, 0), Quaternion.identity);
            NativeWallChange Change(NativeWallAction action, ItemRecord row) => new NativeWallChange(action,
                NativeWallFrame.VesselWalkColV1, new NativeWallBasis(peer, host.Database.WorldEpoch, lease.Vessel,
                    lease.Boat, lease.Generation, lease.Bubble, lease.Epoch, (int)row.ItemId, row.PrefabIndex, row.ItemRevision,
                    row.LifecycleRevision), wallPose);
            void Send(BubbleControlEnvelopeMsg msg) => ScopedSend(host, peer, msg, PeerExt.InteractiveChannel);
            Guid nonce = Guid.NewGuid();
            var place = Change(NativeWallAction.Place, wall);
            var query = place.Basis.WithLifecycle(0);
            int HandMessages() => transport.Sent.Where(x => x.SessionId == peer).Select(x => x.Msg)
                .OfType<BubbleControlEnvelopeMsg>().Count(e => NativeWallWire.TryHand(e, true, out var key, out var row) &&
                    key.Equals(actorKey) && row.Matches(place.Basis));
            var requestHand = NativeWallWire.Hand(false, actorKey, query);
            wall.HolderPlayerId = Guid.NewGuid();
            Send(requestHand);
            wall.HolderPlayerId = actor.PlayerId;
            wall.ItemRevision++;
            Send(requestHand);
            wall.ItemRevision--;
            Assert(HandMessages() == 0, "another hand or changed revision cannot resolve lifecycle");
            Send(requestHand);
            Assert(HandMessages() == 1 && !NativeWallWire.TryHand(requestHand, true, out _, out _),
                "server resolves exact purchased-item lifecycle without an item placement");
            var first = NativeWallWire.Intent(actorKey, nonce, place);
            ulong wallCut = host.Database.LastOperationId;
            Pose(new Vector3(21, 0, 0));
            Send(first);
            Assert(!transport.Sent.Select(x => x.Msg).OfType<BubbleControlEnvelopeMsg>().Any(e =>
                NativeWallWire.TryEvidence(e, true, out _, out _, out var req, out _) && req == nonce),
                "distant players have no native wall probe");
            Pose(Vector3.zero);
            void Perform(NativeWallChange change, Guid req)
            {
                Send(NativeWallWire.Intent(actorKey, req, change));
                var probe = transport.Sent.Where(x => x.SessionId == peer).Select(x => x.Msg)
                    .OfType<BubbleControlEnvelopeMsg>().LastOrDefault(e =>
                        NativeWallWire.TryEvidence(e, true, out _, out _, out var id, out _) && id == req);
                Assert(probe != null && NativeWallWire.TryEvidence(probe, true, out var l, out uint net, out _, out var witness) &&
                    l.Equals(lease) && net == actor.NetId &&
                    NativeWallFacts.Equal(NativeWallFacts.Encode(change), NativeWallFacts.Encode(witness)),
                    "authenticated active lease must witness the identical pose and stable endpoint");
                var staleProof = new ScopedLease(lease.Holder, lease.Vessel, lease.Boat, lease.Generation,
                    lease.Bubble, lease.Epoch, lease.Transfer + 1, lease.SampleTick);
                var prior = host.Database.LastOperationId;
                Send(NativeWallWire.Evidence(false, staleProof, actor.NetId, req, change));
                Send(NativeWallWire.Evidence(false, lease, actor.NetId, req, new NativeWallChange(change.Action,
                    change.Frame, change.Basis, new NativeWallHullPose(Vector3.zero, Quaternion.identity))));
                Assert(host.Database.LastOperationId == prior, "wrong proof or stale transfer must not mutate");
                var proof = NativeWallWire.Evidence(false, lease, actor.NetId, req, change);
                Send(proof);
                Send(proof);
                Assert(host.Database.LastOperationId == prior + 1, "post-WAL wall transition applies only once");
            }
            Perform(place, nonce);
            var mounted = host.Database.Items[wall.ItemId];
            Assert(mounted.NativeWall.HasValue && mounted.OwnerPlayerId == wall.OwnerPlayerId &&
                host.Database.IsNativeLampSocketEndpoint(wall.ItemId), "new wall seed is canonical");
            Send(first);
            var snapshot = transport.Sent.Where(x => x.SessionId == peer).Select(x => x.Msg)
                .OfType<BubbleControlEnvelopeMsg>().Last(e =>
                    NativeFixtureWire.TryRead(e, true, actorKey, lease.Bubble, lease.Epoch, out _, out _, out _, out _));
            Assert(NativeFixtureWire.TryRead(snapshot, true, actorKey, lease.Bubble, lease.Epoch, out var cut, out _, out _,
                out var rows) && cut == wallCut + 1 && rows.Length == 1 && rows[0].Item == wall.ItemId &&
                rows[0].Pose.Matches(wallPose) && rows[0].Kind == NativeFittingKind.Wall &&
                !NativeFixtureWire.TryRead(snapshot, true, actorKey, lease.Bubble, lease.Epoch + 1, out _, out _, out _, out _),
                "duplicate returns an exact current scoped endpoint, not a second write");
            AckLatest(peer);
            ScopedSend(host, peer, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)wall.ItemId });
            Assert(host.Database.Items[wall.ItemId].NativeWall.HasValue, "ID-only despawn cannot retire a typed wall");
            Pose(Vector3.zero);
            Perform(Change(NativeWallAction.Detach, mounted), Guid.NewGuid());
            Assert(host.Database.Items[wall.ItemId].HolderPlayerId == actor.PlayerId &&
                !host.Database.Items[wall.ItemId].NativeWall.HasValue, "confirmed detach returns the exact same item");
            Pose(Vector3.zero);
            Perform(Change(NativeWallAction.Place, host.Database.Items[wall.ItemId]), Guid.NewGuid());
            if (wallHook)
            {
                host.Database.Items.Remove(hook.ItemId);
                hook = host.Database.Items[wall.ItemId];
                Assert(!hook.Nailed && hook.NativeWall.HasValue, "the native wall hook does not require a separate nail");
            }
            host.Database.Items.Add(lamp.ItemId, lamp);
        }

        ulong before = host.Database.LastOperationId;
        Pose(new Vector3(25, 0, 0));
        var distant = Intent(NativeLampSocketAction.AttachFromHand);
        Act(distant);
        Assert(transport.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
            .Any(e => NativeLampSocketWire.TryOutcome(e, actorKey, false, out var id) && id == distant.Request) &&
            host.Database.LastOperationId == before,
            "an exact current boat and lease do not imply actor reach");
        Pose(Vector3.zero);
        var attach = Intent(NativeLampSocketAction.AttachFromHand);
        Act(attach);
        var facts = LastProbe(attach);
        Assert(host.Database.LastOperationId == before && lamp.Placement == ItemPlacementKind.PlayerHand,
            "input has no durable or physical meaning until exact holder evidence is returned");
        var stale = new ScopedLease(lease.Holder, lease.Vessel, lease.Boat, lease.Generation, lease.Bubble, lease.Epoch,
            lease.Transfer + 1, lease.SampleTick);
        Witness(stale, attach, facts);
        Witness(lease, attach, facts, PeerExt.MarketChannel);
        Assert(host.Database.LastOperationId == before, "stale transfer and wrong lane cannot authorize a lamp attachment");
        Witness(lease, attach, facts);
        var attached = host.Database.Items[lamp.ItemId];
        Assert(host.Database.LastOperationId == before + 1 && attached.NativeSocket == NativeSocketKind.VanillaLamp &&
               attached.ParentItemId == hook.ItemId && attached.OwnerPlayerId == lamp.OwnerPlayerId &&
               attached.Amount == lamp.Amount && host.Database.IsNativeLampSocketEndpoint(hook.ItemId),
            "one verified witness commits the original lamp to one socket, preserving ownership and scalars");
        if (wallHook)
        {
            var combined = new WorldDatabase();
            combined.LoadWorldState(host.Database.SerializeWorldState());
            Assert(combined.Items[hook.ItemId].NativeWall.HasValue && !combined.Items[hook.ItemId].Nailed &&
                combined.NativeLampSocketOwnership.HasMountedChild(hook.ItemId) &&
                combined.Items[lamp.ItemId].NativeSocket == NativeSocketKind.VanillaLamp &&
                combined.Items[lamp.ItemId].ParentItemId == hook.ItemId,
                "cold snapshot preserves a typed un-nailed wall root and the exact lamp connected to it");
        }
        Witness(lease, attach, facts);
        Act(attach);
        Assert(host.Database.LastOperationId == before + 1, "same request cannot repeat the applied attachment");
        AckLatest(peer);

        ScopedSend(host, peer, new ItemStateMsg
        {
            InstanceId = (int)lamp.ItemId, PrefabIndex = lamp.PrefabIndex, Revision = 100,
            HolderNetId = actor.NetId, Frame = CoordFrame.Boat, BoatIndex = lease.Boat, Pos = Vector3.zero,
            Rot = Quaternion.identity, Sold = true,
        });
        ScopedSend(host, peer, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)hook.ItemId });
        Assert(host.Database.Items[lamp.ItemId].NativeSocket == NativeSocketKind.VanillaLamp &&
               host.Database.Items[hook.ItemId].Placement == (wallHook ? ItemPlacementKind.Fixture : ItemPlacementKind.VesselDeck),
            "legacy pose and disappearance cannot replace either committed endpoint");
        Assert(!host.Economy.PluginDespawnItem(hook.ItemId, 99_000, out _) &&
               !host.Economy.SellCrewVessel(actor.PlayerId, vessel.VesselId, vessel.BoatIndex, _ => false, _ => false,
                   99_000, out _, out _, out string saleReason) && saleReason.Contains("native fittings") &&
               host.Database.LastOperationId == before + 1, "generic plugin or vessel retirement cannot bypass the occupied socket");
        Pose(Vector3.zero);
        var detach = Intent(NativeLampSocketAction.DetachToHand);
        Act(detach);
        Witness(lease, detach, LastProbe(detach));
        var detached = host.Database.Items[lamp.ItemId];
        Assert(host.Database.LastOperationId == before + 2 && detached.NativeSocket == NativeSocketKind.None &&
               detached.Placement == ItemPlacementKind.PlayerHand && detached.HolderPlayerId == actor.PlayerId &&
               !host.Database.NativeLampSocketOwnership.HasMountedChild(hook.ItemId) &&
               host.Database.IsNativeLampSocketEndpoint(hook.ItemId) == wallHook,
            "durable detach returns the exact same item to only the actor's hand without releasing a wall root");
        ScopedSend(host, peer, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)lamp.ItemId });
        ScopedSend(host, peer, new ItemStateMsg
        {
            InstanceId = (int)lamp.ItemId, PrefabIndex = lamp.PrefabIndex, Revision = detached.ItemRevision, Sold = true,
            Frame = CoordFrame.Boat, BoatIndex = lease.Boat, Pos = Vector3.zero, Rot = Quaternion.identity, Attached = true,
        });
        Assert(host.Database.Items[lamp.ItemId].Placement == ItemPlacementKind.PlayerHand &&
               host.Database.Items[lamp.ItemId].HolderPlayerId == actor.PlayerId,
            "delayed ID-only despawn or equal-revision legacy pose cannot overwrite the typed detach");

        int receiptStart = transport.Sent.Count;
        Act(detach);
        var packets = transport.Sent.Skip(receiptStart).Where(p => p.SessionId == peer).Select(p => p.Msg)
            .OfType<BubbleControlEnvelopeMsg>().ToArray();
        int handBaseline = Array.FindIndex(packets, e => NativeLampSocketWire.TryDelivery(e, true, actorKey, lease.Bubble,
            lease.Epoch, out ulong cut, out _, out _, out _) && cut == before + 2);
        int handDelta = Array.FindIndex(packets, e => NativeLampSocketWire.TryDelivery(e, false, actorKey, lease.Bubble,
            lease.Epoch, out ulong cut, out _, out _, out var rows) && cut == before + 2 &&
            rows[0].Disposition == NativeSocketDisposition.DetachedToHand && rows[0].Holder == actor.NetId);
        Assert(handBaseline >= 0 && handDelta > handBaseline && host.Database.LastOperationId == before + 2,
            "duplicate detach transfers the actual same-cut baseline then exact hand disposition, never a new write");
        AckLatest(peer);
        void LegacyPlacement(uint revision, uint holder) => ScopedSend(host, peer, new ItemStateMsg
        {
            InstanceId = (int)lamp.ItemId, PrefabIndex = lamp.PrefabIndex, Revision = revision, HolderNetId = holder,
            Sold = true, Frame = CoordFrame.Boat, BoatIndex = lease.Boat, Pos = Vector3.zero, Rot = Quaternion.identity,
        });
        LegacyPlacement(detached.ItemRevision + 1, 0);
        Assert(host.Database.Items[lamp.ItemId].Placement == ItemPlacementKind.VesselDeck,
            "genuinely newer gameplay after detach is not trapped in the hand");
        int historyStart = transport.Sent.Count;
        Act(detach);
        Assert(!transport.Sent.Skip(historyStart).Where(p => p.SessionId == peer).Select(p => p.Msg)
            .OfType<BubbleControlEnvelopeMsg>().Any(e => NativeLampSocketWire.TryDelivery(e, false, actorKey, lease.Bubble,
                lease.Epoch, out _, out _, out _, out _)) &&
            host.Database.Items[lamp.ItemId].Placement == ItemPlacementKind.VesselDeck,
            "historic detach receipt cannot project a pickup after the item has moved on");
        AckLatest(peer);
        LegacyPlacement(detached.ItemRevision + 1, actor.NetId);

        Pose(Vector3.zero);
        var reattach = Intent(NativeLampSocketAction.AttachFromHand);
        Act(reattach);
        Witness(lease, reattach, LastProbe(reattach));
        ulong third = host.Database.LastOperationId;
        Assert(third == before + 3 && host.Database.Items[lamp.ItemId].NativeSocket == NativeSocketKind.VanillaLamp,
            "reattach the exact same item before a different player joins the vessel");

        int leaderBaselinesBeforeJoin = transport.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg)
            .OfType<BubbleControlEnvelopeMsg>().Count(e => NativeLampSocketWire.TryDelivery(e, true,
                actorKey, lease.Bubble, lease.Epoch, out _, out _, out _, out _));
        int leaderFreezesBeforeJoin = transport.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg)
            .OfType<VesselHandoverFreezeMsg>().Count();
        var other = Join(71, out var otherKey);
        host.Tick(host.ClockMs + 100);
        var assignment = transport.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg).OfType<BubbleAssignMsg>().Last();
        Assert(assignment.BubbleId == actor.Routing.BubbleId && assignment.BubbleEpoch == lease.Epoch &&
            host.CanPublishScopedVessel(actor, vessel.BoatIndex),
            "late join keeps the current leader's authority scope and vessel lease");
        Assert(transport.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg).OfType<VesselHandoverFreezeMsg>().Count() == leaderFreezesBeforeJoin &&
            transport.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
                .Count(e => NativeLampSocketWire.TryDelivery(e, true, actorKey, lease.Bubble, lease.Epoch, out _, out _, out _, out _)) == leaderBaselinesBeforeJoin,
            "late join neither freezes the leader nor resends its lamp baseline");
        var lateKnown = transport.Sent.Where(p => p.SessionId == 71).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
            .Any(e => NativeLampSocketWire.TryDelivery(e, true, otherKey, other.Routing.BubbleId, other.Routing.BubbleEpoch,
                out _, out _, out _, out var rows) && rows.Any(row => row.Item == lamp.ItemId && row.Hook == hook.ItemId));
        Assert(lateKnown, "late observer receives the exact stable new bond, not an old wall coordinate");
        if (walls)
            Assert(transport.Sent.Where(p => p.SessionId == 71).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
                .Any(e => NativeFixtureWire.TryRead(e, true, otherKey, other.Routing.BubbleId, other.Routing.BubbleEpoch,
                    out _, out _, out _, out var rows) && rows.Length == (wallHook ? 2 : 3) &&
                    rows.Any(row => row.Item == 4014 && row.Kind == NativeFittingKind.Wall) &&
                    rows.Any(row => row.Item == hook.ItemId && row.Kind ==
                        (wallHook ? NativeFittingKind.Wall : NativeFittingKind.DeckHook)) &&
                    rows.Any(row => row.Item == lamp.ItemId && row.Kind == NativeFittingKind.Occupant && row.Parent == hook.ItemId)),
                "late scope seeds both ends even if neither object appeared in the initial radius");

        // Now trigger a real leader failover to verify replacement producer handover and baseline gating.
        actor.AwaitingPanelLanding = true;
        host.StepClustering(host.CurrentLogicMsExternal() + 250L, forceRun: true);
        actor.AwaitingPanelLanding = false;
        assignment = transport.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg).OfType<BubbleAssignMsg>().Last();
        Assert(assignment.BubbleId == actor.Routing.BubbleId && assignment.BubbleEpoch != lease.Epoch &&
            assignment.LeaderNetId == other.NetId, "leader failover produces a new authority scope on the same vessel");
        var laterFreeze = transport.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg)
            .OfType<VesselHandoverFreezeMsg>().LastOrDefault(f => f.BoatIndices.Contains(vessel.BoatIndex));
        if (laterFreeze != null)
            ScopedSend(host, peer, new VesselHandoverSnapshotMsg
            {
                HandoverId = laterFreeze.HandoverId, NewEpoch = laterFreeze.NewEpoch,
                BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, Tick = 50_000L,
                RealPos = vessel.RealPos, Rot = vessel.Rot,
            });
        var freshOffer = transport.Sent.Where(p => p.SessionId == peer || p.SessionId == 71).Select(p => p.Msg)
            .OfType<BubbleControlEnvelopeMsg>().Last(e => e.SubType == (ushort)ScopedAuthorityOp.LeasePrepare &&
                ScopedAuthorityWire.TryLease(e, out var scope) && scope.Boat == vessel.BoatIndex &&
                scope.Epoch == assignment.BubbleEpoch);
        Assert(ScopedAuthorityWire.TryLease(freshOffer, out var newLease) && !newLease.Equals(lease),
            "an exact offer, not the former holder's earlier grant, is needed after a topology change");
        ScopedSend(host, newLease.Holder.Session, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, newLease));
        Assert(host.Sessions.TryGetBySessionId(newLease.Holder.Session, out var simulator) &&
               !host.CanPublishScopedVessel(simulator, vessel.BoatIndex), "unacknowledged scope baseline cannot grant a replacement producer");
        AckLatest(peer);
        AckLatest(71);
        ScopedSend(host, newLease.Holder.Session, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, newLease));
        Assert(host.Sessions.TryGetBySessionId(newLease.Holder.Session, out simulator) &&
               host.CanPublishScopedVessel(simulator, vessel.BoatIndex), "new lease physically owns the simulation route");
        var follower = simulator.NetId != actor.NetId ? actor : other;
        Assert(follower.NetId != simulator.NetId && follower.ScopedGrantSent,
            "the intended actor is a playing non-simulator member");
        ScopedSend(host, follower.SessionId, new PlayerStateMsg
        {
            NetId = follower.NetId, Tick = 44, Frame = CoordFrame.Boat, BoatIndex = newLease.Boat,
            Pos = Vector3.zero, Rot = Quaternion.identity,
        });
        void CheckRefitRoute(uint request, bool baseline, bool forwarded, string reason)
        {
            long beforeRoute = host.Router.LeaderRequestsForwarded;
            ScopedSend(host, follower.SessionId, new RefitRequestMsg
            {
                BoatIndex = newLease.Boat, Generation = newLease.Generation, RequestId = request, Baseline = baseline,
            });
            Assert(host.Router.LeaderRequestsForwarded == beforeRoute + (forwarded ? 1 : 0), reason);
        }
        CheckRefitRoute(201, true, true, "read-only hull previews must remain visible with installed fittings");
        CheckRefitRoute(202, false, false, "an installed fitting must block a mutating refit before relay");
        Guid guestRequest = Guid.NewGuid();
        var guestIntent = new NativeLampSocketIntent(follower.ScopedJoin, guestRequest, newLease.Vessel,
            NativeLampSocketAction.DetachToHand, newLease.Boat, newLease.Generation, newLease.Bubble,
            newLease.Epoch, lamp.ItemId, hook.ItemId);
        ScopedSend(host, follower.SessionId, NativeLampSocketWire.Intent(guestIntent), PeerExt.InteractiveChannel);
        var guestProbe = transport.Sent.Where(p => p.SessionId == simulator.SessionId).Select(p => p.Msg)
            .OfType<BubbleControlEnvelopeMsg>().Single(e => NativeLampSocketWire.TryProbe(e, out _, out _, out Guid nonce, out _) &&
                nonce == guestRequest);
        Assert(NativeLampSocketWire.TryProbe(guestProbe, out var guestLease, out var guestNetId, out _, out var guestFacts) &&
               guestLease.Equals(newLease) && guestNetId == follower.NetId,
            "actual follower intent routes one probe to the distinct active simulator");
        var copied = NativeLampSocketWire.Witness(newLease, follower.NetId, guestRequest, guestFacts);
        ulong beforeGuestCommit = host.Database.LastOperationId;
        ScopedSend(host, follower.SessionId, copied, PeerExt.InteractiveChannel);
        Assert(host.Database.LastOperationId == beforeGuestCommit &&
              host.Database.Items[lamp.ItemId].NativeSocket == NativeSocketKind.VanillaLamp,
            "an authentic non-simulator participant cannot author even an exact copied lease witness");
        ScopedSend(host, simulator.SessionId, copied, PeerExt.InteractiveChannel);
        Assert(host.Database.LastOperationId == beforeGuestCommit + 1 &&
               host.Database.Items[lamp.ItemId].HolderPlayerId == follower.PlayerId &&
               host.Database.Items[lamp.ItemId].OwnerPlayerId == lamp.OwnerPlayerId,
            "distinct active holder confirms one verified detach to the follower, preserving the original item's owner");
        if (walls) CheckRefitRoute(203, false, false, "a remaining wall mount still blocks refits after lamp removal");
        else
        {
            var pending = new NativeLampSocketIntent(follower.ScopedJoin, Guid.NewGuid(), newLease.Vessel,
                NativeLampSocketAction.AttachFromHand, newLease.Boat, newLease.Generation, newLease.Bubble,
                newLease.Epoch, lamp.ItemId, hook.ItemId);
            ScopedSend(host, follower.SessionId, NativeLampSocketWire.Intent(pending), PeerExt.InteractiveChannel);
            var probe = transport.Sent.Where(p => p.SessionId == simulator.SessionId).Select(p => p.Msg)
                .OfType<BubbleControlEnvelopeMsg>().Single(e => NativeLampSocketWire.TryProbe(e,
                    out _, out _, out var req, out _) && req == pending.Request);
            Assert(NativeLampSocketWire.TryProbe(probe, out _, out _, out _, out var proposed),
                "a fresh fitting is pending a distinct holder's acceptance");
            CheckRefitRoute(204, false, false, "a pending fitting must block a refit even before the first mount commits");
            void Move(uint tick, float x) => ScopedSend(host, follower.SessionId, new PlayerStateMsg
            {
                NetId = follower.NetId, Tick = tick, Frame = CoordFrame.Boat, BoatIndex = newLease.Boat,
                Pos = new Vector3(x, 0, 0), Rot = Quaternion.identity,
            });
            Move(45, 25f);
            ScopedSend(host, simulator.SessionId, NativeLampSocketWire.Witness(newLease, follower.NetId,
                pending.Request, proposed), PeerExt.InteractiveChannel);
            Move(46, 0);
            CheckRefitRoute(205, false, true, "an unmounted hull is available once the rejected fitting releases its ticket");
            int prior = transport.Sent.Count;
            ScopedSend(host, follower.SessionId, NativeLampSocketWire.Intent(pending), PeerExt.InteractiveChannel);
            Assert(transport.Sent.Skip(prior).Any(p => p.SessionId == follower.SessionId && p.Msg is BubbleControlEnvelopeMsg e &&
                NativeLampSocketWire.TryOutcome(e, follower.ScopedJoin, false, out var req) && req == pending.Request),
                "a relayed refit also blocks a later fitting until the refit grant ends");
        }
        if (wallHook)
        {
            var endpoint = host.Database.Items[hook.ItemId];
            Assert(endpoint.NativeWall.HasValue && !endpoint.Nailed &&
                host.Database.IsNativeLampSocketEndpoint(endpoint.ItemId) &&
                !host.Database.NativeLampSocketOwnership.HasMountedChild(endpoint.ItemId),
                "removing the lamp cannot also unmount the wall root");
            var snapshot = new WorldDatabase();
            snapshot.LoadWorldState(host.Database.SerializeWorldState());
            Assert(snapshot.Items[hook.ItemId].NativeWall.HasValue, "the empty wall anchor survives a compound restart");
        }
        Join(77, out _, replaceCutBeforeAck: true);
    }
}
