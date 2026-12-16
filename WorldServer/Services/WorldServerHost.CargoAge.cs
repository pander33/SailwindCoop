using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private const float StorageAudienceMeters = 4500f;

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
                peer => SendCargoAge(peer, change), includeJoiningPeers: true);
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
                int since = item.CargoStorageLastCountedDay > 0 ?
                    item.CargoStorageLastCountedDay : Math.Max(1, previousDay);
                item.CargoStorageLastCountedDay = Math.Max(since, Database.GameDay);
                long elapsed = (long)item.CargoStorageLastCountedDay - since;
                int age = (int)Math.Min(int.MaxValue, Math.Max(0, item.DaysInStorage) + elapsed);
                if (age == item.DaysInStorage) continue;
                item.DaysInStorage = age;
                changed = true;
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
            if (!peer.SupportsCargoStorageAge ||
                (peer.Stage != PeerJoinStage.Playing && peer.Stage != PeerJoinStage.LoadingBootstrap &&
                 peer.Stage != PeerJoinStage.WaitingCatchUpAck)) return;
            Vector3 center = peer.Routing.RealPos;
            if (!IsReasonablePos(center)) return;
            var rows = new List<CargoStorageAgeMsg.Row>();
            foreach (var item in stored ?? Database.Items.Values)
            {
                int carrier = CargoCarrierIndex(item);
                if (carrier < 0 || item.ItemId == 0 || item.ItemId > int.MaxValue || item.PrefabIndex <= 0 ||
                    !TryGetCargoCarrierShoreAnchor(item, out var pos)) continue;
                float dx = pos.x - center.x, dz = pos.z - center.z;
                if (dx * dx + dz * dz > StorageAudienceMeters * StorageAudienceMeters) continue;
                rows.Add(CargoAgeRow(item, carrier));
                if (rows.Count != CargoStorageAgeMsg.Limit) continue;
                SendCargoAge(peer, new CargoStorageAgeMsg { Rows = rows.ToArray() });
                rows.Clear();
            }
            if (rows.Count != 0) SendCargoAge(peer, new CargoStorageAgeMsg { Rows = rows.ToArray() });
        }

        private void SendCargoAge(WorldClientSession peer, CargoStorageAgeMsg message)
        {
            if (peer.SupportsCargoStorageAge)
                SendItemMessageToPeer(peer, message, null);
        }
    }
}
