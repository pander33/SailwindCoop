using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // One current accepted native hand per scoped leader. Never recovered
    // from an item row: a successor/reconnected scope must witness its own hand.
    internal readonly struct StagedLeaderFreightHand
    {
        internal readonly uint Item;
        private readonly uint _lifecycle, _revision;
        private readonly Guid _scope;
        internal readonly bool Wrapped;

        internal StagedLeaderFreightHand(ItemRecord cargo, Guid scope, bool wrapped)
        { Item = cargo.ItemId; _lifecycle = cargo.LifecycleRevision; _revision = cargo.ItemRevision; _scope = scope; Wrapped = wrapped; }

        internal bool Matches(ItemRecord cargo, uint heldRevision, Guid scope) =>
            _scope == scope && scope != Guid.Empty && Item == cargo.ItemId &&
            _lifecycle == cargo.LifecycleRevision && _revision == heldRevision && heldRevision != 0;
    }

    public sealed partial class WorldServerHost
    {
        private bool MatchesOwnLeaderReleaseScope(MissionRelease release, WorldClientSession source) =>
            !release.IsOwnLeaderDrop ||
            TryGetStagedAtomicIntentRoute(source, release.Player, out var scope) && scope == release.OwnLeaderScope;

        private static bool IsOwnShoreDropSample(ItemRecord cargo, ItemStateMsg state) =>
            state.Sold && state.Frame == CoordFrame.World && state.HolderNetId == 0 && !state.Attached &&
            state.InventorySlot < 0 && state.CrateId == 0 && state.CargoPort < 0 && state.Revision != 0 &&
            state.Revision == cargo.ItemRevision && cargo.Placement == ItemPlacementKind.WorldShore &&
            LooseMissionCargo(cargo);

        // Only the accepted native transition can make a candidate. If motion
        // overtook the reliable free state, the latter certifies the exact
        // revision/scope but cannot change the accepted position or ownership.
        private bool ConfirmStagedOwnLeaderDrop(WorldClientSession leader, ActiveBubble bubble, ItemRecord cargo,
            ItemStateMsg state, AtomicLeaderMissionProofWire.Stamp proof)
        {
            if (!AtomicMissionStageConfigured || !_missionReleases.TryGetValue(cargo.ItemId, out var release) ||
                !release.IsOwnLeaderDrop || release.Revision != state.Revision ||
                !IsOwnShoreDropSample(cargo, state) || !IsLiveOwnLeaderDrop(leader, bubble, cargo, release) ||
                release.OwnLeaderProofRequired != proof.Valid ||
                proof.Valid && (proof.Step != AtomicLeaderMissionProofWire.Phase.Loose ||
                    proof.Route != release.OwnLeaderScope || proof.Revision != release.Revision)) return false;
            release.NeedsOrderedOwnDrop = false;
            return true;
        }

        private bool IsLiveOwnLeaderDrop(WorldClientSession leader, ActiveBubble bubble, ItemRecord cargo, MissionRelease release)
        {
            var route = release.Route;
            return route.Expires > CurrentLogicMs() && release.Leader == leader.NetId && leader.NetId == bubble.LeaderNetId &&
                route.Bubble == bubble.BubbleId && route.Epoch == bubble.BubbleEpoch && route.Session == leader.SessionId &&
                route.Subscription == leader.SubscriptionId && route.LeaderSubscription == leader.SubscriptionId &&
                route.Lifecycle == cargo.LifecycleRevision && release.Revision == cargo.ItemRevision &&
                cargo.Placement == ItemPlacementKind.WorldShore && LooseMissionCargo(cargo) &&
                MatchesOwnLeaderReleaseScope(release, leader);
        }

        private void ObserveStagedOwnLeaderDrop(WorldClientSession leader, ActiveBubble bubble, ItemRecord cargo,
            ItemStateMsg state, Guid previousHand, uint previousRevision, bool ordered, AtomicLeaderMissionProofWire.Stamp proof)
        {
            if (_missionReleases.TryGetValue(cargo.ItemId, out var existing) && existing.IsOwnLeaderDrop)
            {
                if (IsLiveOwnLeaderDrop(leader, bubble, cargo, existing) && IsOwnShoreDropSample(cargo, state))
                {
                    if (ordered) ConfirmStagedOwnLeaderDrop(leader, bubble, cargo, state, proof);
                    return;
                }
                RetireMissionRelease(cargo.ItemId);
            }

            var held = leader.StagedLeaderFreightHand;
            bool ownHand = cargo.Placement == ItemPlacementKind.PlayerHand && cargo.HolderPlayerId == leader.PlayerId &&
                state.HolderNetId == leader.NetId;
            if (held.Item == cargo.ItemId || ownHand) leader.StagedLeaderFreightHand = default;
            if (cargo.MissionIndex < 0 || !AtomicMissionStageAvailable ||
                leader.NetId != bubble.LeaderNetId || !leader.SurveyedVanillaMissionScene ||
                !leader.SupportsReleasedMissionDelivery || !VanillaMissionPeers(leader, leader) ||
                !TryGetStagedAtomicIntentRoute(leader, leader.PlayerId, out var scope)) return;
            bool canObserveOrdinary = leader.AtomicBoundMissionBindNonce == Guid.Empty && !leader.StagedFreightScopeWasRevoked;
            bool wrapped = proof.Valid && proof.Route == scope && proof.Revision == state.Revision;
            if (ownHand)
            {
                if (state.Sold && !state.Attached && state.Revision != 0 && state.Revision == cargo.ItemRevision &&
                    state.InventorySlot < 0 && state.CrateId == 0 && state.CargoPort < 0)
                {
                    if (wrapped && proof.Step == AtomicLeaderMissionProofWire.Phase.Hand ||
                        !proof.Valid && canObserveOrdinary)
                        leader.StagedLeaderFreightHand = new StagedLeaderFreightHand(cargo, scope, wrapped);
                    else if (!proof.Valid && held.Wrapped && held.Matches(cargo, state.Revision, scope))
                        leader.StagedLeaderFreightHand = held; // same-semantic passive motion does not re-elect it
                }
                return;
            }

            // This is the just-applied hand -> loose edge, not any free pose or
            // PortDude entry. An ordinary raw edge is permitted only on its
            // original unbound route. A wrapped hand can see passive free motion
            // first, but the explicit matching scoped free frame is mandatory.
            bool orderedFree = ordered && (!held.Wrapped || wrapped && proof.Step == AtomicLeaderMissionProofWire.Phase.Loose);
            if (previousHand != leader.PlayerId || state.Revision <= previousRevision ||
                !held.Matches(cargo, previousRevision, scope) ||
                !held.Wrapped && (!canObserveOrdinary || proof.Valid) ||
                !IsOwnShoreDropSample(cargo, state) || !IsReasonablePos(leader.Routing.RealPos) ||
                (cargo.LocalPos - leader.Routing.RealPos).sqrMagnitude > 32f * 32f ||
                Ports.HasPortOverride(AtomicBoundMissionDelivery.DestinationPort) ||
                !Database.Players.TryGetValue(leader.PlayerId, out var actor) ||
                !Database.Crews.TryGetValue(actor.CrewId, out var crew) ||
                !Economy.CanDeliverCargo(actor, cargo, state.PrefabIndex, AtomicBoundMissionDelivery.DestinationPort)) return;

            foreach (var mission in crew.SavedMissions)
            {
                if (mission.MissionIndex != cargo.MissionIndex || !AtomicBoundMissionDelivery.ValidMission(mission)) continue;
                Guid freight = Economy.FreightId(crew.CrewId, mission.MissionIndex);
                if (freight == Guid.Empty) return; // the tested domain is exact bound vanilla freight only
                long now = CurrentLogicMs();
                SweepMissionReleases(now);
                // A new accepted own hand supersedes any previous follower
                // observation of this same physical crate, not a mere entry.
                RetireMissionRelease(cargo.ItemId);
                if (_missionReleases.Count >= MaxMissionReleases) return;
                if (Economy.ResolveActiveWallet(actor, out var shared) == null) return;
                bool sharedAtDrop = shared?.CrewId == crew.CrewId;
                _missionReleases.Add(cargo.ItemId, new MissionRelease
                {
                    Leader = leader.NetId, Player = actor.PlayerId, Revision = state.Revision,
                    OwnLeaderScope = scope, NeedsOrderedOwnDrop = !orderedFree, OwnLeaderProofRequired = held.Wrapped,
                    OwnLeaderSharedAtDrop = sharedAtDrop, OwnLeaderElectedAtomic = held.Wrapped && sharedAtDrop,
                    Route = new DeliveryRoute
                    {
                        Session = leader.SessionId, LeaderSubscription = leader.SubscriptionId, Subscription = leader.SubscriptionId,
                        Bubble = bubble.BubbleId, Epoch = bubble.BubbleEpoch, Item = state.InstanceId,
                        Crew = crew.CrewId, Freight = freight, BoundJournal = mission, Lifecycle = cargo.LifecycleRevision,
                        Expires = now + MissionReleaseLifetimeMs,
                    },
                });
                return;
            }
        }
    }
}
