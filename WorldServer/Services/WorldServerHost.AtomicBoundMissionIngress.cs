using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using W = SailwindCoop.Net.AtomicIntentWire;
using T = SailwindCoop.Net.AtomicBoundMissionTransport;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly bool _qualifiedAtomicBoundMissionStage;
        private const int MaximumAtomicMissionClaims = 4096;
        private readonly int _atomicMissionClaimLimit;
        private readonly Dictionary<uint, AtomicMissionClaim> _atomicMissionClaims = new Dictionary<uint, AtomicMissionClaim>();

        private sealed class AtomicMissionClaim
        {
            internal DeliveryRoute Proof;
            internal Guid Route, Witness;
            internal AtomicIntentKey? OpenKey;
        }

        private bool AtomicMissionStageConfigured => _qualifiedAtomicBoundMissionStage &&
            (Database.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0;
        private bool AtomicMissionStageAvailable => AtomicMissionStageConfigured && !IsDraining;

        private bool TryGetAtomicMissionBinding(WorldClientSession session, out T.Binding binding)
        {
            binding = default;
            if (!AtomicMissionStageAvailable || session == null || session.AtomicBoundMissionBindNonce == Guid.Empty ||
                !session.SurveyedVanillaMissionScene || !session.SupportsReleasedMissionDelivery ||
                !TryGetStagedAtomicIntentRoute(session, session.PlayerId, out var route) ||
                !Guid.TryParse(Database.WorldId, out var world)) return false;
            binding = new T.Binding(session.AtomicBoundMissionBindNonce, session.ScopedJoin.Run, route,
                new W.Scope(world, Database.WorldEpoch, AtomicIntentWal.ReadLineage(Database), session.PlayerId));
            return binding.Valid;
        }

        private void SendAtomicBoundMissionBinding(WorldClientSession session)
        {
            if (TryGetAtomicMissionBinding(session, out var binding))
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, T.PackBinding(binding));
        }

        private void RestoreAtomicMissionOpenFences()
        {
            if (!AtomicMissionStageConfigured) return;
            foreach (var open in WalTx.AtomicIntents.CopyCommittedOpensForDomain(AtomicBoundMissionDelivery.Kind))
            {
                if (!AtomicBoundMissionDelivery.TryRequest(open.Request, out var freight, out uint id) ||
                    !Database.Items.TryGetValue(id, out var item) || item.Placement == ItemPlacementKind.Tombstone) continue;
                var terms = AtomicBoundMissionDelivery.Terms.Read(open.Terms);
                if (item.PrefabIndex != terms.Prior.GoodPrefabIndex || item.MissionIndex != terms.Prior.MissionIndex ||
                    item.LifecycleRevision > terms.Lifecycle ||
                    Economy.FreightId(terms.Crew, terms.Prior.MissionIndex) != freight ||
                    !EconomyEngine.MatchesFreight(Database, terms.Crew, terms.Prior, item)) continue;
                item.AtomicMissionFenceLifecycle = terms.Lifecycle;
                item.AtomicMissionFenceRevision = terms.ItemRevision;
                item.AtomicMissionRecoveryFence = true;
            }
        }

        private bool BlocksLegacyAtomicBoundMission(uint itemId)
        {
            if (!_qualifiedAtomicBoundMissionStage) return false;
            lock (Economy.TxSyncRoot)
                return Database.Items.TryGetValue(itemId, out var cargo) && cargo.Placement != ItemPlacementKind.Tombstone &&
                    cargo.AtomicMissionFenceRevision != 0;
        }

        // A selected drop cannot fall back to a legacy payment on timeout,
        // Cancel, resource refusal or route loss. The fence lives on the
        // existing crate, independently of the bounded live offer cache.
        private bool TryStageAtomicBoundMission(WorldClientSession source, DeliveryRoute proof, bool positionConfirmed)
        {
            if (!_qualifiedAtomicBoundMissionStage || proof.Item <= 0 ||
                proof.Release?.IsOwnLeaderDrop == true && !proof.Release.OwnLeaderElectedAtomic) return false;
            T.Ready ready = default;
            string refusal = null;
            Guid chosenRoute;
            lock (Economy.TxSyncRoot)
            {
                uint item = (uint)proof.Item;
                if (!Database.Items.TryGetValue(item, out var cargo) || cargo.Placement == ItemPlacementKind.Tombstone) return false;
                bool fenced = cargo.AtomicMissionFenceRevision != 0;
                // Revision is set only by the actual authority's accepted
                // hand-to-loose transition, never by the submitter's packet.
                if (!positionConfirmed || !proof.PrepareOnly || !proof.CheckGoldRock ||
                    proof.Release?.Witnessed != true || proof.Release.Revision == 0 ||
                    !TryResolveMissionDeliveryRoute(proof, out var current, out _, out var actor, out _, out _) ||
                    !ReferenceEquals(current, source) || !StillReleasedForSettlement(source, actor, cargo, proof) ||
                    !MeetsPreparedMissionPosition(proof)) return fenced;
                if (fenced)
                {
                    if (!cargo.AtomicMissionRecoveryFence && cargo.AtomicMissionFenceLifecycle == proof.Lifecycle &&
                        cargo.AtomicMissionFenceRevision == proof.Release.Revision) return true;
                    _atomicMissionClaims.Remove(item);
                    cargo.AtomicMissionFenceLifecycle = cargo.AtomicMissionFenceRevision = 0;
                    cargo.AtomicMissionRecoveryFence = false; // a fresh physical observation supersedes old consent
                }
                if (!TryGetAtomicMissionBinding(source, out var binding)) return false;
                var captured = ResolveAtomicBoundMissionWitness(source, proof, CurrentLogicMs(), out _);
                if (captured == null || cargo.Placement != ItemPlacementKind.WorldShore ||
                    Economy.ResolveActiveWallet(actor, out var shared) == null || shared?.CrewId != proof.Crew) return false;
                chosenRoute = binding.Route;
                cargo.AtomicMissionFenceLifecycle = proof.Lifecycle;
                cargo.AtomicMissionFenceRevision = proof.Release.Revision;
                Guid witness = Guid.NewGuid();
                var scope = binding.Scope;
                var preview = new AtomicIntentKey(scope.World, scope.Epoch, scope.Lineage, scope.Actor, 1, witness);
                if (Economy.QuoteAtomicBoundMission(preview, AtomicBoundMissionDelivery.Request(proof.Freight, item), captured) == null)
                    refusal = "The hand-in terms changed. Pick up the cargo and try again.";
                else
                {
                    long now = CurrentLogicMs();
                    if (_atomicMissionClaims.Count >= _atomicMissionClaimLimit) PruneAtomicMissionClaims(now);
                    long remaining = Math.Min(proof.Expires, proof.Release.Route.Expires) - now;
                    if (remaining <= 0) refusal = "The hand-in observation expired. Pick up the cargo and try again.";
                    else if (_atomicMissionClaims.Count >= _atomicMissionClaimLimit)
                        refusal = "The hand-in queue is busy. Pick up the cargo and try again.";
                    else
                    {
                        _atomicMissionClaims.Add(item, new AtomicMissionClaim { Proof = proof, Witness = witness, Route = binding.Route });
                        source.LatestAtomicBoundMissionReadyItem = item;
                        ready = new T.Ready(binding.Route, witness, proof.Freight, item, (int)remaining);
                    }
                }
            }

            if (TryGetAtomicMissionBinding(source, out var currentBinding) && currentBinding.Route == chosenRoute)
            {
                if (ready.Valid)
                    _transport.SendToPeer(source.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, T.PackReady(ready));
                else
                    SendGameplayNoticeExternal(source.NetId, 0, GameplayNoticeKind.ActionUnavailable, refusal);
            }
            SendReleasedMissionObserverResult(proof.ObserverReceipt, false, proof.Release.IsOwnLeaderDrop
                ? (ready.Valid ? "Open the cargo hand-in panel to review this delivery." : refusal)
                : "This drop belongs to the cargo owner's hand-in.");
            return true;
        }

        private void PruneAtomicMissionClaims(long now)
        {
            var retired = new List<uint>();
            foreach (var claim in _atomicMissionClaims)
                if (claim.Value.Proof.Expires <= now || !_missionReleases.TryGetValue(claim.Key, out var release) ||
                    release != claim.Value.Proof.Release || !Database.Items.TryGetValue(claim.Key, out var row) ||
                    row.Placement == ItemPlacementKind.Tombstone)
                    retired.Add(claim.Key);
            foreach (uint id in retired) _atomicMissionClaims.Remove(id); // never remove the crate's legacy fence here
        }

        private void ReplayLatestAtomicMissionReady(WorldClientSession session)
        {
            T.Ready ready;
            lock (Economy.TxSyncRoot)
            {
                if (!TryGetAtomicMissionBinding(session, out var binding) ||
                    !_atomicMissionClaims.TryGetValue(session.LatestAtomicBoundMissionReadyItem, out var claim) ||
                    claim.Route != binding.Route || claim.OpenKey.HasValue ||
                    ResolveAtomicBoundMissionWitness(session, claim.Proof, CurrentLogicMs(), out long remaining) == null) return;
                ready = new T.Ready(binding.Route, claim.Witness, claim.Proof.Freight, (uint)claim.Proof.Item, (int)remaining);
            }
            if (TryGetAtomicMissionBinding(session, out var current) && current.Route == ready.Route)
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, T.PackReady(ready));
        }

        private AtomicMissionClaim FindAtomicMissionClaim(WorldClientSession source, Guid route, byte[] request)
        {
            if (!AtomicBoundMissionDelivery.TryRequest(request, out var freight, out uint item) ||
                !_atomicMissionClaims.TryGetValue(item, out var claim) || claim.Route != route ||
                claim.Proof.Freight != freight || claim.Proof.Session != source.SessionId ||
                claim.Proof.Subscription != source.SubscriptionId) return null;
            return claim;
        }

        internal void HandleAtomicBoundMissionEnvelope(WorldClientSession session, WorldAdminEnvelopeMsg packet, long utcMs)
        {
            if (!AtomicMissionStageAvailable || session == null ||
                !TryGetStagedAtomicIntentRoute(session, session.PlayerId, out _) ||
                !session.SurveyedVanillaMissionScene || !session.SupportsReleasedMissionDelivery) return;

            if (T.TryReadBind(packet, out var nonce))
            {
                session.AtomicBoundMissionBindNonce = nonce;
                SendAtomicBoundMissionBinding(session);
                // Market is ordered: a freshly authenticated binding is
                // delivered before its one still-current physical offer.
                ReplayLatestAtomicMissionReady(session);
                return;
            }
            if (!T.TryReadRequest(packet, out var cookie, out var witness, out var request)) return;

            T.Binding binding;
            W.Frame reply;
            AtomicMissionClaim appliedClaim = null;
            AtomicBoundMissionDelivery.Terms appliedTerms = null;
            lock (Economy.TxSyncRoot)
            {
                if (!TryGetAtomicMissionBinding(session, out binding) || binding.Route != cookie ||
                    binding.Run != request.Run || !binding.Scope.SameActorWorld(request.K.Stream)) return;
                var identity = request.K.Stream;
                var key = new AtomicIntentKey(identity.World, identity.Epoch, identity.Lineage, identity.Actor,
                    request.K.Sequence, request.K.Id);
                var core = WalTx.AtomicIntents;
                // The cookie is only a comparison; writer authority is the
                // currently authenticated server route, never a packet field.
                Guid route = binding.Route;
                long now = CurrentLogicMs();
                AtomicIntentReply result;
                if (!binding.Scope.Equals(identity))
                    result = new AtomicIntentReply { Status = AtomicIntentStatus.WrongLineage };
                else if (request.Type == W.Tag.GetHead)
                {
                    result = core.GetHead(session.PlayerId, key, route);
                    if (result.Kind != 0 && result.Kind != AtomicBoundMissionDelivery.Kind)
                        result = new AtomicIntentReply { Status = AtomicIntentStatus.Refused };
                }
                else if (request.Type == W.Tag.Status)
                    result = MissionDomainReply(core.GetStatus(session.PlayerId, key, route, now));
                else if (request.Type == W.Tag.CancelOrGetResult)
                {
                    var before = core.GetCommandPreflight(session.PlayerId, key, route, now);
                    result = MissionDomainReply(before.Kind == 0 || before.Kind == AtomicBoundMissionDelivery.Kind
                        ? core.CancelOrGetResult(session.PlayerId, key, route, utcMs) : before);
                }
                else if (request.Kind != AtomicBoundMissionDelivery.Kind || request.Type == W.Tag.Preview)
                    result = new AtomicIntentReply { Status = AtomicIntentStatus.Refused };
                else if (request.Type == W.Tag.Prepare)
                {
                    var before = core.GetCommandPreflight(session.PlayerId, key, route, now);
                    byte[] body = request.CopyBody();
                    var claim = FindAtomicMissionClaim(session, route, body);
                    if (claim != null && claim.Witness == witness &&
                        ResolveAtomicBoundMissionWitness(session, claim.Proof, now, out _) != null)
                    {
                        result = PrepareAtomicBoundMission(session, key, body, claim.Proof, utcMs);
                        if (result.Status == AtomicIntentStatus.Quoted)
                            claim.OpenKey = key;
                    }
                    else if (before.Status == AtomicIntentStatus.Pending || before.Status == AtomicIntentStatus.PendingNoLiveTicket ||
                        before.Status == AtomicIntentStatus.NotOpenAtCut)
                        result = new AtomicIntentReply { Status = AtomicIntentStatus.Refused };
                    else result = MissionDomainReply(before);
                }
                else
                {
                    var before = core.GetCommandPreflight(session.PlayerId, key, route, now);
                    var claim = FindAtomicMissionClaim(session, route, before.Request);
                    if (claim?.OpenKey?.Equals(key) != true) claim = null;
                    ulong cut = Database.LastOperationId;
                    result = ConfirmAtomicBoundMission(session, key, request.Handle, request.CopyBody(), claim?.Proof, utcMs);
                    if (result.Status == AtomicIntentStatus.Applied && result.OperationId > cut)
                    {
                        appliedClaim = claim;
                        appliedTerms = AtomicBoundMissionDelivery.Terms.Read(before.Terms);
                        _atomicMissionClaims.Remove((uint)claim.Proof.Item);
                    }
                }
                if (!AtomicIntentWireAdapter.TryMap(binding.Run, route, session.CurrentAtomicIntentRoute(), binding.Scope,
                    request, result, out reply)) reply = null;
            }

            // No projections or transport callback inside the shared writer.
            if (appliedClaim != null) PublishAtomicBoundMission(session, appliedClaim.Proof, appliedTerms, utcMs);
            if (reply != null && TryGetAtomicMissionBinding(session, out var current) && current.Route == binding.Route)
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, T.PackReply(binding.Route, reply));
        }

        private void PublishAtomicBoundMission(WorldClientSession source, DeliveryRoute proof, AtomicBoundMissionDelivery.Terms terms, long now)
        {
            if (RequiresStorageRecovery || !Database.Crews.TryGetValue(proof.Crew, out var crew)) return;
            _liveMissionCargoItemIds.Remove((uint)proof.Item);
            PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = proof.Item });
            terms.Reward(out _, out _, out int rep);
            BroadcastPreparedMissionCommit(crew, crew.SavedMissions.ToArray(), now, 0, 0, terms.OriginRegion, rep,
                terms.Prior.DeliveredGoods + 1 == terms.Prior.GoodCount);
            foreach (Guid id in crew.MemberPlayerIds)
                if (_onlineSessionByPlayerId.TryGetValue(id, out uint sid) && _sessionsById.TryGetValue(sid, out var member) &&
                    member.Stage == PeerJoinStage.Playing)
                    SendPersonalWalletSnapshot(member);
            if (_sessionsById.TryGetValue(source.SessionId, out var actual) && ReferenceEquals(actual, source))
                SendPreparedMissionHistory(source);
        }
    }
}
