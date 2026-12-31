using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Ephemeral evidence, never a saved item property. A release must have
        // all three: holder's Drop, physical leader's matching free state and
        // that leader's native PortDude entry for the same object/revision.
        private sealed class MissionRelease
        {
            public DeliveryRoute Route;
            public Guid Player;
            public uint Leader, Request, Revision;
            public ReleasedMissionObserverReceipt EarlyObserver;
            public bool AwaitingTransition, Witnessed;
            // Only a staged, server-accepted own hand -> loose transition
            // can hold this optional proof. A native trigger creates none.
            public Guid OwnLeaderScope;
            public bool NeedsOrderedOwnDrop, OwnLeaderElectedAtomic, OwnLeaderProofRequired, OwnLeaderSharedAtDrop;
            public bool IsOwnLeaderDrop => OwnLeaderScope != Guid.Empty;
        }

        private const long MissionReleaseLifetimeMs = 5000L;
        private const int MaxMissionReleases = 4096;
        private readonly Dictionary<uint, MissionRelease> _missionReleases = new Dictionary<uint, MissionRelease>();
        private long _nextReleaseSweep;

        private void SweepMissionReleases(long now)
        {
            if (now < _nextReleaseSweep) return;
            _nextReleaseSweep = now + MissionReleaseLifetimeMs;
            var expired = new List<uint>();
            foreach (var pair in _missionReleases) if (pair.Value.Route.Expires <= now) expired.Add(pair.Key);
            foreach (var key in expired) RetireMissionRelease(key);
        }

        private void ObserveMissionRelease(WorldClientSession source, ActiveBubble bubble, ItemRecord item, ItemRequestMsg drop)
        {
            // Retain attribution even for an incompatible economy. Otherwise a
            // vanilla simulator could later consume the member's Drop as its own.
            if (source.NetId == bubble.LeaderNetId ||
                !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) ||
                (!(source.SupportsReleasedMissionDelivery && leader.SupportsReleasedMissionDelivery) &&
                    !(leader.SupportsCrewPreparedMissionDelivery && !VanillaMissionPeers(source, leader))) ||
                drop.RequestId == 0 || drop.Attached || item.AccessMode == ItemAccessMode.Public ||
                !Database.Players.TryGetValue(source.PlayerId, out var actor) ||
                !Database.Players.TryGetValue(leader.PlayerId, out var hostPlayer) ||
                !Database.Crews.TryGetValue(actor.CrewId, out var crew) || !Economy.CanUse(actor, item)) return;
            foreach (var mission in crew.SavedMissions)
            {
                if (mission.MissionIndex != item.MissionIndex || mission.GoodPrefabIndex != item.PrefabIndex ||
                    mission.ModFlags != 0 || mission.PostalKind != 0 || mission.DeliveredGoods >= mission.GoodCount) continue;
                long now = CurrentLogicMs();
                SweepMissionReleases(now);
                if (_missionReleases.TryGetValue(item.ItemId, out var previous))
                {
                    if (previous.Request == drop.RequestId && previous.Player == actor.PlayerId &&
                        previous.Route.Session == source.SessionId && previous.Route.Subscription == source.SubscriptionId &&
                        previous.Leader == leader.NetId && previous.Route.LeaderSubscription == leader.SubscriptionId &&
                        previous.Route.Bubble == bubble.BubbleId && previous.Route.Epoch == bubble.BubbleEpoch &&
                        previous.Route.Lifecycle == item.LifecycleRevision) return; // retransmitted Drop, not a new proof
                    RetireMissionRelease(item.ItemId);
                }
                if (_missionReleases.Count >= MaxMissionReleases) return;
                SendMissionCargoIdentity(leader, bubble, item);
                _missionReleases[item.ItemId] = new MissionRelease
                {
                    Leader = leader.NetId, Request = drop.RequestId, Player = actor.PlayerId,
                    Route = new DeliveryRoute
                    {
                        Session = source.SessionId, Subscription = source.SubscriptionId, Crew = actor.CrewId,
                        Freight = Economy.FreightId(crew.CrewId, mission.MissionIndex),
                        LeaderSubscription = leader.SubscriptionId, Bubble = bubble.BubbleId, Epoch = bubble.BubbleEpoch,
                        Item = drop.InstanceId, BoundJournal = mission, Lifecycle = item.LifecycleRevision,
                        ForeignCrew = hostPlayer.CrewId != actor.CrewId && !Config.IsSingleCrewMode, Expires = now + MissionReleaseLifetimeMs,
                    },
                };
                return;
            }
        }

        // A PortDude UI may be waiting before the hand -> loose ACK exists.
        // Its request belongs to this Drop, not to the dictionary's next value.
        private void RetireMissionRelease(uint id, string reason = "Cargo changed before delivery. The earlier drop was not handed in.")
        {
            if (!_missionReleases.TryGetValue(id, out var release)) return;
            _missionReleases.Remove(id);
            if (!release.AwaitingTransition) return; // a later pose wait owns its own receipt
            release.AwaitingTransition = false;
            var observer = release.EarlyObserver;
            release.EarlyObserver = null;
            bool routed = TryResolveMissionDeliveryRoute(release.Route, out var source, out _, out _, out _, out _);
            SendObservedMissionResult(routed ? source : null, 0, observer, false, reason);
        }

        private static bool LooseMissionCargo(ItemRecord item) =>
            (item.Placement == ItemPlacementKind.WorldShore || item.Placement == ItemPlacementKind.VesselDeck) &&
            item.HolderPlayerId == Guid.Empty && item.ParentItemId == 0 && !item.Nailed && string.IsNullOrEmpty(item.SceneKey);

        private void ConfirmMissionRelease(ActiveBubble bubble, WorldClientSession leader, ItemRecord item,
            ItemStateMsg state, Guid previousHand)
        {
            if (!_missionReleases.TryGetValue(item.ItemId, out var release) || release.IsOwnLeaderDrop) return;
            var route = release.Route;
            if (release.Revision != 0)
            {
                if (release.Revision != item.ItemRevision || !LooseMissionCargo(item) || state.Attached ||
                    route.Expires <= CurrentLogicMs()) RetireMissionRelease(item.ItemId);
                return;
            }
            // Pickup may be on its way when the request arrives. Only a
            // subsequent accepted hand -> loose transition can confirm it.
            if (previousHand == Guid.Empty || !LooseMissionCargo(item)) return;
            // A newer unreliable motion sample can beat the reliable Drop ACK
            // on the wire. It carries the same acknowledgment and revision; use
            // the first accepted transition, never rewind the newer pose. The
            // independent native trigger witness must still arrive reliably.
            if (state.Attached || state.Revision == 0 ||
                state.RequestId != release.Request || route.Expires <= CurrentLogicMs() ||
                !TryResolveMissionDeliveryRoute(route, out var source, out var current, out _, out _, out var area) ||
                current != leader || area != bubble || current.NetId != release.Leader ||
                source.NetId != state.Requester || source.PlayerId != previousHand || source.PlayerId != release.Player)
            {
                RetireMissionRelease(item.ItemId);
                return;
            }
            release.Revision = state.Revision;
        }

        private void FenceLegacyReleasedMissions(CrewRecord crew, MissionEntry[] next)
        {
            // Remember a removal or edit even if a later accept writes identical
            // values back into this legacy slot. Only fresh physical evidence
            // can rearm a delivery against the new journal.
            foreach (var release in _missionReleases.Values) Fence(release.Route);
            foreach (var route in _deliveries.Values) Fence(route);

            void Fence(DeliveryRoute route)
            {
                if (route.Freight != Guid.Empty || route.LegacyJournalChanged ||
                    route.Crew != crew.CrewId || !route.BoundJournal.HasValue) return;
                var entry = route.BoundJournal.Value;
                if (!crew.SavedMissions.Contains(entry) || Array.IndexOf(next, entry) < 0)
                    route.LegacyJournalChanged = true;
            }
        }

        // A leader observing its own PortDude can be witnessing a member's
        // Drop. Once a current Drop is identified, never retry it as the leader.
        private bool OnReleasedCargoWitness(WorldClientSession leader, ActiveBubble bubble, MissionDeliverMsg witness,
            bool explicitWitness = true, AtomicLeaderMissionProofWire.Stamp ownProof = default)
        {
            uint id = (uint)witness.InstanceId;
            if (leader.NetId != bubble.LeaderNetId || witness.PostalDropOff || witness.StagedCargo ||
                !_missionReleases.TryGetValue(id, out var release) || release.Leader != leader.NetId ||
                release.Route.Bubble != bubble.BubbleId || release.Route.Epoch != bubble.BubbleEpoch ||
                release.Route.Expires <= CurrentLogicMs()) return false;
            var route = release.Route;
            if (release.IsOwnLeaderDrop && (explicitWitness || witness.RequestId == 0 ||
                    release.OwnLeaderProofRequired != ownProof.Valid ||
                    ownProof.Valid && (ownProof.Route != release.OwnLeaderScope || ownProof.Revision != release.Revision)) ||
                !release.IsOwnLeaderDrop && ownProof.Valid ||
                explicitWitness && (witness.PrepareOnly || witness.RequestId != release.Request) ||
                !explicitWitness && (route.ForeignCrew || !witness.PrepareOnly)) return false;
            ReleasedMissionObserverReceipt observer = null;
            if (!explicitWitness && witness.RequestId != 0 &&
                !TryBeginReleasedMissionObserverReceipt(leader, witness.RequestId, out observer)) return true;

            if (release.Witnessed || release.AwaitingTransition)
            {
                SendReleasedMissionObserverResult(observer, false, "An earlier delivery request already covers this drop.");
                return true; // one check per Drop; a distinct UI request still gets a terminal result
            }
            if (!TryResolveMissionDeliveryRoute(route, out var source, out var current, out var actor, out var crew, out var area) ||
                current != leader || area != bubble || !MatchesOwnLeaderReleaseScope(release, source) ||
                !MatchesReleasedCargoWitness(release, source, actor, witness, explicitWitness, out var item))
            {
                SendReleasedMissionObserverResult(observer, false, ReleaseNotConfirmed);
                return true;
            }

            if (release.Revision != 0 && !release.NeedsOrderedOwnDrop)
                FinishReleasedCargoWitness(release, source, actor, crew, bubble, item, witness, explicitWitness, observer, false);
            else if (Scheduler == null)
                SendObservedMissionResult(source, 0, observer, false, ReleaseNotConfirmed);
            else
            {
                // A reliable PortDude observation may even beat the first
                // accepted hand->loose transition. Retain one bounded retry for
                // this exact Drop. Do not mutate/consume an item inside ItemState dispatch.
                release.EarlyObserver = observer;
                release.AwaitingTransition = true;
                Scheduler.RunAfter(650L, () => CheckEarlyReleasedCargoWitness(release, witness, explicitWitness));
            }
            return true;
        }

        private const string ReleaseNotConfirmed = "Release not confirmed. Move the cargo out and try again.";
        private const string ReleaseInterrupted = "Delivery interrupted. Move the cargo out and try again.";

        private bool MatchesReleasedCargoWitness(MissionRelease release, WorldClientSession source, PlayerRecord actor,
            MissionDeliverMsg witness, bool explicitWitness, out ItemRecord item)
        {
            item = null;
            var route = release.Route;
            return actor.PlayerId == release.Player && (!explicitWitness || source.NetId == witness.ReleaseActor) &&
                Database.Items.TryGetValue((uint)witness.InstanceId, out item) && item.LifecycleRevision == route.Lifecycle &&
                route.BoundJournal.HasValue && item.MissionIndex == route.BoundJournal.Value.MissionIndex &&
                item.AccessMode != ItemAccessMode.Public &&
                Economy.CanDeliverCargo(actor, item, witness.PrefabIndex, witness.PortIndex);
        }

        private void CheckEarlyReleasedCargoWitness(MissionRelease release, MissionDeliverMsg witness, bool explicitWitness)
        {
            if (!release.AwaitingTransition) return; // already retired, including a superseding Drop
            release.AwaitingTransition = false;
            var observer = release.EarlyObserver;
            release.EarlyObserver = null;
            var route = release.Route;
            if (!TryResolveMissionDeliveryRoute(route, out var source, out var leader, out var actor, out var crew, out var bubble) ||
                leader.NetId != release.Leader || !MatchesOwnLeaderReleaseScope(release, source))
            {
                // No live settlement route. Only the original UI subscription can receive a negative result.
                SendReleasedMissionObserverResult(observer, false, ReleaseInterrupted);
                return;
            }
            if (!_missionReleases.TryGetValue((uint)witness.InstanceId, out var live) || live != release ||
                release.Revision == 0 || release.NeedsOrderedOwnDrop || route.Expires <= CurrentLogicMs() ||
                !MatchesReleasedCargoWitness(release, source, actor, witness, explicitWitness, out var item))
            {
                SendObservedMissionResult(source, 0, observer, false, ReleaseNotConfirmed);
                return;
            }
            FinishReleasedCargoWitness(release, source, actor, crew, bubble, item, witness, explicitWitness, observer, true);
        }

        private void FinishReleasedCargoWitness(MissionRelease release, WorldClientSession source, PlayerRecord actor,
            CrewRecord crew, ActiveBubble bubble, ItemRecord item, MissionDeliverMsg witness, bool explicitWitness,
            ReleasedMissionObserverReceipt observer, bool deferred)
        {
            if (release.Witnessed || release.NeedsOrderedOwnDrop || (explicitWitness && release.Revision != witness.ReleaseRevision) ||
                !LooseMissionCargo(item) || item.ItemRevision != release.Revision)
            {
                SendObservedMissionResult(deferred ? source : null, 0, observer, false, ReleaseNotConfirmed);
                return;
            }

            // Keep the proof through the position wait, so a pickup, new Drop,
            // crew change or topology change cannot consume this old observation.
            release.Witnessed = true;
            var route = release.Route;
            if (!TryMatchDeliveryMission(crew, route, out _))
            {
                SendObservedMissionResult(source, 0, observer, false,
                    "Cargo mission changed. Move the cargo out and try again.");
                return;
            }
            // The common preparation gate must see the actual submitter and their
            // mod/port policy, not the physical simulator twice. The ReleaseActor
            // sequence is never a request in the delivery/receipt namespace.
            ForwardMissionDelivery(source, actor, bubble, new MissionDeliverMsg { InstanceId = witness.InstanceId,
                PrefabIndex = witness.PrefabIndex, PortIndex = witness.PortIndex }, route.ForRelease(release, observer));
        }

        private bool IsCurrentMissionRelease(DeliveryRoute route, ItemRecord item) =>
            _missionReleases.TryGetValue(item.ItemId, out var release) && release == route.Release &&
            !release.NeedsOrderedOwnDrop && release.Route.Expires > CurrentLogicMs() && item.ItemRevision == release.Revision &&
            item.LifecycleRevision == route.Lifecycle && LooseMissionCargo(item) && item.AccessMode != ItemAccessMode.Public;

        private bool StillReleasedForSettlement(WorldClientSession source, PlayerRecord actor, ItemRecord item, DeliveryRoute route)
        {
            return IsCurrentMissionRelease(route, item) && MatchesOwnLeaderReleaseScope(route.Release, source) &&
                source.PendingTeleportVesselId == Guid.Empty && IsReasonablePos(source.Routing.RealPos) &&
                TryMissionCargoWorldPos(item, out var pos) && (source.Routing.RealPos - pos).sqrMagnitude <= 32f * 32f &&
                route.BoundJournal.HasValue && item.MissionIndex == route.BoundJournal.Value.MissionIndex &&
                Economy.CanDeliverCargo(actor, item, route.BoundJournal.Value.GoodPrefabIndex,
                    route.BoundJournal.Value.DestinationPort);
        }
    }
}
