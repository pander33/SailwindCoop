using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Mission Rework: cargo is handed in from the port's receiving area. The leader only checks the
    // crate; WorldServer pays the reward, advances the journal and removes the crate.
    public sealed partial class MissionSync
    {
        private readonly StagedHandInQueue<Good> _stagedHandIn = new StagedHandInQueue<Good>();

        /// <summary>Hands in the loose crates of one mission through the server. False when this
        /// mission has no server-checked route and the caller has to use the ordinary one.</summary>
        internal bool RequestStagedHandIn(Mission mission, List<Good> crates)
        {
            if (!SessionGateway.IsDedicatedPlaying || mission?.destinationPort == null) return false;
            if (FreightProjectionPending)
            {
                ShowHandInSyncHint("Wait for your mission journal to sync.");
                return true;
            }
            bool bound = IsBoundFreightSlot(mission.missionIndex);
            if (!ServerCheckedDeliveryAvailable || !CanPrepareFreightRoute(mission) ||
                PostalExpansionCompat.IsLetterMission(mission) || !bound && crates.Exists(IsPublicMissionCargo))
            {
                if (bound) ShowHandInSyncHint("This bound cargo needs a compatible route and crew leader.");
                return bound;
            }
            float now = SafeRealtimeSinceStartup();
            if (_stagedHandIn.Busy(now)) ShowHandInSyncHint("Your cargo is already being handed in.");
            else if (!_stagedHandIn.Start(crates, now, SendStagedCrate))
                ShowHandInSyncHint("Cargo delivery is syncing. Please try again.");
            return true;
        }

        private static bool IsPublicMissionCargo(Good good) =>
            good != null && ItemSync.Instance != null &&
            ItemSync.Instance.TrySharedIdentity(good.GetComponent<ShipItem>(), out int id, out _) &&
            ItemOwnership.IsExplicitPublicMissionCargo(id);

        // Checked again for every crate: it can be picked up while the previous one is settled.
        private uint SendStagedCrate(Good good)
        {
            Mission mission = good != null ? good.GetAssignedMission() : null;
            Port port = mission?.destinationPort;
            if (port == null || !MissionReworkCompat.IsStaged(good, port.portIndex)) return 0;
            var item = good.GetComponent<ShipItem>();
            var items = ItemSync.Instance;
            int id = 0, prefab = 0;
            bool known = items != null && ItemOwnership.Allowed(item, delivery: true) &&
                (SessionGateway.IsBubbleLeader() ? items.TryDedicatedLeaderHandInIdentity(item, out id, out prefab, out _)
                    : items.TrySharedIdentity(item, out id, out prefab));
            if (!known || !TryArmDelivery(good, prefab, port.portIndex, out uint request, requireCurrentJournal: true,
                requirePreparation: true)) return 0;
            SessionGateway.Send(new MissionDeliverMsg { InstanceId = id, PrefabIndex = prefab, PortIndex = port.portIndex,
                RequestId = request, StagedCargo = true, PrepareOnly = true }, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogInfo("[MissionSync] out staged deliver item=" + id + " port=" + port.portIndex);
            return request;
        }

        // The journal and the crate's removal arrive before this receipt on the same channel.
        private bool SettleStagedCrate(MissionDeliverResultMsg msg, PendingDelivery pending)
        {
            if (!_stagedHandIn.Owns(msg.RequestId)) return false;
            float now = SafeRealtimeSinceStartup();
            if (pending == null || pending.Crew != _journalCrew || pending.Until <= now)
            {
                _stagedHandIn.Clear();
                return true;
            }
            try
            {
                if (!string.IsNullOrEmpty(msg.Text)) NotificationUi.instance?.ShowNotification(msg.Text);
                if (msg.Delivered) UISoundPlayer.instance?.PlayGoldSound();
            }
            finally { _stagedHandIn.Settle(msg.Delivered, now, SendStagedCrate); }
            return true;
        }

        private void ClearStagedHandIn() => _stagedHandIn.Clear();

        /// <summary>True when our AbandonMission prefix sends this slot to the leader or the server.</summary>
        internal bool ForwardsAbandon(int slot) =>
            !_suppressLocalPatch && slot >= 0 && slot < Slots &&
            (IsConnectedClient || SessionGateway.IsDedicatedPlaying && (FreightProjectionPending || IsBoundFreightSlot(slot)));
    }
}
