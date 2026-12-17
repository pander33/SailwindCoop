using System;
using System.Runtime.CompilerServices;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class MissionSync
    {
        private sealed class NativeFreight
        {
            internal Guid Crew;
            internal Guid Id = Guid.NewGuid();
            internal bool Submitted;
        }

        private ConditionalWeakTable<Mission, NativeFreight> _accepts = new ConditionalWeakTable<Mission, NativeFreight>();
        private ConditionalWeakTable<GameObject, NativeFreight> _nativeGoods = new ConditionalWeakTable<GameObject, NativeFreight>();
        private Guid[] _freightIds = new Guid[Slots];
        private readonly Guid[] _cancelPending = new Guid[Slots];
        private static bool BoundFreightAvailable => CrewPreparedDeliveryAvailable &&
            Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsBoundMissionCargo == true;

        private void ClearFreight()
        {
            _accepts = new ConditionalWeakTable<Mission, NativeFreight>();
            _nativeGoods = new ConditionalWeakTable<GameObject, NativeFreight>();
            _freightIds = new Guid[Slots];
            Array.Clear(_cancelPending, 0, Slots);
        }

        private void BeginFreight(Mission mission)
        {
            if (_journalCrew == Guid.Empty || Runtime.CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster?.CrewId != _journalCrew ||
                PostalExpansionCompat.SyncEnabled || mission.goodCount < 1 || mission.goodCount > 256) return;
            _accepts.Remove(mission);
            _accepts.Add(mission, new NativeFreight { Crew = _journalCrew });
        }

        // Port.DoSpawnGoods registers the first crate inside AcceptMission, then
        // yields 0.2 s between crates. Keep tracking the ORIGINAL coroutine's
        // Mission even if a server projection rebuilds the five Unity slots.
        private void TrackFreight(Mission mission, GameObject good)
        {
            if (!BoundFreightAvailable || !_accepts.TryGetValue(mission, out var f) || f.Crew != _journalCrew) return;
            int slot = mission.missionIndex;
            if (slot < 0 || slot >= Slots) return;
            if (!f.Submitted)
            {
                if (PlayerMissions.missions?[slot] != mission || Array.Exists(_serverBase, m => m.MissionIndex == slot)) return;
                f.Submitted = true;
                _freightIds[slot] = f.Id;
                // Same reliable ordered channel as the subsequent spawn events.
                SendCrewMissionSnapshot(CrewMissionOp.AcceptOrUpdateSlot, slot: (byte)slot, freightId: f.Id);
            }
            _nativeGoods.Remove(good);
            _nativeGoods.Add(good, f);
        }

        internal Guid FreightFor(ShipItem item) => BoundFreightAvailable && item != null &&
            _nativeGoods.TryGetValue(item.gameObject, out var f) && f.Crew == _journalCrew ? f.Id : Guid.Empty;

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
            var next = msg.FreightIds ?? new Guid[Slots];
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
            _freightIds = next;
        }
    }
}
