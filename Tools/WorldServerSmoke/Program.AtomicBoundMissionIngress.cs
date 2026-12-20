using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;

using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using T = SailwindCoop.Net.AtomicBoundMissionTransport;
using W = SailwindCoop.Net.AtomicIntentWire;
using P = SailwindCoop.Net.AtomicLeaderMissionProofWire;

internal static partial class Program
{
    private enum MissionIngressRestart { None, Ready, Open, Cancelled }
    private enum OwnLeaderHandIn { None, Ordered, Reordered, NoOrdered, ChangedScope, ChangedWhileHeld, Expired,
        ChangedWallet, Restart, Busy, Unbound, BindAfterDrop, WalletEligibleAfterDrop, OldQueue, UnboundOldQueue }

    private static void TestAtomicMissionIngress(string root, bool standard, bool staged = false,
        int claimLimit = 4096, MissionIngressRestart restart = MissionIngressRestart.None,
        OwnLeaderHandIn own = OwnLeaderHandIn.None)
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

        // Ordinary native evidence intentionally applies only to the initial,
        // never-revoked leader scope. A second join can rotate that real scope,
        // so prove the unbound/elect-once path without a topology change first.
        bool singleLeaderAdmission = own == OwnLeaderHandIn.Unbound || own == OwnLeaderHandIn.BindAfterDrop;
        Join(host, wire, 61, ids[0]);
        if (!singleLeaderAdmission) Join(host, wire, 62, ids[1]);
        var participants = host.Sessions.ById.Values.ToArray();
        var area = host.Clusterer.CurrentBubbles.Values.Single();
        WorldClientSession leader = participants.Single(p => p.NetId == area.LeaderNetId);
        WorldClientSession actor = singleLeaderAdmission ? leader : participants.Single(p => p != leader);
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

        void TestOwnLeader()
        {
            Assert(staged && !standard && restart == MissionIngressRestart.None, "owner ingress runs only in the isolated stage");
            uint crate = idsCargo[1];
            var cargo = host.Database.Items[crate];
            wire.Sent.Clear();
            T.Binding bound = default;
            bool initiallyUnbound = own == OwnLeaderHandIn.Unbound || own == OwnLeaderHandIn.BindAfterDrop ||
                own == OwnLeaderHandIn.UnboundOldQueue;
            void BindOwnLeader(Guid value)
            {
                SendMarket(leaderSid, T.PackBind(value));
                Assert(T.TryReadBinding(OnlyTo(leaderSid, T.BindingReply), out bound) &&
                    bound.Nonce == value && bound.Scope.Actor == leader.PlayerId, "actual scoped leader binds to its own private route");
            }
            if (!initiallyUnbound) BindOwnLeader(nonce);

            WorldAdminEnvelopeMsg PackOwn(P.Phase step, INetMessage inner, uint revision, Guid cookie)
            {
                var packet = P.Pack(new P.Stamp(cookie, step, revision), inner);
                Assert(packet != null, "exact private native evidence envelope");
                return packet;
            }
            void Native(uint request, bool wrap = true, Guid? route = null, uint? releasedRevision = null)
            {
                var message = new MissionDeliverMsg
                {
                    InstanceId = (int)crate, PrefabIndex = prefab, PortIndex = 0, RequestId = request, PrepareOnly = true,
                };
                Guid cookie = route ?? bound.Route;
                ScopedSend(host, leaderSid, wrap && cookie != Guid.Empty ?
                    (INetMessage)PackOwn(P.Phase.Port, message, releasedRevision ?? cargo.ItemRevision, cookie) : message, PeerExt.InteractiveChannel);
            }
            void NoSettlement(string why) => Assert(host.Database.Items[crate].Placement != ItemPlacementKind.Tombstone &&
                crew.Treasury[0] == 107 && crew.SavedMissions.Single().DeliveredGoods == 1, why);
            void NoReady(string why)
            {
                NoSettlement(why);
                Assert(!wire.Sent.Any(p => p.Msg is WorldAdminEnvelopeMsg env && env.SubType == T.ReadyNotice), why);
            }
            void Pose(uint holder, uint revision, long tick, bool ordered = true, float x = 0, uint sender = 0,
                bool wrap = true, Guid? route = null)
            {
                // Both native messages use the established Interactive lane.
                // Own-leader ItemState contains no member's Drop request or ACK.
                var update = new ItemStateMsg
                {
                    InstanceId = (int)crate, PrefabIndex = prefab, Sold = true, Frame = CoordFrame.World,
                    Pos = center + new Vector3(x, 0, 0), Rot = Quaternion.identity, Revision = revision,
                    HolderNetId = holder, Tick = tick,
                };
                var writer = new NetDataWriter();
                Guid cookie = route ?? bound.Route;
                INetMessage packet = ordered && wrap && cookie != Guid.Empty
                    ? PackOwn(holder != 0 ? P.Phase.Hand : P.Phase.Loose, update, revision, cookie)
                    : update;
                packet.Serialize(writer);
                host.OnPacketReceived(sender == 0 ? leaderSid : sender, PeerExt.InteractiveChannel,
                    ordered ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable, packet.Type,
                    new ArraySegment<byte>(writer.CopyData()));
            }
            void Rotate()
            {
                var old = leader.ScopedJoin;
                leader.SubscriptionId = old.Subscription + 1;
                leader.ScopedJoin = new ScopedJoinKey(old.Run, old.Session, leader.SubscriptionId, old.WorldEpoch,
                    old.Tick, old.OpId, old.DomainRevision);
                host.RefreshScopedAtomicIntentRoute(leader);
            }
            T.Ready PrivateReady()
            {
                Assert(T.TryReadReady(OnlyTo(leaderSid, T.ReadyNotice), out var ready) && ready.Route == bound.Route &&
                    ready.Item == crate && ready.Freight == freight, "only the current leader receives its exact cargo offer");
                return ready;
            }
            W.Frame Command(W.Frame frame, Guid proof = default)
            {
                wire.Sent.Clear();
                SendMarket(leaderSid, T.PackRequest(bound.Route, proof, frame));
                Assert(T.TryReadReply(OnlyTo(leaderSid, T.IntentReply), out var cookie, out var reply) && cookie == bound.Route,
                    "private reply belongs to the actual leader's verified route");
                return reply;
            }

            uint idle = cargo.ItemRevision;
            if (!singleLeaderAdmission)
            {
                Pose(leader.NetId, idle + 1, 100, sender: actorSid);
                Assert(cargo.Placement == ItemPlacementKind.WorldShore && cargo.ItemRevision == idle,
                    "a member's pose cannot create a leader hand");
            }
            Pose(0, idle + 1, 101, wrap: false);
            wire.Sent.Clear();
            Native(101);
            NoReady("a fresh but position-only loose pose has no custody proof");

            uint held = cargo.ItemRevision + 1, dropped = held + 1;
            if (own == OwnLeaderHandIn.OldQueue || own == OwnLeaderHandIn.UnboundOldQueue)
            {
                Guid oldCookie = bound.Route;
                Rotate();
                wire.Sent.Clear();
                if (oldCookie != Guid.Empty)
                {
                    BindOwnLeader(Guid.NewGuid());
                    Assert(bound.Route != oldCookie, "authenticated hand-in for the replacement scope");
                    Pose(leader.NetId, held, 102, route: oldCookie);
                    Pose(0, dropped, 103, route: oldCookie);
                    Native(103, route: oldCookie, releasedRevision: dropped);
                    Assert(cargo.ItemRevision == idle + 1 && cargo.Placement == ItemPlacementKind.WorldShore,
                        "the old scoped native frames cannot even update the current placement");
                    NoReady("old scoped pickup, drop and port do not provide evidence in the new scope");
                }
                Pose(leader.NetId, held, 102, wrap: false);
                Pose(0, dropped, 103, wrap: false);
                Native(104, wrap: false);
                if (bound.Valid) Native(105);
                Assert(cargo.ItemRevision == dropped && cargo.Placement == ItemPlacementKind.WorldShore,
                    "stock packets may still update physical visibility");
                NoReady("queued ordinary native traffic cannot manufacture freight authority after the route rotates");
                return;
            }
            wire.Sent.Clear();
            Pose(leader.NetId, held, 102); // real handler accepts the actual prior hand
            Assert(cargo.Placement == ItemPlacementKind.PlayerHand && cargo.HolderPlayerId == leader.PlayerId &&
                cargo.ItemRevision == held && (singleLeaderAdmission || wire.Sent.Any(p => p.SessionId == actorSid && p.Msg is ItemStateMsg item &&
                    item.InstanceId == (int)crate && item.HolderNetId == leader.NetId)),
                "true held state accepted and projected before the same-lane rapid release");
            Native(102); // No owner Drop yet: never associate this event with future custody.
            NoReady("entering the port while still holding cannot pre-authorize a future drop");
            if (own == OwnLeaderHandIn.ChangedWhileHeld)
            {
                Rotate();
                wire.Sent.Clear();
                Pose(0, dropped, 104);
                Native(103);
                Pose(0, dropped, 105, wrap: false);
                Native(104, wrap: false);
                NoReady("the new scope cannot borrow an accepted Hand from the old scope");
                return;
            }
            bool reordered = own == OwnLeaderHandIn.Reordered || own == OwnLeaderHandIn.NoOrdered;
            if (own == OwnLeaderHandIn.WalletEligibleAfterDrop) crew.UseSharedTreasury = false;
            Pose(0, dropped, reordered ? 107 : 104, ordered: !reordered, x: reordered ? .5f : 0f);
            Assert(cargo.Placement == ItemPlacementKind.WorldShore && cargo.ItemRevision == dropped &&
                cargo.HolderPlayerId == Guid.Empty, "accepted native Hand -> Loose keeps the crate in the world");
            NoReady("pickup and release alone never open a mission quote");

            if (own == OwnLeaderHandIn.ChangedScope)
            {
                Rotate();
                wire.Sent.Clear();
                Native(103);
                NoReady("old scoped custody cannot be inherited by a new grant");
                Guid previous = bound.Route;
                BindOwnLeader(Guid.NewGuid());
                Assert(bound.Route != previous, "fresh auth does not renew old drop");
                Native(104);
                NoReady("even after rebind the stale release cannot be settled");
                return;
            }
            if (own == OwnLeaderHandIn.Expired)
            {
                host.Tick(host.ClockMs + 5500L);
                wire.Sent.Clear();
                Native(103);
                NoReady("expiry does not fall back to ordinary payment");
                return;
            }
            if (own == OwnLeaderHandIn.ChangedWallet)
            {
                crew.UseSharedTreasury = false;
                Native(103);
                NoReady("an elected own Drop cannot quietly divert the reward to a new wallet");
                return;
            }

            if (own == OwnLeaderHandIn.WalletEligibleAfterDrop)
            {
                crew.UseSharedTreasury = true;
                Native(103);
                NoReady("a later shared wallet must not re-elect a Drop chosen for ordinary handling or change its wallet");
                return;
            }
            if (own == OwnLeaderHandIn.BindAfterDrop)
            {
                wire.Sent.Clear();
                BindOwnLeader(Guid.NewGuid());
                Native(109);
                NoReady("a new private port witness cannot change a Drop already elected to ordinary handling");
            }
            if (bound.Valid && !initiallyUnbound)
            {
                wire.Sent.Clear();
                Native(110, wrap: false);
                NoReady("the ordinary port request cannot confirm a protected physical Drop");
            }
            wire.Sent.Clear();
            Native(103, wrap: !initiallyUnbound);
            if (own == OwnLeaderHandIn.Unbound || own == OwnLeaderHandIn.BindAfterDrop)
            {
                Assert(host.Database.Items[crate].Placement == ItemPlacementKind.Tombstone && crew.Treasury[0] == 197 &&
                    crew.SavedMissions.Count == 0 && !wire.Sent.Any(p => OurPacket(p.Msg)),
                    "the original unbound Drop stays ordinary even if a private binding later appears: " +
                    "treasury=" + crew.Treasury[0] + " placement=" + host.Database.Items[crate].Placement +
                    " revoked=" + leader.StagedFreightScopeWasRevoked +
                    " result=" + string.Join(" / ", wire.Sent.Select(p => p.Msg).OfType<MissionDeliverResultMsg>().Select(m => m.Text)));
                return;
            }
            if (own == OwnLeaderHandIn.Busy)
            {
                NoReady("an elected own Drop refuses capacity without entering ordinary settlement");
                Assert(wire.Sent.Count(p => p.SessionId == leaderSid && p.Msg is GameplayNoticeMsg n &&
                    n.Detail.Contains("queue is busy")) == 1, "busy notice belongs to the actual leader");
                Native(104);
                NoReady("a new observer request cannot retry the same busy drop as ordinary payment");
                return;
            }
            if (reordered)
            {
                NoReady("an unordered free preview needs the exact ordered confirmation");
                Pose(0, dropped - 1, 103); // stale scoped reliable could not have confirmed a different revision
                Pose(0, dropped, 105, wrap: false);
                NoReady("neither an older scoped revision nor a plain ordered frame certifies the current drop");
                if (own == OwnLeaderHandIn.Reordered) Pose(0, dropped, 106);
                host.Tick(host.ClockMs + 750L);
                Assert((cargo.LocalPos - (center + new Vector3(.5f, 0, 0))).sqrMagnitude < .01f,
                    "the delayed reliable state cannot rewind the accepted position");
                if (own == OwnLeaderHandIn.NoOrdered)
                {
                    NoReady("bounded wait without the ordered release refuses without paying");
                    return;
                }
            }

            var offer = PrivateReady();
            wire.Sent.Clear();
            Native(103); Native(104);
            NoReady("neither exact nor separate native trigger requests replay the chosen drop");
            var key = new W.Key(bound.Scope, 1, Guid.NewGuid());
            if (own == OwnLeaderHandIn.Restart)
                Assert(host.WriteEmbeddedCheckpoint() != null, "covered loose pose and no commerce before Open");
            var quote = Command(new W.Frame(W.Tag.Prepare, bound.Run, key, kind: AtomicBoundMissionDelivery.Kind,
                payload: AtomicBoundMissionDelivery.Request(freight, crate)), offer.Witness);
            Assert(quote.Type == W.Tag.Quoted && quote.LifetimeMs <= offer.RemainingMs, "shared typed writer gives the owner a bounded quote");
            NoSettlement("quote does not retire or pay the leader's crate");

            if (own == OwnLeaderHandIn.Restart)
            {
                ulong cut = host.Database.LastOperationId;
                host.SimulateCrashDispose();
                var recoveredWire = new CapturingTransport();
                using var recovered = new WorldServerHost(path, recoveredWire, cfg, prelockedCheckpoints: null,
                    qualifyAtomicBoundMissionForTests: true);
                Assert(recovered.Database.LastOperationId == cut, "writer replay recovered the exact Open");
                Join(recovered, recoveredWire, 75, ids[0]);
                Join(recovered, recoveredWire, 76, ids[1]);
                var lead = recovered.Sessions.ByNetId[recovered.Clusterer.CurrentBubbles.Values.Single().LeaderNetId];
                var owner = recovered.Sessions.ById.Values.Single(p => p.PlayerId == leader.PlayerId);
                ScopedSend(recovered, lead.SessionId, new MissionDeliverMsg { InstanceId = (int)crate,
                    PrefabIndex = prefab, PortIndex = 0, RequestId = 103, PrepareOnly = true });
                Assert(recovered.Database.Crews[crew.CrewId].Treasury[0] == 107 &&
                    recovered.Database.Items[crate].Placement == ItemPlacementKind.WorldShore,
                    "old loose leader cargo on a restored Open cannot pay through the ordinary path");
                recoveredWire.Sent.Clear();
                ScopedSend(recovered, owner.SessionId, T.PackBind(nonce), PeerExt.MarketChannel);
                var bindingMsg = recoveredWire.Sent.Where(p => p.SessionId == owner.SessionId).Select(p => p.Msg)
                    .OfType<WorldAdminEnvelopeMsg>().Single(p => p.SubType == T.BindingReply);
                Assert(T.TryReadBinding(bindingMsg, out var newBinding) && newBinding.Scope.Equals(key.Stream) &&
                    newBinding.Run != bound.Run && newBinding.Route != bound.Route, "recovery binds to the same actor with a fresh run and route");
                ScopedSend(recovered, owner.SessionId, T.PackRequest(newBinding.Route, Guid.Empty,
                    new W.Frame(W.Tag.Status, newBinding.Run, key)), PeerExt.MarketChannel);
                var replyMsg = recoveredWire.Sent.Where(p => p.SessionId == owner.SessionId).Select(p => p.Msg)
                    .OfType<WorldAdminEnvelopeMsg>().Single(p => p.SubType == T.IntentReply);
                Assert(T.TryReadReply(replyMsg, out _, out var reply) && reply.Type == W.Tag.PendingNoLiveTicket &&
                    !recoveredWire.Sent.Any(p => p.Msg is WorldAdminEnvelopeMsg env && env.SubType == T.ReadyNotice),
                    "existing owner receipt recovery remains private and no live ticket survives");
                return;
            }

            var confirm = new W.Frame(W.Tag.Confirm, bound.Run, key, kind: AtomicBoundMissionDelivery.Kind,
                payload: quote.CopyBody(), handle: quote.Handle);
            var paid = Command(confirm);
            Assert(paid.Type == W.Tag.Applied && crew.Treasury[0] == 197 && crew.SavedMissions.Count == 0 &&
                cargo.Placement == ItemPlacementKind.Tombstone &&
                wire.Sent.Count(p => p.SessionId == actorSid && p.Msg is DespawnObjectMsg remove && remove.InstanceId == (int)crate) == 1,
                "the sole authoritative close pays and the observer gets one public retirement");
            var again = Command(confirm);
            Assert(again.Operation == paid.Operation && again.BodyEquals(paid.CopyBody()) && crew.Treasury[0] == 197 &&
                !wire.Sent.Any(p => p.Msg is DespawnObjectMsg), "a duplicate Confirm reads, not replays, the paid outcome");
        }
        WorldAdminEnvelopeMsg OnlyTo(uint sid, ushort subtype)
        {
            var sent = wire.Sent.Where(p => p.Msg is WorldAdminEnvelopeMsg e && e.SubType == subtype).ToArray();
            Assert(sent.Length == 1 && sent[0].SessionId == sid && sent[0].Channel == PeerExt.MarketChannel &&
                sent[0].Method == DeliveryMethod.ReliableOrdered, "private staged frame is addressed only to its admitted actor");
            return (WorldAdminEnvelopeMsg)sent[0].Msg;
        }

        wire.Sent.Clear();
        if (singleLeaderAdmission)
        {
            uint rev = host.Database.Items[idsCargo[0]].ItemRevision + 1;
            foreach (uint holder in new[] { leader.NetId, 0u })
                ScopedSend(host, leaderSid, new ItemStateMsg
                {
                    InstanceId = (int)idsCargo[0], PrefabIndex = prefab, Frame = CoordFrame.World,
                    Pos = center, Rot = Quaternion.identity, Sold = true, HolderNetId = holder, Revision = rev++,
                });
            ScopedSend(host, leaderSid, new MissionDeliverMsg { InstanceId = (int)idsCargo[0],
                PrefabIndex = prefab, PortIndex = 0, RequestId = 10, PrepareOnly = true });
        }
        else
        {
            var first = ObserveDrop(idsCargo[0], 10);
            ScopedSend(host, leaderSid, first);
        }
        Assert(crew.Treasury[0] == 107 && crew.SavedMissions.Single().DeliveredGoods == 1 &&
            host.Database.Items[idsCargo[0]].Placement == ItemPlacementKind.Tombstone &&
            !wire.Sent.Any(p => OurPacket(p.Msg)), "without negotiation, the original one-shot hand-in still works");

        if (own != OwnLeaderHandIn.None)
        {
            TestOwnLeader();
            return;
        }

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
