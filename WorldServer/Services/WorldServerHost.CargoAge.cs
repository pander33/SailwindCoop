using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Session-local projection of the current routing audience, never a persisted history.
    internal sealed class CargoAgeAudienceCursor
    {
        internal readonly Dictionary<int, CargoStorageAgeMsg.Row> Known = new Dictionary<int, CargoStorageAgeMsg.Row>();
        internal Vector3 Viewer;
        internal bool HasViewer;
        internal uint GridVersion;
    }

    public sealed partial class WorldServerHost
    {
        private const float StorageAudienceMeters = 4500f;
        // Keeping an already-sent row just beyond the entry radius prevents boundary oscillation.
        private const float CargoAgeRetainMeters = StorageAudienceMeters + 100f;
        private Dictionary<long, List<uint>> _cargoAgeRouteGrid;
        private uint _cargoAgeRouteGridVersion;

        // Native cart IDs are not market IDs. Count only standalone canonical
        // carrier placements, not house slots, belts or children of containers.
        internal static int CargoCarrierIndex(ItemRecord item)
        {
            return item != null && item.ItemId != 0 && item.Placement == ItemPlacementKind.WorldShore && item.ParentItemId == 0 &&
                item.HolderPlayerId == Guid.Empty && item.VesselId == Guid.Empty &&
                TryExtractCargoInventorySlot(item.SceneKey, out int slot) && slot >= 100 &&
                string.Equals(item.SceneKey, VanillaSaveImporter.EncodeItemMetadataKey(0, slot), StringComparison.Ordinal)
                ? slot - 100 : -1;
        }

        private void CommitCargoStorageAge(ItemRecord item, int previousCarrier, Vector3 previousCarrierPos)
        {
            int carrier = CargoCarrierIndex(item);
            if (carrier == previousCarrier)
            {
                if (carrier >= 0) item.DaysInStorage = Math.Max(0, item.DaysInStorage);
                return;
            }
            item.DaysInStorage = 0;
            item.CargoStorageLastCountedDay = carrier >= 0 ? Math.Max(1, Database.GameDay) : 0;
            item.CargoStorageStayRevision = Math.Max(1u, item.ItemRevision);
            Vector3 pos = carrier < 0 ? previousCarrierPos : item.LocalPos;
            if (carrier >= 0 && !TryGetCargoCarrierShoreAnchor(item, out pos)) return;
            if (pos == Vector3.zero || !IsReasonablePos(pos)) return;
            var change = new CargoStorageAgeMsg { Rows = new[] { CargoAgeRow(item, carrier) } };
            Replication.SendWithinHorizontalRadius(pos, StorageAudienceMeters,
                peer => { if (carrier < 0 || CargoCarrierOwnership.IsVisibleTo(item, peer.PlayerId)) SendCargoAge(peer, change); },
                includeJoiningPeers: true);
        }

        internal void AdvanceCargoStorageAge(int previousDay)
        {
            if (Database.GameDay == previousDay) return;
            bool changed = false;
            var stored = new List<ItemRecord>();
            foreach (var item in Database.Items.Values)
            {
                if (CargoCarrierIndex(item) < 0) continue;
                stored.Add(item);
                // Imported/pre-adapter rows already have an accrued age. The
                // previous calendar day is their first high-water mark.
                changed |= CargoStorageCalendar.AdvanceAge(item, previousDay, Database.GameDay);
            }
            if (changed)
                foreach (var peer in _sessionsByNetId.Values) SendCargoAgeBaseline(peer, stored);
        }

        private static CargoStorageAgeMsg.Row CargoAgeRow(ItemRecord item, int carrier)
        {
            // Imported and checkpointed records have no live stream history.
            // Seed their first snapshot; only a carrier transition restamps it.
            if (item.CargoStorageStayRevision == 0) item.CargoStorageStayRevision = Math.Max(1u, item.ItemRevision);
            return new CargoStorageAgeMsg.Row { ItemId = (int)item.ItemId, PrefabIndex = item.PrefabIndex,
                Carrier = carrier, Days = Math.Max(0, item.DaysInStorage), Revision = item.CargoStorageStayRevision };
        }

        private void SendCargoAgeBaseline(WorldClientSession peer, IEnumerable<ItemRecord> stored = null)
        {
            if (!CargoAgePeerReceives(peer)) return;
            Vector3 center = peer.Routing.RealPos;
            if (!IsReasonablePos(center)) return;
            var rows = new List<CargoStorageAgeMsg.Row>();
            foreach (var item in stored ?? Database.Items.Values)
            {
                if (!TryCargoAgeRouteAnchor(item, out int carrier, out var pos) ||
                    !CargoCarrierOwnership.IsVisibleTo(item, peer.PlayerId) ||
                    !WithinCargoAgeAudience(pos, center, StorageAudienceMeters)) continue;
                rows.Add(CargoAgeRow(item, carrier));
                if (rows.Count != CargoStorageAgeMsg.Limit) continue;
                SendCargoAge(peer, new CargoStorageAgeMsg { Rows = rows.ToArray() });
                rows.Clear();
            }
            if (rows.Count != 0) SendCargoAge(peer, new CargoStorageAgeMsg { Rows = rows.ToArray() });
        }

        private static bool CargoAgePeerReceives(WorldClientSession peer) =>
            peer.SupportsCargoStorageAge && (peer.Stage == PeerJoinStage.Playing ||
                peer.Stage == PeerJoinStage.LoadingBootstrap || peer.Stage == PeerJoinStage.WaitingCatchUpAck);

        private static bool WithinCargoAgeAudience(Vector3 pos, Vector3 viewer, float radius)
        {
            float dx = pos.x - viewer.x, dz = pos.z - viewer.z;
            return dx * dx + dz * dz <= radius * radius;
        }

        private static bool TryCargoAgeRouteAnchor(ItemRecord item, out int carrier, out Vector3 pos)
        {
            pos = default;
            carrier = CargoCarrierIndex(item);
            return carrier >= 0 && item.ItemId <= int.MaxValue && item.PrefabIndex > 0 &&
                TryGetCargoCarrierShoreAnchor(item, out pos);
        }

        private static int CargoAgeCell(float value) => (int)Math.Floor(value / CargoAgeRetainMeters);

        // Re-use the existing shore-hydration scan. Do not schedule another
        // world-wide item traversal just because a viewer sailed across a cell.
        private void BeginCargoAgeRouteGrid()
        {
            _cargoAgeRouteGrid = null;
            foreach (var session in _sessionsByNetId.Values)
            {
                if (session.Stage != PeerJoinStage.Playing || !session.SupportsCargoStorageAge) continue;
                _cargoAgeRouteGrid = new Dictionary<long, List<uint>>();
                break;
            }
            unchecked { _cargoAgeRouteGridVersion++; }
        }

        private void IndexCargoAgeRouteItem(ItemRecord item)
        {
            if (_cargoAgeRouteGrid == null || !TryCargoAgeRouteAnchor(item, out _, out var pos)) return;
            long key = HydrationCellKey(CargoAgeCell(pos.x), CargoAgeCell(pos.z));
            if (!_cargoAgeRouteGrid.TryGetValue(key, out var ids))
                _cargoAgeRouteGrid[key] = ids = new List<uint>();
            ids.Add(item.ItemId);
        }

        private static bool SameCargoAgeProjection(CargoStorageAgeMsg.Row a, CargoStorageAgeMsg.Row b) =>
            a.PrefabIndex == b.PrefabIndex && a.Carrier == b.Carrier && a.Days == b.Days && a.Revision == b.Revision;

        private void PumpCargoAgeRouting()
        {
            if (_cargoAgeRouteGrid == null) return;
            bool activeViewer = false;
            foreach (var peer in _sessionsByNetId.Values)
            {
                if (peer.Stage != PeerJoinStage.Playing || !peer.SupportsCargoStorageAge) continue;
                activeViewer = true;
                Vector3 viewer = peer.Routing.RealPos;
                if (!IsReasonablePos(viewer)) continue;
                var cursor = peer.CargoAgeAudience ??= new CargoAgeAudienceCursor();
                if (cursor.HasViewer && cursor.GridVersion == _cargoAgeRouteGridVersion &&
                    cursor.Viewer.x == viewer.x && cursor.Viewer.z == viewer.z) continue;
                cursor.HasViewer = true;
                cursor.Viewer = viewer;
                cursor.GridVersion = _cargoAgeRouteGridVersion;

                // Only retain rows in the current audience (plus hysteresis).
                // Check the database, not the cached cell, so withdrawals and
                // record replacements can never replay a stale carrier stay.
                List<int> departed = null;
                foreach (var pair in cursor.Known)
                {
                    if (Database.Items.TryGetValue((uint)pair.Key, out var item) &&
                        TryCargoAgeRouteAnchor(item, out _, out var pos) &&
                        CargoCarrierOwnership.IsVisibleTo(item, peer.PlayerId) &&
                        WithinCargoAgeAudience(pos, viewer, CargoAgeRetainMeters)) continue;
                    (departed ??= new List<int>()).Add(pair.Key);
                }
                if (departed != null)
                    foreach (int id in departed) cursor.Known.Remove(id);

                List<CargoStorageAgeMsg.Row> pending = null;
                int x = CargoAgeCell(viewer.x), z = CargoAgeCell(viewer.z);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        if (!_cargoAgeRouteGrid.TryGetValue(HydrationCellKey(x + dx, z + dz), out var ids)) continue;
                        foreach (uint id in ids)
                        {
                            if (!Database.Items.TryGetValue(id, out var item) ||
                                !TryCargoAgeRouteAnchor(item, out int carrier, out var pos) ||
                                !CargoCarrierOwnership.IsVisibleTo(item, peer.PlayerId) ||
                                !WithinCargoAgeAudience(pos, viewer, StorageAudienceMeters)) continue;
                            var row = CargoAgeRow(item, carrier);
                            if (cursor.Known.TryGetValue(row.ItemId, out var prior) && SameCargoAgeProjection(prior, row)) continue;
                            (pending ??= new List<CargoStorageAgeMsg.Row>(CargoStorageAgeMsg.Limit)).Add(row);
                            if (pending.Count != CargoStorageAgeMsg.Limit) continue;
                            SendCargoAge(peer, new CargoStorageAgeMsg { Rows = pending.ToArray() });
                            pending.Clear();
                        }
                    }
                if (pending != null && pending.Count != 0)
                    SendCargoAge(peer, new CargoStorageAgeMsg { Rows = pending.ToArray() });
            }
            if (!activeViewer) _cargoAgeRouteGrid = null;
        }

        private void SendCargoAge(WorldClientSession peer, CargoStorageAgeMsg message)
        {
            if (!CargoAgePeerReceives(peer)) return;
            SendItemMessageToPeer(peer, message, null);
            // The forced join/refresh/materialization and calendar baselines
            // keep their original reliability. Record those publications too,
            // so the movement sweep will not echo the same projection.
            var known = (peer.CargoAgeAudience ??= new CargoAgeAudienceCursor()).Known;
            foreach (var row in message.Rows)
            {
                if (row.Carrier >= 0 && Database.Items.TryGetValue((uint)row.ItemId, out var item) &&
                    TryCargoAgeRouteAnchor(item, out _, out var pos) &&
                    CargoCarrierOwnership.IsVisibleTo(item, peer.PlayerId) &&
                    IsReasonablePos(peer.Routing.RealPos) &&
                    WithinCargoAgeAudience(pos, peer.Routing.RealPos, CargoAgeRetainMeters))
                    known[row.ItemId] = row;
                else
                    known.Remove(row.ItemId);
            }
        }
    }
}