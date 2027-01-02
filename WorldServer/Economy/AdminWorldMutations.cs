using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        // Validate before append as well as on replay. A rejected record must never enter the journal.
        internal const int MaxAdminPurgeItems = 16384, MaxAdminPurgeVessels = 512;
        private const int MaxAdminItemTree = 4096, MaxAdminAshoreCount = 65536;

        private static int AdminCount(int count, int limit, string field)
        {
            if (count < 0 || count > limit) throw new InvalidDataException("Invalid " + field + " count.");
            return count;
        }

        // ------------------------------------------------------------------
        // Stage 3b: AdminItemMove (CrewMutationSubOp = 41)
        // ------------------------------------------------------------------

        internal void CommitAdminItemMove(
            string operationId,
            string fingerprint,
            long nowUtcMs,
            uint rootItemId,
            ItemPlacementKind newPlacement,
            Guid newVesselId,
            uint newParentItemId,
            string newSceneKey,
            Vector3 newPos,
            Quaternion newRot,
            bool clearNailed,
            IList<uint> descendantIds)
        {
            lock (_txLock)
            {
                int descCount = AdminCount(descendantIds?.Count ?? 0, MaxAdminItemTree, "AdminItemMove descendant");
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write((byte)1); // subAction = Move
                    w.Write(rootItemId);
                    w.Write((byte)newPlacement);
                    w.Write(newVesselId.ToByteArray());
                    w.Write(newParentItemId);
                    w.Write(newSceneKey ?? "");
                    w.Write(newPos.x); w.Write(newPos.y); w.Write(newPos.z);
                    w.Write(newRot.x); w.Write(newRot.y); w.Write(newRot.z); w.Write(newRot.w);
                    w.Write(clearNailed);
                    w.Write(descCount);
                    for (int i = 0; i < descCount; i++) w.Write(descendantIds[i]);
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminItemMove, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminItemMove(reader);
                });
            }
        }

        internal void CommitAdminItemSetOwner(
            string operationId,
            string fingerprint,
            long nowUtcMs,
            uint rootItemId,
            ItemAccessMode newMode,
            Guid newOwnerPlayerId,
            Guid newOwnerCrewId,
            bool applyToChildren,
            IList<uint> affectedIds)
        {
            lock (_txLock)
            {
                int count = AdminCount(affectedIds?.Count ?? 0, MaxAdminItemTree, "AdminItemMove set-owner");
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write((byte)2); // subAction = SetOwner
                    w.Write(rootItemId);
                    w.Write((byte)newMode);
                    w.Write(newOwnerPlayerId.ToByteArray());
                    w.Write(newOwnerCrewId.ToByteArray());
                    w.Write(applyToChildren);
                    w.Write(count);
                    for (int i = 0; i < count; i++) w.Write(affectedIds[i]);
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminItemMove, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminItemMove(reader);
                });
            }
        }

        /// <summary>Items an admin moved after the last checkpoint. The checkpoint still has them on their hooks.</summary>
        internal readonly HashSet<uint> ReplayedItemMoves = new HashSet<uint>();

        /// <summary>One root of an unloaded ship and the items inside it.</summary>
        internal sealed class ShoreMove
        {
            internal uint Root;
            internal Vector3 Pos;
            internal Quaternion Rot;
            internal List<uint> Subtree;
        }

        /// <summary>Puts all cargo of a ship ashore in one record: one disk flush and one receipt for any amount.</summary>
        internal void CommitAdminItemsAshore(string operationId, string fingerprint, long nowUtcMs, IReadOnlyList<ShoreMove> moves)
        {
            lock (_txLock)
            {
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write((byte)3); // subAction = MoveAshore
                    w.Write(AdminCount(moves.Count, MaxAdminAshoreCount, "AdminItemMove ashore"));
                    foreach (ShoreMove move in moves)
                    {
                        w.Write(move.Root);
                        w.Write(move.Pos.x); w.Write(move.Pos.y); w.Write(move.Pos.z);
                        w.Write(move.Rot.x); w.Write(move.Rot.y); w.Write(move.Rot.z); w.Write(move.Rot.w);
                        w.Write(AdminCount(move.Subtree.Count, MaxAdminAshoreCount, "AdminItemMove ashore descendant"));
                        foreach (uint id in move.Subtree) w.Write(id);
                    }
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminItemMove, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminItemMove(reader);
                });
            }
        }

        private void ApplyAdminItemMove(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            long now = br.ReadInt64();
            byte subAction = br.ReadByte();

            if (subAction == 1)
            {
                uint rootId = br.ReadUInt32();
                var newPlacement = (ItemPlacementKind)br.ReadByte();
                var newVesselId = new Guid(br.ReadBytes(16));
                uint newParentId = br.ReadUInt32();
                string newSceneKey = br.ReadString();
                var newPos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var newRot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                bool clearNailed = br.ReadBoolean();
                int descCount = AdminCount(br.ReadInt32(), MaxAdminItemTree, "AdminItemMove descendant");
                var descIds = new uint[descCount];
                for (int i = 0; i < descCount; i++) descIds[i] = br.ReadUInt32();

                if (FindAdminReceipt(_db, operation) != null) return;
                MoveItemTree(rootId, newPlacement, newVesselId, newParentId, newSceneKey, newPos, newRot, clearNailed, descIds, now);
                RecordAdminReceipt(_db, operation, fingerprint);
            }
            else if (subAction == 3)
            {
                int count = AdminCount(br.ReadInt32(), MaxAdminAshoreCount, "AdminItemMove ashore");
                var moves = new ShoreMove[count];
                for (int i = 0; i < count; i++)
                {
                    var move = moves[i] = new ShoreMove
                    {
                        Root = br.ReadUInt32(),
                        Pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()),
                        Rot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle()),
                    };
                    int size = AdminCount(br.ReadInt32(), MaxAdminAshoreCount, "AdminItemMove ashore descendant");
                    move.Subtree = new List<uint>(size);
                    for (int k = 0; k < size; k++) move.Subtree.Add(br.ReadUInt32());
                }
                if (FindAdminReceipt(_db, operation) != null) return;
                foreach (ShoreMove move in moves)
                    MoveItemTree(move.Root, ItemPlacementKind.WorldShore, Guid.Empty, 0u, "", move.Pos, move.Rot, true, move.Subtree, now);
                RecordAdminReceipt(_db, operation, fingerprint);
            }
            else if (subAction == 2)
            {
                uint rootId = br.ReadUInt32();
                var newMode = (ItemAccessMode)br.ReadByte();
                var newOwnerPlayerId = new Guid(br.ReadBytes(16));
                var newOwnerCrewId = new Guid(br.ReadBytes(16));
                br.ReadBoolean(); // applyToChildren
                int count = AdminCount(br.ReadInt32(), MaxAdminItemTree, "AdminItemMove set-owner");
                var affected = new uint[count];
                for (int i = 0; i < count; i++) affected[i] = br.ReadUInt32();

                if (FindAdminReceipt(_db, operation) != null) return;

                if (count == 0 && rootId != 0u)
                    affected = new[] { rootId };

                for (int i = 0; i < affected.Length; i++)
                {
                    if (_db.Items.TryGetValue(affected[i], out ItemRecord item) && item != null && item.Placement != ItemPlacementKind.Tombstone)
                    {
                        item.AccessMode = newMode;
                        item.OwnerPlayerId = newMode == ItemAccessMode.Personal ? newOwnerPlayerId : Guid.Empty;
                        item.OwnerCrewId = newMode == ItemAccessMode.Crew ? newOwnerCrewId : Guid.Empty;
                        item.LifecycleRevision++;
                        item.LastTickUtcMs = now;
                    }
                }
                RecordAdminReceipt(_db, operation, fingerprint);
            }
            else
            {
                throw new InvalidDataException("Unknown AdminItemMove subAction: " + subAction);
            }
        }

        private void MoveItemTree(uint rootId, ItemPlacementKind placement, Guid vesselId, uint parentId, string sceneKey,
            Vector3 pos, Quaternion rot, bool clearNailed, IReadOnlyList<uint> tree, long now)
        {
            if (_replayingWal)
            {
                ReplayedItemMoves.Add(rootId);
                ReplayedItemMoves.UnionWith(tree);
            }
            var support = vesselId != Guid.Empty ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore;
            if (_db.Items.TryGetValue(rootId, out ItemRecord root) && root != null && root.Placement != ItemPlacementKind.Tombstone)
            {
                ClearBeltReference(_db, rootId);
                root.Placement = placement;
                root.VesselId = vesselId;
                root.ParentItemId = parentId;
                root.HolderPlayerId = Guid.Empty;
                root.CargoCarrierOwnerPlayerId = Guid.Empty;
                root.SlotKey = 0;
                root.SceneKey = sceneKey ?? "";
                root.LocalPos = pos;
                root.LocalRot = rot;
                if (clearNailed) root.Nailed = false;
                root.ItemRevision++;
                root.LifecycleRevision++;
                root.LastTickUtcMs = now;
                root.LastConfirmedKind = support;
                root.LastConfirmedVesselId = vesselId;
                root.LastConfirmedSceneKey = root.SceneKey;
                root.LastConfirmedPos = pos;
                root.LastConfirmedRot = rot;
            }
            for (int i = 0; i < tree.Count; i++)
            {
                uint did = tree[i];
                if (did == rootId) continue;
                if (!_db.Items.TryGetValue(did, out ItemRecord child) || child == null || child.Placement == ItemPlacementKind.Tombstone) continue;
                ClearBeltReference(_db, did);
                child.VesselId = vesselId;
                child.HolderPlayerId = Guid.Empty;
                child.SlotKey = 0;
                child.SceneKey = "";
                child.ItemRevision++;
                child.LifecycleRevision++;
                child.LastTickUtcMs = now;
                child.LastConfirmedKind = support;
                child.LastConfirmedVesselId = vesselId;
                child.LastConfirmedSceneKey = "";
            }
        }

        // ------------------------------------------------------------------
        // Stage 3c: AdminItemDelete (CrewMutationSubOp = 42)
        // ------------------------------------------------------------------

        internal void CommitAdminItemDelete(
            string operationId,
            string fingerprint,
            long nowUtcMs,
            string reason,
            IList<uint> deletedIds)
        {
            lock (_txLock)
            {
                int count = AdminCount(deletedIds?.Count ?? 0, MaxAdminPurgeItems, "AdminItemDelete");
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write(reason ?? "AdminDeleted");
                    w.Write(count);
                    for (int i = 0; i < count; i++) w.Write(deletedIds[i]);
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminItemDelete, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminItemDelete(reader);
                });
            }
        }

        private void ApplyAdminItemDelete(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            long now = br.ReadInt64();
            string reason = br.ReadString();
            int count = AdminCount(br.ReadInt32(), MaxAdminPurgeItems, "AdminItemDelete");
            var ids = new uint[count];
            for (int i = 0; i < count; i++) ids[i] = br.ReadUInt32();

            if (FindAdminReceipt(_db, operation) != null) return;

            var idSet = new HashSet<uint>(ids);
            for (int i = 0; i < ids.Length; i++)
            {
                uint iid = ids[i];
                if (_db.Items.TryGetValue(iid, out ItemRecord item) && item != null)
                {
                    TombstoneItemRecord(item, reason, now);
                }
                ClearBeltReference(_db, iid);
            }
            RemoveItemsFromContracts(_db, idSet);
            PurgeCreditLedgerForReset(Guid.Empty, idSet);
            if (_replayingWal)
                RecordReplayedEntityPrune(Guid.Empty, null, null, idSet);
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        // ------------------------------------------------------------------
        // Stage 3c: AdminVesselPurge (CrewMutationSubOp = 43)
        // ------------------------------------------------------------------

        internal void CommitAdminVesselPurge(
            string operationId,
            string fingerprint,
            long nowUtcMs,
            Guid vesselId,
            ushort boatIndex,
            IList<uint> attachedItemIds)
        {
            lock (_txLock)
            {
                int count = AdminCount(attachedItemIds?.Count ?? 0, MaxAdminPurgeItems, "AdminVesselPurge item");
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write(vesselId.ToByteArray());
                    w.Write(boatIndex);
                    w.Write(count);
                    for (int i = 0; i < count; i++) w.Write(attachedItemIds[i]);
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminVesselPurge, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminVesselPurge(reader);
                });
            }
        }

        private void ApplyAdminVesselPurge(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            long now = br.ReadInt64();
            var vesselId = new Guid(br.ReadBytes(16));
            ushort boatIndex = br.ReadUInt16();
            int count = AdminCount(br.ReadInt32(), MaxAdminPurgeItems, "AdminVesselPurge item");
            var itemIds = new uint[count];
            for (int i = 0; i < count; i++) itemIds[i] = br.ReadUInt32();

            if (FindAdminReceipt(_db, operation) != null) return;

            if (_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) && vr != null)
            {
                boatIndex = vr.BoatIndex;
                if (_db.VesselByBoatIndex.TryGetValue(vr.BoatIndex, out Guid mapped) && mapped == vesselId)
                    _db.VesselByBoatIndex.Remove(vr.BoatIndex);
                _db.Vessels.Remove(vesselId);
            }
            else if (boatIndex != 0 && _db.VesselByBoatIndex.TryGetValue(boatIndex, out Guid mapped) && mapped == vesselId)
            {
                _db.VesselByBoatIndex.Remove(boatIndex);
            }

            foreach (CrewRecord crew in _db.Crews.Values)
                crew?.OwnedVesselIds.Remove(vesselId);

            if (boatIndex != 0)
            {
                foreach (VesselRecord other in _db.Vessels.Values)
                {
                    if (other?.Moorings != null &&
                        other.Moorings.RemoveAll(m => m != null && m.IsVesselTarget && m.TargetBoatIndex == boatIndex) > 0)
                    {
                        other.Generation++;
                    }
                }
            }

            var idSet = new HashSet<uint>(itemIds);
            for (int i = 0; i < itemIds.Length; i++)
            {
                uint iid = itemIds[i];
                if (_db.Items.TryGetValue(iid, out ItemRecord item) && item != null)
                    TombstoneItemRecord(item, "AdminVesselPurged", now);
                ClearBeltReference(_db, iid);
            }
            RemoveItemsFromContracts(_db, idSet);
            PurgeCreditLedgerForReset(Guid.Empty, idSet);
            if (_replayingWal)
                RecordReplayedEntityPrune(Guid.Empty, boatIndex != 0 ? new[] { boatIndex } : null,
                    vesselId != Guid.Empty ? new[] { vesselId } : null, idSet);
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        // ------------------------------------------------------------------
        // Stage 5: AdminHouse (CrewMutationSubOp = 44)
        // ------------------------------------------------------------------

        internal void CommitAdminHouse(
            string operationId,
            string fingerprint,
            long nowUtcMs,
            ushort houseSceneIndex,
            bool unclaim,
            Guid targetCrewId,
            Guid targetBuyerPlayerId)
        {
            lock (_txLock)
            {
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write(houseSceneIndex);
                    w.Write(unclaim);
                    w.Write(targetCrewId.ToByteArray());
                    w.Write(targetBuyerPlayerId.ToByteArray());
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminHouse, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminHouse(reader);
                });
            }
        }

        private void ApplyAdminHouse(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            br.ReadInt64(); // now
            ushort sceneIndex = br.ReadUInt16();
            bool unclaim = br.ReadBoolean();
            var targetCrewId = new Guid(br.ReadBytes(16));
            var targetBuyerId = new Guid(br.ReadBytes(16));

            if (FindAdminReceipt(_db, operation) != null) return;

            if (unclaim || targetCrewId == Guid.Empty)
            {
                _db.OwnedHouses.Remove(sceneIndex);
                _db.OwnedHouseOriginalBuyers.Remove(sceneIndex);
            }
            else if (_db.Crews.ContainsKey(targetCrewId))
            {
                _db.OwnedHouses[sceneIndex] = targetCrewId;
                if (targetBuyerId != Guid.Empty)
                    _db.OwnedHouseOriginalBuyers[sceneIndex] = targetBuyerId;
                else
                    _db.OwnedHouseOriginalBuyers.Remove(sceneIndex);
            }
            _db.PersistHousesSidecar();
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        // ------------------------------------------------------------------
        // AdminPlayerEvacuateToVessel (68) and legacy AdminPlayerEvacuate (45)
        // ------------------------------------------------------------------

        internal void CommitAdminPlayerEvacuateToVessel(string operation, string fingerprint, long now,
            Guid playerId, Guid vesselId, ushort boatIndex, Vector3 hullLocalPos, Quaternion hullLocalRot)
        {
            lock (_txLock)
            {
                if (FindAdminReceipt(_db, operation) != null) return;
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operation);
                    w.Write(fingerprint);
                    w.Write(now);
                    w.Write(playerId.ToByteArray());
                    w.Write(vesselId.ToByteArray());
                    w.Write(boatIndex);
                    w.Write(hullLocalPos.x); w.Write(hullLocalPos.y); w.Write(hullLocalPos.z);
                    w.Write(hullLocalRot.x); w.Write(hullLocalRot.y); w.Write(hullLocalRot.z); w.Write(hullLocalRot.w);
                });
                CommitCrewMutation(playerId, CrewMutationSubOp.AdminPlayerEvacuateToVessel, now, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminPlayerEvacuateToVessel(reader);
                });
            }
        }

        private void ApplyAdminPlayerEvacuateToVessel(BinaryReader reader)
        {
            string operation = reader.ReadString();
            string fingerprint = reader.ReadString();
            reader.ReadInt64();
            var playerId = new Guid(reader.ReadBytes(16));
            var vesselId = new Guid(reader.ReadBytes(16));
            ushort boatIndex = reader.ReadUInt16();
            var pos = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var rot = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            if (FindAdminReceipt(_db, operation) != null) return;
            var player = _db.Players[playerId];
            player.SupportKind = SupportAnchorKind.Vessel;
            player.SupportVesselId = vesselId;
            player.SupportBoatIndex = boatIndex;
            player.SupportPos = pos;
            player.SupportRot = WorldPortCatalog.NormalizeOrIdentity(rot);
            player.IsSleeping = false;
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        internal void CommitAdminPlayerEvacuate(
            string operationId,
            string fingerprint,
            long nowUtcMs,
            Guid playerId,
            short portIndex,
            string sceneKey,
            Vector3 shorePos)
        {
            lock (_txLock)
            {
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write(playerId.ToByteArray());
                    w.Write(portIndex);
                    w.Write(sceneKey ?? "AlAnkh");
                    w.Write(shorePos.x); w.Write(shorePos.y); w.Write(shorePos.z);
                });
                CommitCrewMutation(playerId, CrewMutationSubOp.AdminPlayerEvacuate, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminPlayerEvacuate(reader);
                });
            }
        }

        private void ApplyAdminPlayerEvacuate(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            br.ReadInt64(); // now
            var playerId = new Guid(br.ReadBytes(16));
            short portIndex = br.ReadInt16();
            string sceneKey = br.ReadString();
            var shorePos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

            if (FindAdminReceipt(_db, operation) != null) return;

            if (_db.Players.TryGetValue(playerId, out PlayerRecord pr) && pr != null)
            {
                pr.SupportKind = SupportAnchorKind.Shore;
                pr.SupportVesselId = Guid.Empty;
                pr.SupportBoatIndex = 0;
                pr.SupportPos = shorePos;
                pr.SupportRot = Quaternion.identity;
                if (!string.IsNullOrEmpty(sceneKey)) pr.SupportSceneKey = sceneKey;
                if (portIndex >= 0) pr.LastVisitedPort = portIndex;
            }
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        // ------------------------------------------------------------------
        // Stage 5: AdminPlayerPurge (CrewMutationSubOp = 46)
        // ------------------------------------------------------------------

        internal void CommitAdminPlayerPurge(
            string operationId,
            string fingerprint,
            long nowUtcMs,
            Guid playerId,
            IList<Guid> purgeVessels,
            IList<Guid> unclaimVessels,
            IList<uint> tombstoneItems)
        {
            lock (_txLock)
            {
                if (HostCrewRecord.Read(_db)?.OwnerPlayerId == playerId)
                    throw new InvalidOperationException("The original host crew owner cannot be purged.");
                Guid disbandedCrewId = Guid.Empty;
                if (_db.Players.TryGetValue(playerId, out PlayerRecord targetPr) && targetPr != null &&
                    _db.Crews.TryGetValue(targetPr.CrewId, out CrewRecord targetCrew) && targetCrew != null && !targetCrew.IsGlobalSingleCrew)
                {
                    bool hasOther = false;
                    for (int i = 0; i < targetCrew.MemberPlayerIds.Count; i++)
                        if (targetCrew.MemberPlayerIds[i] != playerId) { hasOther = true; break; }
                    if (!hasOther) disbandedCrewId = targetCrew.CrewId;
                }
                if (RentalWal.HasActiveLease(_db, playerId, disbandedCrewId))
                    throw new InvalidOperationException("Return the rented vessel before purging this profile.");
                int pvCount = AdminCount(purgeVessels?.Count ?? 0, MaxAdminPurgeVessels, "AdminPlayerPurge purgeVessels");
                int uvCount = AdminCount(unclaimVessels?.Count ?? 0, MaxAdminPurgeVessels, "AdminPlayerPurge unclaimVessels");
                int tiCount = AdminCount(tombstoneItems?.Count ?? 0, MaxAdminPurgeItems, "AdminPlayerPurge tombstoneItems");
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write(playerId.ToByteArray());
                    w.Write(pvCount);
                    for (int i = 0; i < pvCount; i++) w.Write(purgeVessels[i].ToByteArray());
                    w.Write(uvCount);
                    for (int i = 0; i < uvCount; i++) w.Write(unclaimVessels[i].ToByteArray());
                    w.Write(tiCount);
                    for (int i = 0; i < tiCount; i++) w.Write(tombstoneItems[i]);
                });
                CommitCrewMutation(playerId, CrewMutationSubOp.AdminPlayerPurge, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminPlayerPurge(reader);
                });
            }
        }

        private void ApplyAdminPlayerPurge(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            long now = br.ReadInt64();
            var playerId = new Guid(br.ReadBytes(16));
            int pvCount = AdminCount(br.ReadInt32(), MaxAdminPurgeVessels, "AdminPlayerPurge purgeVessels");
            var purgeVessels = new Guid[pvCount];
            for (int i = 0; i < pvCount; i++) purgeVessels[i] = new Guid(br.ReadBytes(16));
            int uvCount = AdminCount(br.ReadInt32(), MaxAdminPurgeVessels, "AdminPlayerPurge unclaimVessels");
            var unclaimVessels = new Guid[uvCount];
            for (int i = 0; i < uvCount; i++) unclaimVessels[i] = new Guid(br.ReadBytes(16));
            int tiCount = AdminCount(br.ReadInt32(), MaxAdminPurgeItems, "AdminPlayerPurge tombstoneItems");
            var tombstoneItems = new uint[tiCount];
            for (int i = 0; i < tiCount; i++) tombstoneItems[i] = br.ReadUInt32();

            if (FindAdminReceipt(_db, operation) != null) return;

            _db.ReleaseDisconnectedPlayerHands(playerId);
            // The new character is entitled to its one-time belt scrolls again.
            WorldContentStarterBeltLedger.ForgetIssued(_db, playerId);

            // Remove purged clone vessels.
            var removedBoats = new HashSet<ushort>();
            for (int i = 0; i < pvCount; i++)
            {
                Guid vid = purgeVessels[i];
                if (_db.Vessels.TryGetValue(vid, out VesselRecord vr) && vr != null)
                {
                    removedBoats.Add(vr.BoatIndex);
                    if (_db.VesselByBoatIndex.TryGetValue(vr.BoatIndex, out Guid mapped) && mapped == vid)
                        _db.VesselByBoatIndex.Remove(vr.BoatIndex);
                    _db.Vessels.Remove(vid);
                }
                foreach (CrewRecord c in _db.Crews.Values) c?.OwnedVesselIds.Remove(vid);
            }
            if (removedBoats.Count > 0)
            {
                foreach (VesselRecord surviving in _db.Vessels.Values)
                {
                    if (surviving?.Moorings != null &&
                        surviving.Moorings.RemoveAll(m => m != null && m.IsVesselTarget && removedBoats.Contains(m.TargetBoatIndex)) > 0)
                        surviving.Generation++;
                }
            }

            // Unclaim remaining vessels (scene hulls or vessels kept alive).
            for (int i = 0; i < uvCount; i++)
            {
                Guid vid = unclaimVessels[i];
                if (_db.Vessels.TryGetValue(vid, out VesselRecord vr) && vr != null)
                {
                    vr.OwnerCrewId = Guid.Empty;
                    vr.OriginalOwnerPlayerId = Guid.Empty;
                    vr.ActiveYardVisitId = Guid.Empty;
                    vr.PrivateControls = false;
                }
                foreach (CrewRecord c in _db.Crews.Values) c?.OwnedVesselIds.Remove(vid);
            }

            foreach (VesselRecord surviving in _db.Vessels.Values)
            {
                if (surviving != null && surviving.OriginalOwnerPlayerId == playerId)
                {
                    surviving.OriginalOwnerPlayerId = Guid.Empty;
                    surviving.PrivateControls = false;
                }
            }

            // Clean PendingJoinRequests across all crews.
            foreach (CrewRecord c in _db.Crews.Values)
                c?.PendingJoinRequests?.RemoveAll(id => id == playerId);

            // Clean OwnedHouseOriginalBuyers.
            if (_db.OwnedHouseOriginalBuyers.Count > 0)
            {
                List<ushort> keys = null;
                foreach (var kv in _db.OwnedHouseOriginalBuyers)
                    if (kv.Value == playerId) (keys ?? (keys = new List<ushort>())).Add(kv.Key);
                if (keys != null)
                {
                    for (int i = 0; i < keys.Count; i++) _db.OwnedHouseOriginalBuyers.Remove(keys[i]);
                    _db.PersistHousesSidecar();
                }
            }

            // Remove player from crew and disband empty non-global crew.
            CrewRecord oldCrew = null;
            bool oldCrewRemoved = false;
            if (_db.Players.TryGetValue(playerId, out PlayerRecord target) && target != null)
            {
                if (_db.Crews.TryGetValue(target.CrewId, out oldCrew) && oldCrew != null)
                {
                    oldCrew.MemberPlayerIds.Remove(playerId);
                    if (oldCrew.MemberPlayerIds.Count == 0)
                    {
                        if (!oldCrew.IsGlobalSingleCrew)
                        {
                            _db.Crews.Remove(oldCrew.CrewId);
                            RemoveCrewFreightSidecars(oldCrew.CrewId, oldCrew);
                            ReleaseOwnedHousesForCrew(oldCrew.CrewId);
                            oldCrewRemoved = true;
                        }
                        else
                        {
                            oldCrew.LeaderPlayerId = Guid.Empty;
                            bool treasuryEmpty = (oldCrew.Treasury[0] | oldCrew.Treasury[1] | oldCrew.Treasury[2] | oldCrew.Treasury[3]) == 0;
                            if (oldCrew.OwnedVesselIds.Count == 0 && treasuryEmpty)
                                oldCrew.StarterGrantClaimed = false;
                        }
                    }
                    else if (oldCrew.LeaderPlayerId == playerId)
                    {
                        oldCrew.LeaderPlayerId = oldCrew.MemberPlayerIds[0];
                    }
                }
                _db.Players.Remove(playerId);
            }

            // Clean contracts belonging to the disbanded crew or solo player.
            if (_db.Contracts.Count > 0)
            {
                var removeContracts = new List<Guid>();
                foreach (var kv in _db.Contracts)
                {
                    ContractRecord cr = kv.Value;
                    if (cr == null) continue;
                    if ((oldCrewRemoved && oldCrew != null && cr.CrewId == oldCrew.CrewId) ||
                        (cr.OwnerPlayerId == playerId && !cr.IsCrewContract))
                    {
                        removeContracts.Add(kv.Key);
                    }
                }
                for (int i = 0; i < removeContracts.Count; i++)
                {
                    Guid cid = removeContracts[i];
                    _db.Contracts.Remove(cid);
                    if (oldCrew != null && !oldCrewRemoved)
                        oldCrew.ActiveContracts.Remove(cid);
                }
            }

            // Tombstone all specified items (NEVER raw Database.Items.Remove).
            var tombSet = new HashSet<uint>(tombstoneItems);
            for (int i = 0; i < tiCount; i++)
            {
                uint iid = tombstoneItems[i];
                if (_db.Items.TryGetValue(iid, out ItemRecord item) && item != null)
                    TombstoneItemRecord(item, "AdminPlayerPurged", now);
                ClearBeltReference(_db, iid);
            }
            RemoveItemsFromContracts(_db, tombSet);
            PurgeCreditLedgerForReset(playerId, tombSet);

            // Clear dangling Personal owner pointers on surviving items owned by purged player.
            foreach (ItemRecord survivingItem in _db.Items.Values)
            {
                if (survivingItem == null || survivingItem.Placement == ItemPlacementKind.Tombstone) continue;
                if (survivingItem.OwnerPlayerId == playerId)
                {
                    survivingItem.OwnerPlayerId = Guid.Empty;
                    if (survivingItem.AccessMode == ItemAccessMode.Personal)
                        survivingItem.AccessMode = ItemAccessMode.Public;
                    survivingItem.LifecycleRevision++;
                }
            }

            if (_replayingWal)
                RecordReplayedEntityPrune(playerId, removedBoats, purgeVessels, tombSet);
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        // ------------------------------------------------------------------
        // Stage 5: AdminVesselTransfer (CrewMutationSubOp = 47)
        // ------------------------------------------------------------------

        internal void CommitAdminVesselTransfer(
            string operationId,
            string fingerprint,
            long nowUtcMs,
            Guid vesselId,
            Guid targetCrewId,
            Guid newOrigOwner,
            Guid oldCrewId,
            Guid fallbackVesselId,
            Vector3 shoreFallback)
        {
            lock (_txLock)
            {
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write(vesselId.ToByteArray());
                    w.Write(targetCrewId.ToByteArray());
                    w.Write(newOrigOwner.ToByteArray());
                    w.Write(oldCrewId.ToByteArray());
                    w.Write(fallbackVesselId.ToByteArray());
                    w.Write(shoreFallback.x); w.Write(shoreFallback.y); w.Write(shoreFallback.z);
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminVesselTransfer, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminVesselTransfer(reader);
                });
            }
        }

        private void ApplyAdminVesselTransfer(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            br.ReadInt64(); // now
            var vesselId = new Guid(br.ReadBytes(16));
            var targetCrewId = new Guid(br.ReadBytes(16));
            var newOrigOwner = new Guid(br.ReadBytes(16));
            var oldCrewId = new Guid(br.ReadBytes(16));
            var fallbackVesselId = new Guid(br.ReadBytes(16));
            var shoreFallback = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

            if (FindAdminReceipt(_db, operation) != null) return;

            // If no fallback vessel exists for displaced offline players of oldCrew, safely anchor them on shoreFallback!
            if (fallbackVesselId == Guid.Empty && oldCrewId != Guid.Empty && oldCrewId != targetCrewId)
            {
                foreach (var p in _db.Players.Values)
                {
                    if (p == null || p.SupportKind != SupportAnchorKind.Vessel || p.SupportVesselId != vesselId || p.CrewId != oldCrewId)
                        continue;
                    p.SupportKind = SupportAnchorKind.Shore;
                    p.SupportVesselId = Guid.Empty;
                    p.SupportBoatIndex = 0;
                    p.SupportPos = shoreFallback;
                    p.SupportRot = Quaternion.identity;
                    if (WorldPortCatalog.FindNearestPort(shoreFallback, out var port, out _))
                        p.SupportSceneKey = port.Region == 1 ? "Emerald" : port.Region == 2 ? "Aestrin" : "AlAnkh";
                }
            }

            ApplyTransferVesselToCrew(vesselId, targetCrewId, newOrigOwner, oldCrewId, fallbackVesselId);
            if (_db.Vessels.TryGetValue(vesselId, out VesselRecord vr) && vr != null)
            {
                vr.Generation++;
                vr.AdminOperation = operation;
            }
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        // ------------------------------------------------------------------
        // AdminVesselAccess (CrewMutationSubOp = 69)
        // ------------------------------------------------------------------

        internal void CommitAdminVesselAccess(string operationId, string fingerprint, long nowUtcMs, Guid vesselId, bool restricted)
        {
            lock (_txLock)
            {
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write((byte)1); // record version
                    w.Write(vesselId.ToByteArray());
                    w.Write(restricted);
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminVesselAccess, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminVesselAccess(reader);
                });
            }
        }

        private void ApplyAdminVesselAccess(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            br.ReadInt64(); // now
            if (br.ReadByte() != 1) throw new InvalidDataException("Unknown AdminVesselAccess record version.");
            var vesselId = new Guid(br.ReadBytes(16));
            bool restricted = br.ReadBoolean();
            if (FindAdminReceipt(_db, operation) != null) return;
            if (_db.Vessels.TryGetValue(vesselId, out VesselRecord vessel)) vessel.PrivateControls = restricted;
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        // ------------------------------------------------------------------
        // Durable WAL receipt for multi-step / memory-backed admin operations
        // (SweepAdmin, BatchAdmin, DiceAdmin) — Review Cycle 1 P1 fix.
        // ------------------------------------------------------------------

        internal void CommitAdminReceiptOnly(string operationId, string fingerprint, long nowUtcMs)
        {
            if (string.IsNullOrEmpty(operationId)) return;
            lock (_txLock)
            {
                if (FindAdminReceipt(_db, operationId) != null) return;
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId);
                    w.Write(fingerprint ?? "");
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminReceipt, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminReceipt(reader);
                });
            }
        }

        private void ApplyAdminReceipt(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            if (FindAdminReceipt(_db, operation) != null) return;
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        // ------------------------------------------------------------------
        // Shared helpers
        // ------------------------------------------------------------------

        private static void TombstoneItemRecord(ItemRecord item, string reason, long nowUtcMs)
        {
            item.Placement = ItemPlacementKind.Tombstone;
            item.TombstoneReason = string.IsNullOrEmpty(reason) ? "AdminDeleted" : reason;
            item.VesselId = Guid.Empty;
            item.ParentItemId = 0u;
            item.HolderPlayerId = Guid.Empty;
            item.CargoCarrierOwnerPlayerId = Guid.Empty;
            item.SlotKey = 0;
            item.SceneKey = "";
            item.ItemRevision++;
            item.LifecycleRevision++;
            item.LastTickUtcMs = nowUtcMs;
        }

        private static void ClearBeltReference(WorldDatabase db, uint itemId)
        {
            if (db == null || itemId == 0u) return;
            foreach (PlayerRecord p in db.Players.Values)
            {
                if (p?.BeltItemIds == null) continue;
                for (int i = 0; i < p.BeltItemIds.Length; i++)
                {
                    if (p.BeltItemIds[i] == itemId)
                        p.BeltItemIds[i] = 0u;
                }
            }
        }

        private static void RemoveItemsFromContracts(WorldDatabase db, HashSet<uint> itemIds)
        {
            if (db == null || itemIds == null || itemIds.Count == 0) return;
            foreach (ContractRecord c in db.Contracts.Values)
            {
                if (c?.CargoItemIds == null || c.CargoItemIds.Count == 0) continue;
                c.CargoItemIds.RemoveAll(id => itemIds.Contains(id));
            }
        }
    }
}
