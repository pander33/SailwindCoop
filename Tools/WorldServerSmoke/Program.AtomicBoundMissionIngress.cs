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
    private static void TestAtomicMissionIngress(string root, bool standard, bool staged = false)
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
            qualifyAtomicBoundMissionForTests: standard || staged); // standard host overrides even an explicit test request
        crew = host.Database.Crews[crew.CrewId];

        const HelloExtClientFeatures nativeMission = HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo |
            HelloExtClientFeatures.ReleasedMissionDelivery | HelloExtClientFeatures.PreparedMissionHistory |
            HelloExtClientFeatures.CanonicalMissionAcceptV1;
        Guid nonce = Guid.NewGuid();
        bool OurPacket(INetMessage message) => message is WorldAdminEnvelopeMsg env && T.IsOurSubtype(env.SubType);
        void SendMarket(uint sid, WorldAdminEnvelopeMsg message) => ScopedSend(host, sid, message, PeerExt.MarketChannel);
        void Join(uint sid, ClientIdentity identity)
        {
            host.OnPeerConnected(sid, "127.0.0.1:" + (9000 + sid));
            ScopedSend(host, sid, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = cfg.WorldId,
                PlayerName = "Freighter", IdentityPubKey = identity.PublicKey, Avatar = "npc:auto|scoped",
            });
            var challenge = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(a => a.Mode == 0);
            ScopedSend(host, sid, new HelloExtMsg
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
                CachedTemplateSha256 = host.Checkpoints.TemplateSha256
            });
            ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            Assert(ScopedAuthorityWire.TryKey(ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single(), out var scoped),
                "real scoped handshake reached the join cut");
            int before = wire.Sent.Count(p => p.SessionId == sid && OurPacket(p.Msg));
            SendMarket(sid, T.PackBind(nonce));
            Assert(wire.Sent.Count(p => p.SessionId == sid && OurPacket(p.Msg)) == before,
                "correctly framed staging request before Playing receives nothing");
            ScopedSceneReady(host, scoped);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, scoped)));
            Assert(host.Sessions.ById[sid].Stage == PeerJoinStage.Playing &&
                host.Sessions.ById[sid].SupportsReleasedMissionDelivery, "real admission and native mission cohort");
        }

        Join(61, ids[0]);
        Join(62, ids[1]);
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


        uint rev = 2;
        MissionDeliverMsg ObserveDrop(uint itemId, uint req)
        {
            var item = host.Database.Items[itemId];
            void Pose(uint holder, uint request)
            {
                var update = new ItemStateMsg
                {
                    InstanceId = (int)itemId, PrefabIndex = prefab, Sold = true, Frame = CoordFrame.World,
                    Pos = center, Rot = Quaternion.identity, Revision = ++rev, HolderNetId = holder,
                    Requester = actor.NetId, RequestId = request
                };
                ScopedSend(host, leaderSid, update);
                Assert(item.ItemRevision == rev && item.Placement == (holder == 0 ? ItemPlacementKind.WorldShore : ItemPlacementKind.PlayerHand),
                    "the actual leader applied the matching accepted item transition");
            }
            Pose(actor.NetId, req - 1);
            ScopedSend(host, actorSid, new ItemRequestMsg { Action = ItemAction.Drop, RequestId = req, InstanceId = (int)itemId,
                PrefabIndex = prefab, Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Sold = true });
            Pose(0, req);
            return new MissionDeliverMsg { InstanceId = (int)itemId, PrefabIndex = prefab, PortIndex = 0,
                RequestId = req, ReleaseActor = actor.NetId, ReleaseRevision = rev };
        }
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
            ScopedSend(host, leaderSid, ObserveDrop(idsCargo[1], 12));
            Assert(crew.Treasury[0] == 197 && crew.SavedMissions.Count == 0 &&
                host.Database.Items[idsCargo[1]].Placement == ItemPlacementKind.Tombstone &&
                !wire.Sent.Any(p => OurPacket(p.Msg)), "valid old hand-in is unchanged on a disabled host");
            return;
        }
        Assert(T.TryReadBinding(OnlyTo(actorSid, T.BindingReply), out var binding) && binding.Nonce == nonce &&
            binding.Scope.Actor == actor.PlayerId && binding.Scope.World == world, "private authority and current scope came from the admitted route");
        uint id = idsCargo[1];
        wire.Sent.Clear();
        var witness = ObserveDrop(id, 12);
        ScopedSend(host, leaderSid, witness);
        Assert(T.TryReadReady(OnlyTo(actorSid, T.ReadyNotice), out var offer) && offer.Route == binding.Route &&
            offer.Item == id && offer.Freight == freight, "only the accepted physical observation produces Ready");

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
        var heldQuote = Prepare(firstKey, offer);
        Assert(heldQuote.Type == W.Tag.Quoted && crew.Treasury[0] == 107 && heldQuote.LifetimeMs <= offer.RemainingMs,
            "a real Open has no effect and cannot extend the native witness");
        Assert(Command(new W.Frame(W.Tag.CancelOrGetResult, binding.Run, firstKey)).Type == W.Tag.NoEffect,
            "Cancel closes the exact typed attempt");
        TryLegacy(witness);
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
        Join(actorSid, identityForActor);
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
        Join(actorSid, identityForActor);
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
        Join(actorSid, identityForActor);
        actor = host.Sessions.ById[actorSid];
        wire.Sent.Clear();
        ScopedSend(host, leaderSid, ObserveDrop(id, 18));
        Assert(crew.Treasury[0] == 317 && host.Database.Items[id].Placement == ItemPlacementKind.Tombstone &&
            !wire.Sent.Any(p => OurPacket(p.Msg)), "only a new physically proven drop after opting out returns to the ordinary handler");
    }
}
