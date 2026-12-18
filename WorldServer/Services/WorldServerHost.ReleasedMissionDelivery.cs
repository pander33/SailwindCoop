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
        }

        private readonly Dictionary<uint, MissionRelease> _missionReleases = new Dictionary<uint, MissionRelease>();
        private long _nextReleaseSweep;

        private void ObserveMissionRelease(WorldClientSession source, ActiveBubble bubble, ItemRecord item, ItemRequestMsg drop)
        {
            if (!source.SupportsReleasedMissionDelivery || source.NetId == bubble.LeaderNetId ||
                !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) || !leader.SupportsReleasedMissionDelivery ||
                drop.RequestId == 0 || drop.Attached || item.AccessMode == ItemAccessMode.Public ||
                !Database.Players.TryGetValue(source.PlayerId, out var actor) ||
                !Database.Players.TryGetValue(leader.PlayerId, out var hostPlayer) ||
                !Database.Crews.TryGetValue(actor.CrewId, out var crew) || !Economy.CanUse(actor, item)) return;
            foreach (var mission in crew.SavedMissions)
            {
                if (mission.MissionIndex != item.MissionIndex || mission.GoodPrefabIndex != item.PrefabIndex ||
                    mission.ModFlags != 0 || mission.PostalKind != 0 || mission.DeliveredGoods >= mission.GoodCount) continue;
                long now = CurrentLogicMs();
                if (now >= _nextReleaseSweep)
                {
                    _nextReleaseSweep = now + 5000L;
                    var expired = new List<uint>();
                    foreach (var pair in _missionReleases) if (pair.Value.Route.Expires <= now) expired.Add(pair.Key);
                    foreach (var key in expired) _missionReleases.Remove(key);
                }
                if (_missionReleases.Count >= 4096) return;
                _missionReleases[item.ItemId] = new MissionRelease
                {
                    Leader = leader.NetId, Request = drop.RequestId, Player = actor.PlayerId,
                    Route = new DeliveryRoute
                    {
                        Session = source.SessionId, Subscription = source.SubscriptionId, Crew = actor.CrewId,
                        Freight = Economy.FreightId(crew.CrewId, mission.MissionIndex),
                        LeaderSubscription = leader.SubscriptionId, Bubble = bubble.BubbleId, Epoch = bubble.BubbleEpoch,
                        Item = drop.InstanceId, BoundJournal = mission, Lifecycle = item.LifecycleRevision,
                        ForeignCrew = hostPlayer.CrewId != actor.CrewId && !Config.IsSingleCrewMode, Expires = now + 5000L,
                    },
                };
                return;
            }
        }

        private static bool LooseMissionCargo(ItemRecord item) =>
            (item.Placement == ItemPlacementKind.WorldShore || item.Placement == ItemPlacementKind.VesselDeck) &&
            item.HolderPlayerId == Guid.Empty && item.ParentItemId == 0 && !item.Nailed && string.IsNullOrEmpty(item.SceneKey);

        private void ConfirmMissionRelease(ActiveBubble bubble, WorldClientSession leader, ItemRecord item,
            ItemStateMsg state, Guid previousHand)
        {
            if (!_missionReleases.TryGetValue(item.ItemId, out var release)) return;
            var route = release.Route;
            if (release.Revision != 0)
            {
                if (release.Revision != item.ItemRevision || !LooseMissionCargo(item) || state.Attached ||
                    route.Expires <= CurrentLogicMs()) _missionReleases.Remove(item.ItemId);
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
                _missionReleases.Remove(item.ItemId);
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

        private bool TryResolveReleasedCargo(WorldClientSession leader, ActiveBubble bubble, MissionDeliverMsg witness,
            bool explicitWitness, out WorldClientSession source, out PlayerRecord actor, out CrewRecord crew, out MissionRelease release)
        {
            source = null;
            actor = null;
            crew = null;
            release = null;
            uint id = (uint)witness.InstanceId;
            if (!leader.SupportsReleasedMissionDelivery || leader.NetId != bubble.LeaderNetId ||
                witness.PostalDropOff || witness.StagedCargo ||
                !_missionReleases.TryGetValue(id, out release) || release.Leader != leader.NetId || release.Revision == 0)
                return false;
            if (explicitWitness && (witness.PrepareOnly || release.Request != witness.RequestId ||
                release.Revision != witness.ReleaseRevision)) return false;

            var route = release.Route;
            // Implicit witnesses come only from the leader's own prepared
            // PortDude callback, which cannot report another crew's journal.
            if ((!explicitWitness && route.ForeignCrew) || route.Expires <= CurrentLogicMs() ||
                !TryResolveMissionDeliveryRoute(route, out source, out var current, out actor, out crew, out var area) ||
                (explicitWitness && source.NetId != witness.ReleaseActor) ||
                actor.PlayerId != release.Player || current != leader || area != bubble ||
                !source.SupportsReleasedMissionDelivery || !Database.Items.TryGetValue(id, out var item) ||
                !LooseMissionCargo(item) || item.LifecycleRevision != route.Lifecycle || item.ItemRevision != release.Revision ||
                !route.BoundJournal.HasValue || item.MissionIndex != route.BoundJournal.Value.MissionIndex ||
                item.AccessMode == ItemAccessMode.Public ||
                !Economy.CanDeliverCargo(actor, item, witness.PrefabIndex, witness.PortIndex) ||
                !TryMissionCargoWorldPos(item, out var pos) || source.PendingTeleportVesselId != Guid.Empty ||
                !IsReasonablePos(source.Routing.RealPos) || (source.Routing.RealPos - pos).sqrMagnitude > 32f * 32f ||
                (witness.PortIndex == 0 && !Ports.HasPortOverride(0) &&
                    source.SurveyedVanillaMissionScene && leader.SurveyedVanillaMissionScene && !NearGoldRockHandIn(pos)))
                return false;
            return true;
        }

        private void OnReleasedCargoWitness(WorldClientSession leader, ActiveBubble bubble, MissionDeliverMsg witness)
        {
            if (!TryResolveReleasedCargo(leader, bubble, witness, explicitWitness: true, out var source,
                out var actor, out var crew, out var release)) return;
            _missionReleases.Remove((uint)witness.InstanceId);
            if (!TryMatchDeliveryMission(crew, release.Route, out _))
            {
                SendMissionDeliveryResult(source, 0, false, "Cargo mission changed. Move the cargo out and try again.");
                return;
            }

            // Rebuild the settlement from the current journal. Do not leak a Drop
            // sequence into the postal/hand-in request namespace.
            ForwardMissionDelivery(source, actor, bubble, new MissionDeliverMsg { InstanceId = witness.InstanceId,
                PrefabIndex = witness.PrefabIndex, PortIndex = witness.PortIndex }, witnessedRelease: true);
        }
    }
}
