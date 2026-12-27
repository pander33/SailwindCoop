using System;

using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class MissionSync
    {
        private NativeFreightIssuance<Mission, GameObject> _nativeFreight = new NativeFreightIssuance<Mission, GameObject>();
        private Guid[] _freightIds = new Guid[Slots];
        private Guid _freightProjectionCrew;
        private readonly Guid[] _cancelPending = new Guid[Slots];
        private static bool BoundFreightAvailable => CrewPreparedDeliveryAvailable &&
            Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsBoundMissionCargo == true;

        private bool FreightProjectionPending
        {
            get
            {
                var ded = Runtime.CoopBehaviour.Instance?.Dedicated;
                if (!SessionGateway.IsDedicatedPlaying || ded == null ||
                    !ded.HasMissionPortPolicy && !ded.SupportsBoundMissionCargo) return false;
                var crew = ded.LatestCrewRoster?.CrewId ?? Guid.Empty;
                return crew == Guid.Empty || crew != _journalCrew || crew != _freightProjectionCrew;
            }
        }

        private bool CanPrepareFreightRoute(Mission mission) =>
            mission?.originPort != null && mission.destinationPort != null && !WorldContentCompat.HasBetterPorts &&
            !PostalExpansionCompat.IsSpecialMail(mission) &&
            Runtime.CoopBehaviour.Instance?.Dedicated?.CanPrepareMissionPorts(
                mission.originPort.portIndex, mission.destinationPort.portIndex) == true;

        private bool IsBoundFreightSlot(int slot) => slot >= 0 && slot < Slots && _freightIds[slot] != Guid.Empty;

        private readonly MissionCargoProjection _cargoProjection = new MissionCargoProjection();

        internal int ResolveDedicatedMissionSlot(int instanceId, int? advertisedSlot, int prefab, ref LegacyMissionAdvertisement hint)
        {
            var ded = Runtime.CoopBehaviour.Instance?.Dedicated;
            Guid crew = ded?.LatestCrewRoster?.CrewId ?? Guid.Empty;
            bool ready = crew != Guid.Empty && crew == _journalCrew;
            bool known = ItemOwnership.TryMissionAttribution(instanceId, out int slot, out bool local);
            if (known || crew == Guid.Empty || ded.SupportsCanonicalMissionAcceptV1 ||
                _cargoProjection.HasExactItems || !IsDedicatedSameCrewAsLeader())
            {
                hint = null; // known ordinary/fenced/foreign is evidence too
                if (ready && ded.SupportsCanonicalMissionAcceptV1 && known && slot >= 0 && slot < Slots &&
                    _freightIds[slot] != Guid.Empty && !_cargoProjection.HasExactItems) return -1;
                return ready ? _cargoProjection.ResolveSlot(instanceId, -1, known, slot, local, false, _freightIds) : -1;
            }

            // Only a legacy spawn's explicit network slot is retained, never the serialized 0 from a prefab.
            if (advertisedSlot.HasValue)
            {
                if (advertisedSlot < 0 || advertisedSlot >= Slots) hint = null;
                else if (hint == null || hint.Crew != crew || hint.Slot != advertisedSlot || hint.Prefab != prefab)
                    hint = new LegacyMissionAdvertisement(crew, advertisedSlot.Value, prefab);
            }
            if (hint == null) return -1;
            int resolved = hint.Resolve(crew, prefab, ready, _serverBase, _freightIds, out bool expired);
            if (expired) hint = null;
            return resolved;
        }

        // Only the salt subtype needs an augmented UI label. Never change its
        // Good, save, scene, or journal to display information about a mission.
        internal bool TryGetSaltMission(ShipItemSalt item, out Mission mission)
        {
            mission = null;
            var ded = Runtime.CoopBehaviour.Instance?.Dedicated;
            Guid crew = ded?.LatestCrewRoster?.CrewId ?? Guid.Empty;
            if (!SessionGateway.IsDedicatedPlaying || ded == null || item == null || !item.sold ||
                crew == Guid.Empty || crew != _journalCrew || ded.SessionId != _journalSession ||
                ded.WorldEpoch != _journalWorldEpoch || FreightProjectionPending ||
                ItemSync.Instance == null || !ItemSync.Instance.TrySharedIdentity(item, out int id, out int prefab) ||
                ded.ItemLedger.IsTombstoned((uint)id)) return false;

            var good = item.GetComponent<Good>();
            var save = item.GetComponent<SaveablePrefab>();
            if (good == null || save == null || save.instanceId != id || save.prefabIndex != prefab) return false;
            int nativeSlot = good.GetMissionIndex();
            bool known = ItemOwnership.TryMissionAttribution(id, out int savedSlot, out bool local);
            bool publicCargo = ItemOwnership.IsExplicitPublicMissionCargo(id);
            if (!_cargoProjection.CanPresentMission(id, prefab, nativeSlot, known, savedSlot, local, publicCargo,
                ded.SupportsCanonicalMissionAcceptV1, _freightIds, _serverBase, out MissionEntry accepted)) return false;

            var missions = PlayerMissions.missions;
            var candidate = missions != null && nativeSlot < missions.Length ? missions[nativeSlot] : null;
            var expected = candidate?.goodPrefab != null ? candidate.goodPrefab.GetComponent<SaveablePrefab>() : null;
            if (candidate == null || expected == null || expected.prefabIndex != prefab ||
                candidate.missionIndex != nativeSlot || candidate.originPort == null || candidate.destinationPort == null ||
                candidate.originPort.portIndex != accepted.OriginPort || candidate.destinationPort.portIndex != accepted.DestinationPort ||
                candidate.dueDay != accepted.DueDay || candidate.goodCount != accepted.GoodCount ||
                candidate.GetDeliveredCount() != accepted.DeliveredGoods)
                return false;

            mission = candidate;
            return true;
        }

        private bool TryClassifyFreightGood(Good good, out bool bound)
        {
            bound = false;
            if (good == null) return true;
            int nativeSlot = good.GetMissionIndex();
            if (!IsBoundFreightSlot(nativeSlot)) return true;
            var native = _nativeFreight.FindGood(good.gameObject, _journalCrew);
            if (native != null && native.Issue.Id == _freightIds[nativeSlot])
            {
                bound = true;
                return true;
            }

            // Crew journal slots are not global item identities. A known
            // foreign crate is ordinary for this journal even if its slot
            // number is reused; missing metadata must wait, not guess.
            var items = ItemSync.Instance;
            var shipItem = good.GetComponent<ShipItem>();
            if (items == null || shipItem == null ||
                !items.TrySharedIdentity(shipItem, out int itemId, out _)) return false;
            if (!ItemOwnership.TryMissionSlot(itemId, out int slot, out bool local)) return false;
            if (!local) return true;
            if (slot != nativeSlot || !_cargoProjection.Permits(slot, itemId, _freightIds[slot])) return false;
            bound = true;
            return true;
        }

        internal bool IsStagedGoldRockFreightPickup(ShipItem item, int itemId, int prefab)
        {
            if (!BoundFreightAvailable || FreightProjectionPending || item == null || !item.CompareTag("Good") ||
                !_cargoProjection.HasExactItems || PostalExpansionCompat.IsLetter(item.GetComponent<SaveablePrefab>())) return false;
            var good = item.GetComponent<Good>();
            var mission = good?.GetAssignedMission();
            if (!CanPrepareFreightRoute(mission) || mission.destinationPort.portIndex != AtomicBoundMissionPresentation.DestinationPort ||
                !ItemOwnership.TryMissionSlot(itemId, out int slot, out bool ownCrew) || !ownCrew ||
                slot != good.GetMissionIndex() || !IsBoundFreightSlot(slot) ||
                !_cargoProjection.Permits(slot, itemId, _freightIds[slot])) return false;
            return Array.Exists(_serverBase, m => m.MissionIndex == slot && m.GoodPrefabIndex == prefab &&
                m.DestinationPort == AtomicBoundMissionPresentation.DestinationPort && m.ModFlags == 0 && m.PostalKind == 0);
        }

        internal bool BlocksNativeFreightDelivery(Good good)
        {
            if (!SessionGateway.IsDedicatedPlaying || good == null || PostalExpansionCompat.IsLetter(good.GetComponent<SaveablePrefab>()))
                return false;
            bool known = TryClassifyFreightGood(good, out bool bound);
            if (known && !bound && (good.GetAssignedMission() == null || !FreightProjectionPending)) return false;
            ShowHandInSyncHint(bound ? "This cargo must be delivered through the server." :
                "Wait for your mission journal to sync.");
            return true;
        }

        internal bool BlocksNativeFreightReward(Mission mission) =>
            SessionGateway.IsDedicatedPlaying && mission != null &&
            (FreightProjectionPending || IsBoundFreightSlot(mission.missionIndex)) &&
            !PostalExpansionCompat.IsLetterMission(mission);

        private void ClearFreight()
        {
            _nativeFreight = new NativeFreightIssuance<Mission, GameObject>();
            _freightIds = new Guid[Slots];
            _cargoProjection.Clear();
            _freightProjectionCrew = Guid.Empty;
            Array.Clear(_cancelPending, 0, Slots);
        }

        private void BeginFreight(Mission mission)
        {
            if (_journalCrew == Guid.Empty || Runtime.CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster?.CrewId != _journalCrew ||
                PostalExpansionCompat.SyncEnabled || mission.goodCount < 1 || mission.goodCount > 256 ||
                FreightProjectionPending || !CanPrepareFreightRoute(mission)) return;
            _nativeFreight.Begin(mission, _journalCrew);
        }

        // Port.DoSpawnGoods registers the first crate inside AcceptMission, then
        // yields 0.2 s between crates. Keep tracking the ORIGINAL coroutine's
        // Mission even if a server projection rebuilds the five Unity slots.
        private void TrackFreight(Mission mission, GameObject good)
        {
            if (!SessionGateway.IsDedicatedPlaying) return;
            var f = _nativeFreight.FindIssue(mission, _journalCrew);
            if (f == null) return;
            if (!f.Submitted)
            {
                if (!SessionGateway.IsBubbleLeader()) return;
                int slot = mission.missionIndex;
                if (slot < 0 || slot >= Slots) return;
                // Before the first submission a current disallowance still
                // permits native/unbound acceptance. After that boundary never
                // rewrite the ongoing native spawn as unbound.
                if (!BoundFreightAvailable || FreightProjectionPending || !CanPrepareFreightRoute(mission))
                {
                    _nativeFreight.Forget(mission);
                    return;
                }
                if (PlayerMissions.missions?[slot] != mission || Array.Exists(_serverBase, m => m.MissionIndex == slot)) return;
                f.Submit(slot);
                _freightIds[slot] = f.Id;
                // Same reliable ordered channel as the subsequent spawn events.
                SendCrewMissionSnapshot(CrewMissionOp.AcceptOrUpdateSlot, slot: (byte)slot, freightId: f.Id);
            }
            // Keep each distinct callback's original issue, even if the native
            // mission list has since been rebuilt or the issue was cancelled.
            // Extra/retired goods must stay tagged so the server can take them back.
            _nativeFreight.Track(f, good);
        }

        private NativeFreightIssuance<Mission, GameObject>.Good NativeFreightFor(ShipItem item) =>
            SessionGateway.IsDedicatedPlaying && item != null ? _nativeFreight.FindGood(item.gameObject, _journalCrew) : null;

        internal Guid FreightFor(ShipItem item) => NativeFreightFor(item)?.Issue.Id ?? Guid.Empty;
        internal int FreightSlotFor(ShipItem item) => NativeFreightFor(item)?.Issue.Slot ?? -1;
        internal bool HasUnpublishedFreight(ShipItem item) => NativeFreightFor(item)?.PendingPublication == true;
        internal void MarkFreightSent(ShipItem item) => NativeFreightFor(item)?.MarkSent();
        internal bool ProtectNativeFreight(ShipItem item, bool serverKnown, bool tombstone) =>
            NativeFreightFor(item)?.ProtectFromPrune(serverKnown, tombstone) == true;

        private void RequestFreightCancel(int slot)
        {
            var ded = Runtime.CoopBehaviour.Instance?.Dedicated;
            if (ded == null || !ded.CanProjectFreightPenalty || ded.LatestCrewRoster?.CrewId != _journalCrew ||
                !Array.Exists(_serverBase, m => m.MissionIndex == slot))
            {
                NotificationUi.instance?.ShowNotification("Wait for your mission journal and reputation to sync.");
                return;
            }
            _cancelPending[slot] = _freightIds[slot];
            ded.Send(new CrewMissionRequestMsg
            {
                Op = CrewMissionOp.AbandonSlot, Slot = (byte)slot, SourceCrewId = _journalCrew,
                FreightId = _freightIds[slot], BaseMissions = _serverBase,
                Missions = Array.FindAll(_serverBase, m => m.MissionIndex != slot),
            }, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        private void ApplyFreightProjection(CrewMissionStateMsg msg)
        {
            if (_journalCrew != msg.CrewId) ClearFreight();
            // An omitted trailer (e.g. a legacy reward notice) cannot prove
            // that a previously bound slot became ordinary cargo.
            if (msg.FreightIds == null || msg.FreightIds.Length != Slots || msg.CrewId == Guid.Empty) return;
            _freightProjectionCrew = msg.CrewId;
            var next = msg.FreightIds;
            for (int i = 0; i < Slots; i++)
            {
                if (_cancelPending[i] == Guid.Empty || _cancelPending[i] != _freightIds[i] || next[i] == _freightIds[i]) continue;
                _cancelPending[i] = Guid.Empty;
                if (next[i] != Guid.Empty || msg.HasRewardNotice || msg.ReputationGeneration == 0) continue;
                try
                {
                    var mission = PlayerMissions.missions?[i];
                    if (mission != null && mission.destinationPort != null) mission.destinationPort.IncreaseDemand(mission);
                    NotificationUi.instance?.ShowNotification("Mission abandoned.");
                }
                catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] Abandon projection: " + ex.Message); }
            }
            _cargoProjection.Update(_freightIds, next, msg.FreightCargoItemIds);
            _freightIds = next;
        }
    }
}
