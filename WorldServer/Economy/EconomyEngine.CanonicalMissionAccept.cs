using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        // A new facts format under the existing required MissionAccept kind. Old servers
        // reject the unfamiliar tag on replay instead of skipping an acknowledged transaction.
        private const byte CanonicalAcceptFactsV1 = 19;
        private const byte CanonicalAcceptOfficeFactsV1 = 24;

        private static bool EarlierJournalRevision(uint left, uint right) =>
            unchecked((int)(left - right)) < 0;

        internal OperationReceiptMsg AcceptCanonicalMission(Guid playerId, CanonicalMissionAcceptRequest request,
            long now, out uint[] newIds, bool routeAvailable = true, ServerModCompatCoordinator compat = null)
        {
            newIds = Array.Empty<uint>();
            lock (_txLock)
            {
                if (request.WorldEpoch != _db.WorldEpoch)
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Conflict, "Your world changed. Reopen the mission board.");
                if (_receipts.TryGet(playerId, request.RequestId, now, out var prior))
                {
                    if (prior.OpKind == (ushort)WalOpKind.MissionAccept &&
                        CanonicalMissionAcceptRequest.TryReadAccepted(prior.ResultPayload,
                            out Guid cachedCrew, out _, out _, out _, out bool cachedAtomicOffice) &&
                        cachedCrew == request.CrewId && cachedAtomicOffice == request.AtomicOffice)
                        return new OperationReceiptMsg
                        {
                            OperationId = prior.OperationId, ClientRequestGuid = request.RequestId,
                            DomainRevision = prior.DomainRevision, Status = (byte)OperationReceiptStatus.DuplicateCached,
                            ResultPayload = prior.ResultPayload,
                        };
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Conflict, "Mission request is no longer current.");
                }

                // Retry a committed operation independently of the current route's availability.
                // For a new operation, re-check the live policy before allocating any item.
                if (!routeAvailable)
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Rejected, "This native cargo route is not available.");

                if (WalTx.IsReadOnly || !_db.Players.TryGetValue(playerId, out var actor) || actor.CrewId != request.CrewId ||
                    !_db.Crews.TryGetValue(actor.CrewId, out var crew))
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Conflict, "Your crew or world changed. Reopen the mission board.");
                if (EarlierJournalRevision(_db.DomainRevision, request.JournalRevision) ||
                    actor.CanonicalAcceptRevision.HasValue &&
                    EarlierJournalRevision(request.JournalRevision, actor.CanonicalAcceptRevision.Value))
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Conflict, "Refresh the mission journal before accepting another mission.");

                var offer = request.Offer;
                if (!ValidCanonicalOffer(offer) || !_db.AllowsPrefab(offer.GoodPrefabIndex) || !VanillaWarehouse102.TryFreightScalars(offer.GoodPrefabIndex, out float amount, out float health) ||
                    !WorldServerHost.IsReasonablePos(request.DockPosition) ||
                    !WorldServerHost.IsFinite(request.DockRotation))
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Rejected, "Invalid native mission offer.");
                // IslandMissionOffice.PlayerAlreadyHasMission compares these three
                // identities, not the changing quote, count or generated UI object.
                // Two members can click the same active crew offer before either UI refreshes.
                // Keep Postal Expansion special mail (which also uses prefab 221) separate.
                if (crew.SavedMissions.Any(m => m.OriginPort == offer.OriginPort && m.DestinationPort == offer.DestinationPort &&
                    m.GoodPrefabIndex == offer.GoodPrefabIndex && m.PostalKind == 0))
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Conflict, "Your crew already has this cargo route.");
                int slot;
                for (slot = 0; slot < CrewMissionStateMsg.MaxMissions; slot++)
                    if (!crew.SavedMissions.Any(m => m.MissionIndex == slot) && FreightId(crew.CrewId, slot) == Guid.Empty)
                        break;
                if (slot == CrewMissionStateMsg.MaxMissions)
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Conflict, "Mission log full!");

                offer.MissionIndex = (byte)slot;
                var freight = new Freight { Id = Guid.NewGuid(), Accepted = offer };
                uint[] ids = PeekNextItemIds(offer.GoodCount);
                var rows = new ItemRecord[ids.Length];
                Quaternion rot = WorldPortCatalog.NormalizeOrIdentity(request.DockRotation);
                Vector3 forward = rot * new Vector3(0f, 0f, 1f);
                for (int i = 0; i < ids.Length; i++)
                {
                    Vector3 pos = request.DockPosition + CanonicalMissionAcceptRequest.NativeOffset(forward, i);
                    if (ids[i] == 0 || ids[i] > int.MaxValue || !WorldServerHost.IsReasonablePos(pos))
                        return RejectedReceipt(request.RequestId, OperationReceiptStatus.Rejected, "Mission cargo could not be placed safely.");
                    var row = rows[i] = new ItemRecord
                    {
                        ItemId = ids[i], PrefabIndex = offer.GoodPrefabIndex, MissionIndex = slot,
                        Placement = ItemPlacementKind.WorldShore, LocalPos = pos, LocalRot = rot, Amount = amount, Health = health,
                        LastConfirmedKind = SupportAnchorKind.Shore, LastConfirmedPos = pos,
                        LastConfirmedRot = rot, LastTickUtcMs = now,
                    };
                    AssignPurchase(row, playerId, mission: true);
                    if (row.AccessMode == ItemAccessMode.Public)
                        return RejectedReceipt(request.RequestId, OperationReceiptStatus.Conflict, "Mission ownership is not available.");
                    freight.Items.Add(row.ItemId);
                }

                // Persist the actor's accepted journal floor even after receipts are pruned and missions are cancelled.
                // A stale intent cannot be accepted again; a new request must observe the newer journal first.
                var office = request.AtomicOffice ? compat?.StageCanonicalMissionOffice(offer) : null;
                if (request.AtomicOffice && office == null)
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Conflict, "Mission office stock changed or is not ready. Refresh the mission board.");
                uint acceptedRevision = unchecked(_db.DomainRevision + 1u);
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(office == null ? CanonicalAcceptFactsV1 : CanonicalAcceptOfficeFactsV1);
                    w.Write(crew.CrewId.ToByteArray());
                    w.Write(acceptedRevision);
                    freight.Write(w);
                    foreach (var row in rows) WorldDatabase.WriteItem(w, row, 7);
                    office?.Write(w);
                });
                byte[] result = CanonicalMissionAcceptRequest.EncodeAccepted(crew.CrewId, freight.Id, offer.MissionIndex, ids, request.AtomicOffice);
                if ((long)facts.Length + result.Length + WalJournal.MinBodyBytes > WalJournal.MaxRecordBytes)
                    return RejectedReceipt(request.RequestId, OperationReceiptStatus.Rejected, "Mission office state is too large to record.");
                var receipt = CommitAndReceipt(WalOpKind.MissionAccept, playerId, request.RequestId, now,
                    facts, result, _ =>
                    {
                        using var reader = new BinaryReader(new MemoryStream(facts, false));
                        bool includesOffice = reader.ReadByte() == CanonicalAcceptOfficeFactsV1;
                        ReadCanonicalMissionAcceptance(reader, playerId, includesOffice);
                        if (office != null) compat.ApplyLiveCanonicalMissionOffice(office);
                    });
                newIds = ids;
                return receipt;
            }
        }

        internal static bool ValidCanonicalOffer(MissionEntry mission) =>
            ValidCanonicalFactsV1(mission) && mission.InsuranceLevel >= 0f &&
            TryPreparedFreightRewardInputs(mission, out _, out _);

        // Exactly the same float conversion as native delivery. Reject a newly issued
        // offer if its unit pay or reputation cannot be represented at settlement.
        internal static bool TryPreparedFreightRewardInputs(MissionEntry mission, out int unitPrice, out float baseRep)
        {
            unitPrice = 0;
            baseRep = 0f;
            if (mission.GoodCount <= 0 || mission.TotalPrice < 0 ||
                !IsFiniteFloat(mission.Distance) || mission.Distance < 0f) return false;
            unitPrice = mission.TotalPrice / mission.GoodCount;
            baseRep = mission.Distance / mission.GoodCount * 3f;
            return IsFiniteFloat(baseRep) && baseRep < int.MaxValue && (float)unitPrice < int.MaxValue;
        }

        // V1 arithmetic is shared with the durable replay schema; do not change it in place.
        internal static void CalculatePreparedFreightRewardV1(int price, float baseRep, int daysLate, out int amount, out int rep)
        {
            amount = (int)Math.Round(price - price * Math.Min(0.5f, daysLate * 0.05f));
            rep = (int)Math.Round(baseRep - baseRep * Math.Min(1f, daysLate * 0.2f));
        }

        // WAL tag 19 has already been written by releases which admitted a wider
        // range. Replay the recorded grant, including its recorded scalar values.
        private static bool ValidCanonicalFactsV1(MissionEntry mission) =>
            mission.GoodCount > 0 && mission.GoodCount <= CanonicalMissionAcceptRequest.MaxCargo &&
            mission.GoodPrefabIndex > 0 && mission.DeliveredGoods == 0 &&
            mission.PostalKind == 0 && mission.PostalTab == 0 && string.IsNullOrEmpty(mission.PostalLetterId) &&
            mission.ModFlags == 0 && mission.ModModifiers == 0 && mission.ModOffered == 0 &&
            IsFiniteFloat(mission.InsuranceLevel) && IsFiniteFloat(mission.Distance);

        private void ReadCanonicalMissionAcceptance(BinaryReader reader, Guid actorId, bool includesOffice = false)
        {
            Guid crewId = new Guid(reader.ReadBytes(16));
            uint acceptedRevision = reader.ReadUInt32();
            var freight = Freight.Read(reader);
            var offer = freight.Accepted;
            if (!_db.Crews.TryGetValue(crewId, out var crew) ||
                !_db.Players.TryGetValue(actorId, out var actor) || actor.CrewId != crewId ||
                !ValidCanonicalFactsV1(offer) || freight.Items.Count != offer.GoodCount ||
                crew.SavedMissions.Any(m => m.MissionIndex == offer.MissionIndex) ||
                FreightId(crewId, offer.MissionIndex) != Guid.Empty)
                throw new InvalidDataException("Canonical mission cannot occupy this journal slot.");

            var rows = new ItemRecord[freight.Items.Count];
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i] = WorldDatabase.ReadItem(reader, 7);
                if (row.ItemId != freight.Items[i] || row.ItemId > int.MaxValue || _db.Items.ContainsKey(row.ItemId) ||
                    row.PrefabIndex != offer.GoodPrefabIndex || row.MissionIndex != offer.MissionIndex ||
                    row.Placement != ItemPlacementKind.WorldShore || row.ParentItemId != 0 ||
                    row.VesselId != Guid.Empty || row.HolderPlayerId != Guid.Empty ||
                    !WorldServerHost.IsReasonablePos(row.LocalPos) || !WorldServerHost.IsFinite(row.LocalRot) ||
                    !((row.AccessMode == ItemAccessMode.Personal && row.OwnerPlayerId == actorId && row.OwnerCrewId == Guid.Empty) ||
                      (row.AccessMode == ItemAccessMode.Crew && row.OwnerCrewId == crewId && row.OwnerPlayerId == Guid.Empty)))
                    throw new InvalidDataException("Invalid canonical freight item.");
            }
            var office = includesOffice ? ServerModCompatCoordinator.CanonicalMissionOfficeCommit.Read(reader, offer) : null;
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Unexpected canonical mission facts trailer.");

            office?.Apply(_db);
            crew.SavedMissions.Add(offer);
            crew.SavedMissions.Sort((a, b) => a.MissionIndex.CompareTo(b.MissionIndex));
            _db.Sidecars[FreightKey(crewId, offer.MissionIndex)] = EncodeFacts(freight.Write);
            actor.CanonicalAcceptRevision = acceptedRevision;
            foreach (var row in rows)
            {
                _db.Items.Add(row.ItemId, row);
                if (_db.NextItemId <= row.ItemId) _db.NextItemId = row.ItemId + 1u;
            }
        }
    }
}
