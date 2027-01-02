using System;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    public sealed partial class MissionSync
    {
        private readonly CanonicalMissionAccepts<Mission> _canonical = new CanonicalMissionAccepts<Mission>();
        private bool _hasCanonicalJournal;

        private void ClearCanonicalMissionState()
        {
            _canonical.Clear();
            _hasCanonicalJournal = false;
        }

        // Called only after OnCrewMissionState has accepted the sender, crew and revision.
        private void ObserveCanonicalMissionJournal(CrewMissionStateMsg msg)
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (ded?.SupportsCanonicalMissionAcceptV1 != true || _journalCrew == Guid.Empty ||
                _journalCrew != ded.LatestCrewRoster?.CrewId) return;
            _hasCanonicalJournal = true;
            _canonical.ObserveJournal(msg.Revision, _serverBase, msg.FreightIds, ProjectCanonicalMissionReceipt,
                RedrawAcceptedOfferFromCrewJournal);
        }

        private static bool RedrawAcceptedOfferFromCrewJournal(MissionEntry row, Func<bool> journalStillCurrent)
        {
            // ApplyJournal has already attempted to install this exact native row.
            // If creation failed (e.g. unloaded native port), don't close an unrelated offer.
            var missions = PlayerMissions.missions;
            if (!journalStillCurrent() || missions == null || row.MissionIndex >= missions.Length ||
                missions[row.MissionIndex] == null) return false;
            try
            {
                var mirror = missions[row.MissionIndex].PrepareSaveData();
                if (mirror.missionIndex != row.MissionIndex || mirror.originPort != row.OriginPort ||
                    mirror.destinationPort != row.DestinationPort || mirror.goodPrefabIndex != row.GoodPrefabIndex ||
                    mirror.goodCount != row.GoodCount || mirror.deliveredGoods != row.DeliveredGoods)
                    return false;
                return MissionPatches.RefreshOpenPortBoard(row, personalReceipt: false, journalStillCurrent: journalStillCurrent);
            }
            catch (Exception) { return false; }
        }

        private bool TryRequestCanonicalMissionAccept(Mission mission)
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (!SessionGateway.IsDedicatedPlaying || ded?.SupportsCanonicalMissionAcceptV1 != true ||
                PostalExpansionCompat.IsSpecialMail(mission)) return false;
            bool eligible = BoundFreightAvailable && CanPrepareFreightRoute(mission);
            // An uncertain canonical request must never be resubmitted through the old native path
            // merely because a route was disabled while its acknowledgement was in flight.
            if (!eligible && !_canonical.HasOpen) return false;

            var source = ded.LatestCrewRoster;
            if (source == null || source.CrewId == Guid.Empty || _journalCrew != source.CrewId ||
                !_hasCanonicalJournal || _journalSession != ded.SessionId || _journalWorldEpoch != ded.WorldEpoch ||
                FreightProjectionPending || !CoordSpace.Ready)
            {
                ShowHandInSyncHint("Wait for your mission journal to sync.");
                return true;
            }

            SaveMissionData d;
            try { d = mission.PrepareSaveData(); }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionSync] Cannot read native mission offer: " + e.Message);
                ShowHandInSyncHint("This mission offer is no longer available.");
                return true;
            }
            var offer = new MissionEntry
            {
                OriginPort = d.originPort, DestinationPort = d.destinationPort, GoodPrefabIndex = d.goodPrefabIndex,
                GoodCount = d.goodCount, TotalPrice = d.totalPrice, InsuranceLevel = d.insuranceLevel,
                Distance = d.distance, DueDay = d.dueDay,
            };
            bool retry = _canonical.Tracks(offer);
            if (!eligible && !retry) return false;
            var dock = mission.originPort.transform;
            var request = new CanonicalMissionAcceptRequest
            {
                RequestId = Guid.NewGuid(), CrewId = source.CrewId, WorldEpoch = ded.WorldEpoch,
                JournalRevision = _journalRevision,
                AtomicOffice = ded.SupportsAtomicMissionOffice,
                DockPosition = CoordSpace.LocalToReal(dock.position), DockRotation = dock.rotation,
                Offer = offer,
            };
            switch (_canonical.StartOrRetry(request, mission, _serverBase, SafeRealtimeSinceStartup()))
            {
                case CanonicalMissionAccepts<Mission>.Start.Ready: TickCanonicalMissionAccept(); break;
                case CanonicalMissionAccepts<Mission>.Start.InJournal:
                    ShowHandInSyncHint("This mission was already accepted. Check your journal."); break;
                case CanonicalMissionAccepts<Mission>.Start.Full:
                    ShowHandInSyncHint("Too many unconfirmed missions. Reconnect to sync your journal."); break;
                default: ShowHandInSyncHint("Waiting for the server to accept your mission."); break;
            }
            return true;
        }

        private void TickCanonicalMissionAccept()
        {
            if (!_hasCanonicalJournal) return;
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (!SessionGateway.IsDedicatedPlaying || ded?.SupportsCanonicalMissionAcceptV1 != true ||
                ded.SessionId != _journalSession || ded.WorldEpoch != _journalWorldEpoch ||
                ded.LatestCrewRoster?.CrewId != _journalCrew)
            {
                ClearCanonicalMissionState();
                return;
            }
            if (!_canonical.HasActive) return;
            switch (_canonical.Tick(SafeRealtimeSinceStartup(), out var send))
            {
                case CanonicalMissionAccepts<Mission>.Poll.Send:
                    ded.Send(send.Pack(), DeliveryMethod.ReliableOrdered); break;
                case CanonicalMissionAccepts<Mission>.Poll.Timeout:
                    var notification = NotificationUi.instance;
                    if (notification != null) notification.ShowNotification("No mission confirmation. Check your journal. Selecting the offer again retries the same request.");
                    break;
            }
        }

        internal void ReceiveCanonicalMissionAcceptReceipt(WorldAdminEnvelopeMsg envelope)
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (!SessionGateway.IsDedicatedPlaying || ded?.SupportsCanonicalMissionAcceptV1 != true ||
                ded.SessionId != _journalSession || ded.WorldEpoch != _journalWorldEpoch ||
                ded.LatestCrewRoster?.CrewId != _journalCrew ||
                !CanonicalMissionAcceptRequest.TryReadReceipt(envelope, out var receipt)) return;
            var pending = _canonical.FindPending(receipt.ClientRequestGuid);
            if (pending == null) return;

            if (receipt.Status != (byte)OperationReceiptStatus.Applied &&
                receipt.Status != (byte)OperationReceiptStatus.DuplicateCached)
            {
                _canonical.Reject(pending);
                string detail = Encoding.UTF8.GetString(receipt.ResultPayload ?? Array.Empty<byte>());
                var notification = NotificationUi.instance;
                if (notification != null) notification.ShowNotification(detail.Length > 0 ? detail : "Mission could not be accepted.");
                return;
            }
            if (!CanonicalMissionAcceptRequest.TryReadAccepted(receipt.ResultPayload, out var crew, out var generation, out byte slot, out var ids, out bool atomicOffice) ||
                atomicOffice != pending.Request.AtomicOffice ||
                crew != pending.Request.CrewId || ids.Length != pending.Request.Offer.GoodCount)
            {
                // Incomplete confirmation is not a definitive rejection. Keep the same request GUID.
                ShowHandInSyncHint("Mission confirmation was incomplete. Check your journal.");
                return;
            }

            _canonical.Confirm(pending, receipt.DomainRevision, slot, generation);
            _canonical.ProjectConfirmed(ProjectCanonicalMissionReceipt);
        }

        private void ProjectCanonicalMissionReceipt(CanonicalMissionAccepts<Mission>.Attempt pending, bool active)
        {
            MissionEntry offer = pending.Request.Offer;
            // Do not call PlayerMissions.AcceptMission: the server already created the cargo and journal slot.
            // A cached receipt for a closed/replaced generation only refreshes the UI.
            try
            {
                if (active && pending.Native != null)
                {
                    // Vanilla 1.0.4 consumes this prefab and quantity, not the Mission object
                    // identity. Never debit the regenerated board's possibly different terms.
                    var accepted = new Mission(new SaveMissionData(-1, offer.OriginPort, offer.DestinationPort,
                        offer.GoodPrefabIndex, offer.GoodCount, offer.TotalPrice, offer.InsuranceLevel,
                        offer.Distance, 0, offer.DueDay));
                    var origin = pending.Native.originPort;
                    var destination = pending.Native.destinationPort;
                    if (origin != null && destination != null && origin == accepted.originPort &&
                        destination == accepted.destinationPort)
                    {
                        var office = origin.GetComponent<IslandMissionOffice>();
                        // The canonical office snapshot is authoritative when the request
                        // negotiated atomic stock. The legacy native hook would debit twice.
                        if (office != null && !pending.Request.AtomicOffice) office.AcceptMission(accepted);
                        destination.ReduceDemand(accepted);
                        NotificationUi.instance?.ShowNotification("Accepted mission:\n" + accepted.missionName);
                    }
                }
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] Canonical mission offer projection: " + ex.Message); }
            try
            {
                MissionPatches.RefreshOpenPortBoard(offer);
                var sounds = UISoundPlayer.instance;
                if (active && sounds != null) sounds.PlayWritingSound();
                MissionPatches.RefreshOpenPersonalJournal();
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] Canonical mission board projection: " + ex.Message); }
        }
    }
}
