using System;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class MissionSync
    {
        private CanonicalMissionAcceptRequest _canonicalAccept;
        private Mission _canonicalNativeOffer;
        private ulong _canonicalSession, _canonicalJournalSession;
        private uint _canonicalJournalRevision;
        private Guid _canonicalJournalCrew;
        private float _nextCanonicalAcceptRetry;

        internal void ObserveCanonicalMissionJournal(CrewMissionStateMsg state, NetPeer fromPeer)
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (state == null || ded?.SupportsCanonicalMissionAcceptV1 != true ||
                !SessionGateway.IsServerPushInDedicated(_net, fromPeer) ||
                state.CrewId == Guid.Empty || state.CrewId != ded.LatestCrewRoster?.CrewId) return;
            _canonicalJournalSession = ded.SessionId;
            _canonicalJournalCrew = state.CrewId;
            _canonicalJournalRevision = state.Revision;
        }

        private bool TryRequestCanonicalMissionAccept(Mission mission)
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (!SessionGateway.IsDedicatedPlaying || ded?.SupportsCanonicalMissionAcceptV1 != true ||
                !BoundFreightAvailable || PostalExpansionCompat.SyncEnabled || !CanPrepareFreightRoute(mission))
                return false;

            var source = ded.LatestCrewRoster;
            if (source == null || source.CrewId == Guid.Empty || _journalCrew != source.CrewId ||
                _canonicalJournalCrew != source.CrewId || _canonicalJournalSession != ded.SessionId ||
                FreightProjectionPending || !CoordSpace.Ready)
            {
                ShowHandInSyncHint("Wait for your mission journal to sync.");
                return true;
            }

            if (_canonicalAccept != null)
            {
                ShowHandInSyncHint("Waiting for the server to accept your mission.");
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
            if (ItemSync.Instance?.CanAuthorSharedPrefab(d.goodPrefabIndex) == false)
            {
                ShowHandInSyncHint("This mission cargo is not installed on the server.");
                return true;
            }
            var dock = mission.originPort.transform;
            _canonicalAccept = new CanonicalMissionAcceptRequest
            {
                RequestId = Guid.NewGuid(), CrewId = source.CrewId, WorldEpoch = ded.WorldEpoch,
                JournalRevision = _canonicalJournalRevision,
                DockPosition = CoordSpace.LocalToReal(dock.position), DockRotation = dock.rotation,
                Offer = new MissionEntry
                {
                    OriginPort = d.originPort, DestinationPort = d.destinationPort, GoodPrefabIndex = d.goodPrefabIndex,
                    GoodCount = d.goodCount, TotalPrice = d.totalPrice, InsuranceLevel = d.insuranceLevel,
                    Distance = d.distance, DueDay = d.dueDay,
                },
            };
            _canonicalNativeOffer = mission;
            _canonicalSession = ded.SessionId;
            _nextCanonicalAcceptRetry = 0f;
            TickCanonicalMissionAccept();
            return true;
        }

        private void TickCanonicalMissionAccept()
        {
            if (_canonicalAccept == null) return;
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (!SessionGateway.IsDedicatedPlaying || ded?.SupportsCanonicalMissionAcceptV1 != true ||
                ded.SessionId != _canonicalSession || ded.WorldEpoch != _canonicalAccept.WorldEpoch ||
                ded.LatestCrewRoster?.CrewId != _canonicalAccept.CrewId)
            {
                // A reconnect starts with the durable journal, not a second click or a new operation.
                _canonicalAccept = null;
                _canonicalNativeOffer = null;
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (now < _nextCanonicalAcceptRetry) return;
            _nextCanonicalAcceptRetry = now + 3f;
            ded.Send(_canonicalAccept.Pack(), DeliveryMethod.ReliableOrdered);
        }

        internal void ReceiveCanonicalMissionAcceptReceipt(WorldAdminEnvelopeMsg envelope)
        {
            var pending = _canonicalAccept;
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (pending == null || ded?.SupportsCanonicalMissionAcceptV1 != true ||
                ded.SessionId != _canonicalSession || ded.WorldEpoch != pending.WorldEpoch ||
                ded.LatestCrewRoster?.CrewId != pending.CrewId ||
                !CanonicalMissionAcceptRequest.TryReadReceipt(envelope, out var receipt) ||
                receipt.ClientRequestGuid != pending.RequestId) return;

            var mission = _canonicalNativeOffer;
            _canonicalAccept = null;
            _canonicalNativeOffer = null;

            if (receipt.Status != (byte)OperationReceiptStatus.Applied &&
                receipt.Status != (byte)OperationReceiptStatus.DuplicateCached)
            {
                string detail = Encoding.UTF8.GetString(receipt.ResultPayload ?? Array.Empty<byte>());
                NotificationUi.instance?.ShowNotification(detail.Length > 0 ? detail : "Mission could not be accepted.");
                return;
            }
            if (!CanonicalMissionAcceptRequest.TryReadAccepted(receipt.ResultPayload, out var crew, out _, out _, out var ids) ||
                crew != pending.CrewId || ids.Length != pending.Offer.GoodCount)
            {
                ShowHandInSyncHint("Mission journal changed. Reopen the mission board.");
                return;
            }

            // Only mirror the board's local vanilla side effects. Calling PlayerMissions.AcceptMission
            // would create a second batch, change the slot, and bypass the committed server identity.
            try
            {
                if (mission != null)
                {
                    mission.originPort?.GetComponent<IslandMissionOffice>()?.AcceptMission(mission);
                    mission.destinationPort?.ReduceDemand(mission);
                    NotificationUi.instance?.ShowNotification("Accepted mission:\n" + mission.missionName);
                }
                UISoundPlayer.instance?.PlayWritingSound();
                MissionPatches.RefreshOpenPersonalJournal();
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[MissionSync] Canonical mission board projection: " + ex.Message);
            }
        }
    }
}
