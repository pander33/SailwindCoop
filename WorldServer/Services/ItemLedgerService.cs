using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Domain service owning authoritative item queries, access checks, and scoped item lifecycle mutations.
    /// </summary>
    public sealed class ItemDomainService
    {
        private readonly WorldServerHost _host;

        public ItemDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public bool TryGetItem(uint itemId, out ItemRecord item)
        {
            lock (_host.WalTx.SyncRoot)
                return _host.Database.Items.TryGetValue(itemId, out item) && item != null;
        }

        public IReadOnlyList<ItemRecord> GetItemsOnVessel(Guid vesselId)
        {
            lock (_host.WalTx.SyncRoot)
            {
                var list = new List<ItemRecord>();
                foreach (ItemRecord item in _host.Database.Items.Values)
                {
                    if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                    if (item.VesselId == vesselId)
                        list.Add(item);
                }
                return list;
            }
        }

        public bool CanUse(PlayerRecord actor, ItemRecord item)
            => ItemAccessPolicyEngine.CanUse(actor, item);

        public bool CanDeliverCargo(PlayerRecord actor, ItemRecord cargo, int prefabIndex, int portIndex)
        {
            lock (_host.WalTx.SyncRoot)
                return ItemAccessPolicyEngine.CanDeliverCargo(_host.Database, actor, cargo, prefabIndex, portIndex);
        }

        public bool CanSellCargo(PlayerRecord actor, ItemRecord cargo)
        {
            lock (_host.WalTx.SyncRoot)
                return ItemAccessPolicyEngine.CanSellCargo(_host.Database, _host.Economy.OwnershipPolicy, actor, cargo);
        }

        /// <summary>
        /// Single Write Path for spawning an authoritative item with scoped replication
        /// (vessel bubble or parked-vessel restore queue, or horizontal shore radius).
        /// </summary>
        public bool SpawnItem(
            int prefabIndex,
            ItemPlacementKind placement,
            Guid vesselId,
            Vector3 pos,
            Quaternion rot,
            Guid ownerPlayerId,
            Guid ownerCrewId,
            out uint itemId,
            out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(SpawnItem));
            itemId = 0u;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!_host.Economy.PluginSpawnItem(
                prefabIndex,
                placement,
                vesselId,
                pos,
                rot,
                ownerPlayerId,
                ownerCrewId,
                nowMs,
                out ItemRecord spawned,
                out error))
            {
                return false;
            }
            itemId = spawned.ItemId;
            ushort boatIdx = 0;
            VesselRecord targetVessel = null;
            if (spawned.VesselId != Guid.Empty &&
                _host.Database.Vessels.TryGetValue(spawned.VesselId, out VesselRecord vr) &&
                vr != null)
            {
                targetVessel = vr;
                boatIdx = vr.BoatIndex;
            }
            _host.PublishScopedPluginItemSpawn(spawned, targetVessel, new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item,
                IsSnapshot = true,
                IsBaselineItem = true,
                Attached = spawned.Placement == ItemPlacementKind.Fixture,
                CargoPort = -1,
                MissionIndex = spawned.MissionIndex,
                InstanceId = (int)spawned.ItemId,
                PrefabIndex = spawned.PrefabIndex,
                Revision = spawned.ItemRevision,
                Frame = boatIdx != 0 ? CoordFrame.Boat : CoordFrame.World,
                BoatIndex = boatIdx,
                Pos = spawned.LocalPos,
                Rot = spawned.LocalRot,
                Sold = true,
                Health = spawned.Health,
                Amount = spawned.Amount,
            });
            return true;
        }

        public bool DespawnItem(uint itemId, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(DespawnItem));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!_host.Economy.PluginDespawnItem(itemId, nowMs, out error))
                return false;
            _host.PublishItemUpdateExternal(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)itemId });
            return true;
        }

        public bool SetItemOwner(uint itemId, Guid ownerPlayerId, Guid ownerCrewId, ItemAccessMode mode, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(SetItemOwner));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!_host.Economy.PluginSetItemOwner(itemId, ownerPlayerId, ownerCrewId, mode, nowMs, out error))
                return false;
            _host.PublishItemUpdateExternal(new ItemOwnershipMsg
            {
                ItemId = itemId,
                Mode = (byte)mode,
                Owner = mode == ItemAccessMode.Crew ? ownerCrewId : ownerPlayerId,
                MissionIndex = -1,
            });
            return true;
        }
    }
}
