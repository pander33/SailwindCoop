using System;
using System.IO;
using System.Linq;
using LiteNetLib;

using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using T = SailwindCoop.Net.AtomicBoundMissionTransport;
using W = SailwindCoop.Net.AtomicIntentWire;

internal static partial class Program
{
    private enum MissionIngressRestart { None, Ready, Open, Cancelled }

    private static void TestAtomicMissionIngress(string root, bool standard, bool staged = false,
        int claimLimit = 4096, MissionIngressRestart restart = MissionIngressRestart.None)
    {
        var world = Guid.NewGuid();
        var db = WorldDatabase.CreateDefault(world.ToString("N"));
        var features = standard ? DedicatedWorldProfile.RequiredFeatures :
            DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.ScopedAuthorityV1;
        db.InitializeDurableCommandWorld(features);
        var center = WorldServerHost.GoldRockHandInCenter;
        var ids = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };
        PlayerRecord[] players = ids.Select(id => db.GetOrCreatePlayer(id.PlayerId, "Freighter", "npc:auto|scoped")).ToArray();
        foreach (var p in players)
        {
            p.HasCompletedInitialSpawn = true;
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = center;
        }
        var crew = db.Crews[players[0].CrewId];
        db.Crews.Remove(players[1].CrewId);
        players[1].CrewId = crew.CrewId;
        crew.MemberPlayerIds.Add(players[1].PlayerId);
        crew.IsExplicitTeam = true; crew.UseSharedTreasury = true; crew.Treasury[0] = 17;
        var path = Path.Combine(root, "atomic-freight-ingress-" + db.WorldId);
        using (var cp = new CheckpointWriter(path))
        {
            cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(features); cp.EnsureTemplate();
            cp.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }
        var cfg = new ServerConfig { WorldId = db.WorldId, RequireScopedAuthorityV1 = true, ShareMods = false };
        if (!standard)
        {
            var rejectedTransport = new CapturingTransport();
            try
            {
                using var shouldReject = new WorldServerHost(path, rejectedTransport, cfg, prelockedCheckpoints: null,
                    standardStandaloneWorlds: true, qualifyAtomicBoundMissionForTests: true);
                throw new Exception("The ordinary Dedicated host accepted a manually staged atomic marker.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("not in the current Dedicated format")) { }
        }
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(path, wire, cfg, prelockedCheckpoints: null, standardStandaloneWorlds: standard,
            qualifyAtomicBoundMissionForTests: standard || staged, atomicBoundMissionClaimLimitForTests: claimLimit);
        crew = host.Database.Crews[crew.CrewId];

        const HelloExtClientFeatures nativeMission = HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo |
            HelloExtClientFeatures.ReleasedMissionDelivery | HelloExtClientFeatures.PreparedMissionHistory |
            HelloExtClientFeatures.CanonicalMissionAcceptV1;
        Guid nonce = Guid.NewGuid();
        bool OurPacket(INetMessage message) => message is WorldAdminEnvelopeMsg env && T.IsOurSubtype(env.SubType);
        void SendMarket(uint sid, WorldAdminEnvelopeMsg message) => ScopedSend(host, sid, message, PeerExt.MarketChannel);
        void Join(WorldServerHost joiningHost, CapturingTransport joiningWire, uint sid, ClientIdentity identity)
        {
            joiningHost.OnPeerConnected(sid, "127.0.0.1:" + (9000 + sid));
            ScopedSend(joiningHost, sid, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = cfg.WorldId,
                PlayerName = "Freighter", IdentityPubKey = identity.PublicKey, Avatar = "npc:auto|scoped",
            });
            var challenge = joiningWire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(a => a.Mode == 0);
            ScopedSend(joiningHost, sid, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 1, WorldId = cfg.WorldId,
                PlayerName = "Freighter", IdentityPubKey = identity.PublicKey, Avatar = "npc:auto|scoped",
                GameBuild = "1.0.5", NativeDomains = NativeDomainContract.All,
                NativeWaterReceiptV3 = challenge.HasCurrentNativeWaterContract, DeckCharts = true, CompleteNativeConsumption = true,
                SupportsInteractiveSpawn = true, CoreFeatures = ScopedTestFeatures | nativeMission |
                    (standard ? HelloExtClientFeatures.NativeConsumptionV1 | HelloExtClientFeatures.AtomicNativeWaterV1 |
                        HelloExtClientFeatures.ExactMoneyOffers | HelloExtClientFeatures.HandTransfersV1 |
                        HelloExtClientFeatures.ScopedItemStreamsV1 : HelloExtClientFeatures.None),
                AuthSignature = IdentityCrypto.Sign(identity.PrivateKey,
                    IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, identity.PublicKey, challenge.ChallengeOrAck)),
                CachedTemplateSha256 = joiningHost.Checkpoints.TemplateSha256
            });
            ScopedSend(joiningHost, sid, new TemplateRequestMsg { TemplateSha256 = joiningHost.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            Assert(ScopedAuthorityWire.TryKey(ScopedSent(joiningWire, sid, ScopedAuthorityOp.JoinBegin).Single(), out var scoped),
                "real scoped handshake reached the join cut");
            int before = joiningWire.Sent.Count(p => p.SessionId == sid && OurPacket(p.Msg));
            ScopedSend(joiningHost, sid, T.PackBind(nonce), PeerExt.MarketChannel);
            Assert(joiningWire.Sent.Count(p => p.SessionId == sid && OurPacket(p.Msg)) == before,
                "correctly framed staging request before Playing receives nothing");
            ScopedSceneReady(joiningHost, scoped);
            ScopedSend(joiningHost, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(joiningWire, scoped)));
            Assert(joiningHost.Sessions.ById[sid].Stage == PeerJoinStage.Playing &&
                joiningHost.Sessions.ById[sid].SupportsReleasedMissionDelivery, "real admission and native mission cohort");
        }

        Join(host, wire, 61, ids[0]);
        Join(host, wire, 62, ids[1]);
        var participants = new[] { host.Sessions.ById[61], host.Sessions.ById[62] };
        var area = host.Clusterer.CurrentBubbles.Values.Single();
        WorldClientSession leader = participants.Single(p => p.NetId == area.LeaderNetId);
        WorldClientSession actor = participants.Single(p => p != leader);
        uint actorSid = actor.SessionId, leaderSid = leader.SessionId;
        var identityForActor = ids.Single(id => id.PlayerId == actor.PlayerId);
        const int prefab = 26;
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var grant = host.Economy.AcceptCanonicalMission(actor.PlayerId, new CanonicalMissionAcceptRequest
        {
            RequestId = Guid.NewGuid(), CrewId = crew.CrewId, WorldEpoch = db.WorldEpoch,
            JournalRevision = host.Database.DomainRevision, DockPosition = center, DockRotation = Quaternion.identity,
            Offer = new MissionEntry { OriginPort = 9, DestinationPort = 0, GoodCount = 2,
                TotalPrice = 180, GoodPrefabIndex = prefab, DueDay = host.Database.GameDay + 5, Distance = 10 }
        }, utc, out var idsCargo);
        Assert(grant.Status == (byte)OperationReceiptStatus.Applied && idsCargo.Length == 2, "native bound mission seeded through its real writer");
        Guid freight = host.Economy.FreightId(crew.CrewId, 0);


        MissionDeliverMsg ObserveDropOn(WorldServerHost live, WorldClientSession claimant, uint simulatorSid, uint itemId, uint req)
        {
            var item = live.Database.Items[itemId];
            uint rev = item.ItemRevision;
            void Pose(uint holder, uint request)
            {
                var update = new ItemStateMsg
                {
                    InstanceId = (int)itemId, PrefabIndex = prefab, Sold = true, Frame = CoordFrame.World,
                    Pos = center, Rot = Quaternion.identity, Revision = ++rev, HolderNetId = holder,
                    Requester = claimant.NetId, RequestId = request
                };
                ScopedSend(live, simulatorSid, update);
                Assert(item.ItemRevision == rev && item.Placement == (holder == 0 ? ItemPlacementKind.WorldShore : ItemPlacementKind.PlayerHand),
                    "the actual leader applied the matching accepted item transition");
            }
            Pose(claimant.NetId, req - 1);
            ScopedSend(live, claimant.SessionId, new ItemRequestMsg { Action = ItemAction.Drop, RequestId = req, InstanceId = (int)itemId,
                PrefabIndex = prefab, Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Sold = true });
            Pose(0, req);
            return new MissionDeliverMsg { InstanceId = (int)itemId, PrefabIndex = prefab, PortIndex = 0,
                RequestId = req, ReleaseActor = claimant.NetId, ReleaseRevision = rev };
        }
        MissionDeliverMsg ObserveDrop(uint itemId, uint req) => ObserveDropOn(host, actor, leaderSid, itemId, req);
        WorldAdminEnvelopeMsg OnlyTo(uint sid, ushort subtype)
        {
            var sent = wire.Sent.Where(p => p.Msg is WorldAdminEnvelopeMsg e && e.SubType == subtype).ToArray();
            Assert(sent.Length == 1 && sent[0].SessionId == sid && sent[0].Channel == PeerExt.MarketChannel &&
                sent[0].Method == DeliveryMethod.ReliableOrdered, "private staged frame is addressed only to its admitted actor");
            return (WorldAdminEnvelopeMsg)sent[0].Msg;
        }

        wire.Sent.Clear();
        var first = ObserveDrop(idsCargo[0], 10);
        ScopedSend(host, leaderSid, first);
        Assert(crew.Treasury[0] == 107 && crew.SavedMissions.Single().DeliveredGoods == 1 &&
            host.Database.Items[idsCargo[0]].Placement == ItemPlacementKind.Tombstone &&
            !wire.Sent.Any(p => OurPacket(p.Msg)), "without negotiation, the original one-shot hand-in still works");

        wire.Sent.Clear();
        ScopedSend(host, actorSid, T.PackBind(nonce), PeerExt.InteractiveChannel);
        Assert(!wire.Sent.Any(p => OurPacket(p.Msg)), "the interactive channel is not the atomic command lane");
        SendMarket(actorSid, T.PackBind(nonce));
        if (!staged)
        {
            Assert(!wire.Sent.Any(p => OurPacket(p.Msg)), "the ordinary or marker-only profile cannot open private ingress");
            ScopedSend(host, leaderSid, new MissionDeliverMsg { InstanceId = (int)idsCargo[1], PrefabIndex = prefab,
                PortIndex = 0, RequestId = 12, PrepareOnly = true });
            Assert(crew.Treasury[0] == 197 && crew.SavedMissions.Count == 0 &&
                host.Database.Items[idsCargo[1]].Placement == ItemPlacementKind.Tombstone &&
                wire.Sent.Any(p => p.SessionId == leaderSid && p.Msg is MissionDeliverResultMsg m &&
                    m.RequestId == 12 && m.Delivered) && !wire.Sent.Any(p => OurPacket(p.Msg)),
                "the ordinary leader's native direct hand-in is unchanged on a disabled host");
            return;
        }
        Assert(T.TryReadBinding(OnlyTo(actorSid, T.BindingReply), out var binding) && binding.Nonce == nonce &&
            binding.Scope.Actor == actor.PlayerId && binding.Scope.World == world, "private authority and current scope came from the admitted route");
        uint id = idsCargo[1];
        bool rebind = claimLimit != 0 && restart == MissionIngressRestart.None;
        if (rebind)
        {
            wire.Sent.Clear();
            var previous = binding;
            // Rotate the server-owned scope exactly like an admitted resnapshot,
            // without replacing it with a new connection.
            var join = actor.ScopedJoin;
            actor.SubscriptionId = join.Subscription + 1;
            actor.ScopedJoin = new ScopedJoinKey(join.Run, join.Session, actor.SubscriptionId, join.WorldEpoch,
                join.Tick, join.OpId, join.DomainRevision);
            host.RefreshScopedAtomicIntentRoute(actor);
            Assert(T.TryReadBinding(OnlyTo(actorSid, T.BindingReply), out binding) && binding.Nonce == nonce &&
                binding.Route != previous.Route, "scope rotation retires the previous cookie");
        }

        wire.Sent.Clear();
        var witness = ObserveDrop(id, 12);
        ScopedSend(host, leaderSid, witness);
        if (claimLimit == 0)
        {
            Assert(!wire.Sent.Any(p => OurPacket(p.Msg)) && wire.Sent.Count(p => p.SessionId == actorSid &&
                p.Msg is GameplayNoticeMsg n && n.Detail.Contains("queue is busy")) == 1,
                "a valid staged Drop at capacity receives exactly one private busy notice");
            TryLegacy(witness);
            return;
        }
        Assert(T.TryReadReady(OnlyTo(actorSid, T.ReadyNotice), out var offer) && offer.Route == binding.Route &&
            offer.Item == id && offer.Freight == freight, "only the accepted physical observation produces Ready");
        if (rebind)
        {
            wire.Sent.Clear();  // the client has not accepted the new cookie yet
            nonce = Guid.NewGuid();
            SendMarket(actorSid, T.PackBind(nonce));
            Assert(T.TryReadBinding(OnlyTo(actorSid, T.BindingReply), out binding) && binding.Nonce == nonce &&
                binding.Route == offer.Route, "explicit Bind accepts the new authenticated cookie");
            Assert(T.TryReadReady(OnlyTo(actorSid, T.ReadyNotice), out var resumed) &&
                resumed.Route == offer.Route && resumed.Witness == offer.Witness && resumed.Freight == freight &&
                resumed.Item == id && resumed.RemainingMs <= offer.RemainingMs &&
                wire.Sent.FindIndex(p => p.Msg is WorldAdminEnvelopeMsg e && e.SubType == T.BindingReply) <
                    wire.Sent.FindIndex(p => p.Msg is WorldAdminEnvelopeMsg e && e.SubType == T.ReadyNotice),
                "Binding precedes one replay of the exact latest pre-Open Ready without extending the native deadline");
            offer = resumed;
        }

        void TryLegacy(MissionDeliverMsg observed)
        {
            ScopedSend(host, leaderSid, observed);
            ScopedSend(host, actorSid, new MissionDeliverMsg { InstanceId = (int)id, PrefabIndex = prefab,
                PortIndex = 0, RequestId = 99, PrepareOnly = true });
            Assert(crew.Treasury[0] == 107 && crew.SavedMissions.Single().DeliveredGoods == 1 &&
                host.Database.Items[id].Placement == ItemPlacementKind.WorldShore,
                "the selected drop cannot enter the old payout path");
        }
        TryLegacy(witness);
        W.Key Key(ulong seq) => new W.Key(binding.Scope, seq, Guid.NewGuid());
        W.Frame Command(W.Frame frame, Guid proof = default)
        {
            wire.Sent.Clear();
            SendMarket(actorSid, T.PackRequest(binding.Route, proof, frame));
            Assert(T.TryReadReply(OnlyTo(actorSid, T.IntentReply), out var route, out var reply) && route == binding.Route,
                "actor's response stays on the exact Market route");
            return reply;
        }
        W.Frame Prepare(W.Key k, T.Ready active) => Command(new W.Frame(W.Tag.Prepare, binding.Run, k,
            kind: AtomicBoundMissionDelivery.Kind, payload: AtomicBoundMissionDelivery.Request(freight, id)), active.Witness);
        W.Frame Confirm(W.Key k, W.Frame quote) => Command(new W.Frame(W.Tag.Confirm, binding.Run, k,
            kind: AtomicBoundMissionDelivery.Kind, payload: quote.CopyBody(), handle: quote.Handle));

        var firstKey = Key(1);
        if (restart != MissionIngressRestart.None)
        {
            Assert(host.WriteEmbeddedCheckpoint() != null, "durable baseline contains the now-loose cargo before the decision");
            if (restart == MissionIngressRestart.Ready)
            {
                RecoverAfterCrash(W.Tag.NotOpenAtCut);
                return;
            }
        }
        var heldQuote = Prepare(firstKey, offer);
        Assert(heldQuote.Type == W.Tag.Quoted && crew.Treasury[0] == 107 && heldQuote.LifetimeMs <= offer.RemainingMs,
            "a real Open has no effect and cannot extend the native witness");
        if (restart == MissionIngressRestart.Open)
        {
            RecoverAfterCrash(W.Tag.PendingNoLiveTicket, heldQuote);
            return;
        }
        Assert(Command(new W.Frame(W.Tag.CancelOrGetResult, binding.Run, firstKey)).Type == W.Tag.NoEffect,
            "Cancel closes the exact typed attempt");
        if (restart == MissionIngressRestart.Cancelled)
        {
            RecoverAfterCrash(W.Tag.NoEffect);
            return;
        }
        TryLegacy(witness);

        void RecoverAfterCrash(W.Tag expected, W.Frame oldQuote = null)
        {
            ulong closedCut = host.Database.LastOperationId;
            host.SimulateCrashDispose(); // no final checkpoint; reopen the baseline plus the real committed WAL tail
            var restoredWire = new CapturingTransport();
            using var restored = new WorldServerHost(path, restoredWire, cfg, prelockedCheckpoints: null,
                qualifyAtomicBoundMissionForTests: true);
            var restoredItem = restored.Database.Items[id];
            var restoredCrew = restored.Database.Crews[crew.CrewId];
            Assert(restored.Database.LastOperationId == closedCut && restoredItem.Placement == ItemPlacementKind.WorldShore &&
                (restoredItem.LocalPos - center).sqrMagnitude <= 1f && restoredCrew.Treasury[0] == 107 &&
                restoredItem.AtomicMissionRecoveryFence == (expected == W.Tag.PendingNoLiveTicket),
                "writer recovery reconstructs the loose item and the current-lineage Open if it exists");
            Join(restored, restoredWire, 71, ids[0]);
            Join(restored, restoredWire, 72, ids[1]);
            var playing = restored.Sessions.ById.Values.Single(p => p.PlayerId == identityForActor.PlayerId);
            var restoredLeader = restored.Sessions.ByNetId[restored.Clusterer.CurrentBubbles.Values.Single().LeaderNetId];
            ulong beforeLegacy = restored.Database.LastOperationId;
            restoredWire.Sent.Clear();
            // The legitimate ordinary native command has no new physical Drop.
            ScopedSend(restored, restoredLeader.SessionId, new MissionDeliverMsg { InstanceId = (int)id,
                PrefabIndex = prefab, PortIndex = 0, RequestId = 100, PrepareOnly = true });
            Assert(restored.Database.LastOperationId == beforeLegacy && restoredCrew.Treasury[0] == 107 &&
                restoredCrew.SavedMissions.Single().DeliveredGoods == 1 && restoredItem.Placement == ItemPlacementKind.WorldShore &&
                restoredWire.Sent.Any(p => p.SessionId == restoredLeader.SessionId && p.Msg is MissionDeliverResultMsg m &&
                    m.RequestId == 100 && !m.Delivered),
                "a restored loose pose with no new witnessed Drop cannot silently enter the old payout route");
            restoredWire.Sent.Clear();
            Guid newNonce = Guid.NewGuid();
            ScopedSend(restored, playing.SessionId, T.PackBind(newNonce), PeerExt.MarketChannel);
            var envelope = restoredWire.Sent.Where(p => p.SessionId == playing.SessionId).Select(p => p.Msg)
                .OfType<WorldAdminEnvelopeMsg>().Single(e => e.SubType == T.BindingReply);
            Assert(T.TryReadBinding(envelope, out var recovered) && recovered.Nonce == newNonce &&
                recovered.Run != binding.Run && recovered.Scope.Equals(firstKey.Stream) &&
                !restoredWire.Sent.Any(p => p.Msg is WorldAdminEnvelopeMsg e && e.SubType == T.ReadyNotice),
                "recovery uses a fresh authenticated route with the exact actor scope, no old Ready");
            W.Frame SendRecovered(W.Frame frame)
            {
                restoredWire.Sent.Clear();
                ScopedSend(restored, playing.SessionId, T.PackRequest(recovered.Route, Guid.Empty, frame), PeerExt.MarketChannel);
                var privateReply = restoredWire.Sent.Where(p => p.SessionId == playing.SessionId).Select(p => p.Msg)
                    .OfType<WorldAdminEnvelopeMsg>().Single(e => e.SubType == T.IntentReply);
                Assert(T.TryReadReply(privateReply, out var cookie, out var decoded) && cookie == recovered.Route, "private recovery reply");
                return decoded;
            }
            var status = SendRecovered(new W.Frame(W.Tag.Status, recovered.Run, firstKey));
            Assert(status.Type == expected && (expected != W.Tag.NoEffect || status.Reason == (ushort)AtomicNoEffect.Cancelled),
                "an authenticated Status distinguishes no Open, a durable Open, and a durable Cancel");
            if (oldQuote != null)
                Assert(SendRecovered(new W.Frame(W.Tag.Confirm, recovered.Run, firstKey,
                    kind: AtomicBoundMissionDelivery.Kind, payload: oldQuote.CopyBody(), handle: oldQuote.Handle)).Type == W.Tag.Refused,
                    "the recovered Open did not restore the confirmation ticket");
            Assert(restoredCrew.Treasury[0] == 107, "recovery did not pay the mission");

            restoredWire.Sent.Clear();
            var freshClaimant = restored.Sessions.ById.Values.Single(p => p != restoredLeader);
            var freshDrop = ObserveDropOn(restored, freshClaimant, restoredLeader.SessionId, id, 102);
            ScopedSend(restored, restoredLeader.SessionId, freshDrop);
            if (freshClaimant == playing)
                Assert(!restoredItem.AtomicMissionRecoveryFence && restoredCrew.Treasury[0] == 107 &&
                    restoredItem.Placement == ItemPlacementKind.WorldShore && restoredWire.Sent.Count(p =>
                        p.SessionId == playing.SessionId && p.Msg is WorldAdminEnvelopeMsg e &&
                        T.TryReadReady(e, out var nextOffer) && nextOffer.Item == id && nextOffer.Route == recovered.Route) == 1,
                    "a fresh witnessed Drop can offer a new hand-in without replaying the old attempt");
            else
                Assert(restoredCrew.Treasury[0] == 197 && restoredItem.Placement == ItemPlacementKind.Tombstone &&
                    !restoredWire.Sent.Any(p => OurPacket(p.Msg)), "a fresh witnessed Drop by an unbound player uses the ordinary settlement");
        }
        wire.Sent.Clear();
        ScopedSend(host, leaderSid, ObserveDrop(id, 14));
        Assert(T.TryReadReady(OnlyTo(actorSid, T.ReadyNotice), out var fresh) && fresh.Witness != offer.Witness,
            "a new witnessed release can be selected without reviving the cancelled attempt");
        var secondKey = Key(2);
        Assert(Prepare(secondKey, offer).Type == W.Tag.Refused, "old Ready cannot claim the new physical release");
        var quote = Prepare(secondKey, fresh);
        Assert(quote.Type == W.Tag.Quoted, "fresh exact command is quoted");
        wire.Sent.Clear();
        SendMarket(leaderSid, T.PackRequest(binding.Route, Guid.Empty, new W.Frame(W.Tag.Status, binding.Run, secondKey)));
        Assert(!wire.Sent.Any(p => OurPacket(p.Msg)), "the physical leader has no access to the drop owner's private attempt");
        var paid = Confirm(secondKey, quote);
        Assert(paid.Type == W.Tag.Applied && crew.Treasury[0] == 197 && crew.SavedMissions.Count == 0 &&
            host.Database.Items[id].Placement == ItemPlacementKind.Tombstone &&
            wire.Sent.Count(p => p.SessionId == actorSid && p.Msg is DespawnObjectMsg remove && remove.InstanceId == (int)id) == 1,
            "one typed commit retires the cargo, updates the shared treasury and publishes canonical effects");
        var repeated = Confirm(secondKey, quote);
        Assert(repeated.Operation == paid.Operation && repeated.BodyEquals(paid.CopyBody()) && crew.Treasury[0] == 197 &&
            !wire.Sent.Any(p => p.Msg is DespawnObjectMsg), "a missed reply does not reapply or reproject the purchase");
        Assert(Command(new W.Frame(W.Tag.CancelOrGetResult, binding.Run, secondKey)).Operation == paid.Operation,
            "Cancel after commit retrieves the original result");

        Guid superseded = binding.Route;
        host.OnPeerDisconnected(actorSid, "fixture readmission");
        actorSid = 64;
        Join(host, wire, actorSid, identityForActor);
        wire.Sent.Clear();
        SendMarket(actorSid, T.PackRequest(superseded, Guid.Empty, new W.Frame(W.Tag.Status, binding.Run, secondKey)));
        Assert(!wire.Sent.Any(p => OurPacket(p.Msg)), "a superseded session cannot assert an old private route");
        SendMarket(actorSid, T.PackBind(nonce));
        Assert(T.TryReadBinding(OnlyTo(actorSid, T.BindingReply), out binding) && binding.Route != superseded,
            "real readmission issues a different route and same durable actor scope");
        Assert(Command(new W.Frame(W.Tag.Status, binding.Run, secondKey)).Operation == paid.Operation &&
            crew.Treasury[0] == 197, "readmission recovers the receipt, never the transient confirmation ticket or another effect");
        actor = host.Sessions.ById[actorSid];

        var following = host.Economy.AcceptCanonicalMission(actor.PlayerId, new CanonicalMissionAcceptRequest
        {
            RequestId = Guid.NewGuid(), CrewId = crew.CrewId, WorldEpoch = db.WorldEpoch,
            JournalRevision = host.Database.DomainRevision, DockPosition = center, DockRotation = Quaternion.identity,
            Offer = new MissionEntry { OriginPort = 9, DestinationPort = 0, GoodCount = 1,
                TotalPrice = 120, GoodPrefabIndex = prefab, DueDay = host.Database.GameDay + 5, Distance = 10 }
        }, utc + 1, out var afterReadmission);
        Assert(following.Status == (byte)OperationReceiptStatus.Applied && afterReadmission.Length == 1, "a new bound mission");
        id = afterReadmission[0];
        freight = host.Economy.FreightId(crew.CrewId, 0);
        wire.Sent.Clear();
        var lastObserved = ObserveDrop(id, 16);
        ScopedSend(host, leaderSid, lastObserved);
        Assert(T.TryReadReady(OnlyTo(actorSid, T.ReadyNotice), out var lastOffer), "fresh Ready after readmission");
        var thirdKey = Key(3);
        var thirdQuote = Prepare(thirdKey, lastOffer);
        Assert(thirdQuote.Type == W.Tag.Quoted, "a live unconfirmed attempt before changing route");
        var oldConfirm = new W.Frame(W.Tag.Confirm, binding.Run, thirdKey, kind: AtomicBoundMissionDelivery.Kind,
            payload: thirdQuote.CopyBody(), handle: thirdQuote.Handle);
        superseded = binding.Route;
        host.OnPeerDisconnected(actorSid, "fixture loses a live quote");
        actorSid = 65;
        Join(host, wire, actorSid, identityForActor);
        actor = host.Sessions.ById[actorSid];
        wire.Sent.Clear();
        SendMarket(actorSid, T.PackRequest(superseded, Guid.Empty, oldConfirm));
        ScopedSend(host, leaderSid, lastObserved);
        Assert(!wire.Sent.Any(p => OurPacket(p.Msg)) && crew.Treasury[0] == 197 &&
            host.Database.Items[id].Placement == ItemPlacementKind.WorldShore,
            "neither an old confirmation nor the old physical observation pays after loss of authority");
        SendMarket(actorSid, T.PackBind(nonce));
        Assert(T.TryReadBinding(OnlyTo(actorSid, T.BindingReply), out binding), "new route can inspect the unfinished attempt");
        Assert(Command(new W.Frame(W.Tag.Status, binding.Run, thirdKey)).Type == W.Tag.PendingNoLiveTicket &&
            Confirm(thirdKey, thirdQuote).Type == W.Tag.Refused, "the current route cannot renew or execute a prior route's ticket");

        host.OnPeerDisconnected(actorSid, "fixture opts out on a later connection");
        actorSid = 66;
        Join(host, wire, actorSid, identityForActor);
        actor = host.Sessions.ById[actorSid];
        wire.Sent.Clear();
        ScopedSend(host, leaderSid, ObserveDrop(id, 18));
        Assert(crew.Treasury[0] == 317 && host.Database.Items[id].Placement == ItemPlacementKind.Tombstone &&
            !wire.Sent.Any(p => OurPacket(p.Msg)), "only a new physically proven drop after opting out returns to the ordinary handler");
    }
}
