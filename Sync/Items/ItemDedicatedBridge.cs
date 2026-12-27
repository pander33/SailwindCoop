using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Dedicated-session bridge between <see cref="ClientItemLedger"/>, <see cref="ItemOwnership"/>,
    /// and <see cref="ItemSync"/>. Isolates Dedicated server restore/tombstone/bootstrap seeding rules
    /// without altering legacy P2P item flow.
    /// </summary>
    internal static class ItemDedicatedBridge
    {
        public static void SeedFromBootstrap(ClientItemLedger ledger, JoinBootstrapData bootstrap)
        {
            if (ledger == null || bootstrap == null) return;
            ledger.BeginBootstrap();
            var boatByVesselId = new Dictionary<Guid, ushort>();
            if (bootstrap.Vessels != null)
            {
                for (int i = 0; i < bootstrap.Vessels.Count; i++)
                {
                    VesselRecord v = bootstrap.Vessels[i];
                    if (v != null && v.VesselId != Guid.Empty)
                        boatByVesselId[v.VesselId] = v.BoatIndex;
                }
            }
            if (bootstrap.Items == null) return;
            for (int i = 0; i < bootstrap.Items.Count; i++)
            {
                ItemRecord item = bootstrap.Items[i];
                if (item == null || item.ItemId == 0u) continue;
                if (item.Placement == ItemPlacementKind.Tombstone)
                {
                    if(item.TombstoneReason==AdminQuarantineVault.Hidden)
                    {
                        ledger.SetAdminProjection(item.ItemId,item.ItemRevision,true);
                        if(!ledger.IsAdminHidden(item.ItemId))continue; // a newer release already arrived
                    }
                    ledger.MarkTombstone(item.ItemId, item.ItemRevision);
                    continue;
                }
                ItemOwnership.Seed(item);
                ushort itemBoat = item.VesselId != Guid.Empty && boatByVesselId.TryGetValue(item.VesselId, out ushort bi) ? bi : (ushort)0;
                ledger.TryAcceptSnapshot(item.ItemId, item.ItemRevision, itemBoat, item.ParentItemId, isBaseline: true, explicitRestore: true);
                Guid ownerId = item.AccessMode == ItemAccessMode.Crew ? item.OwnerCrewId : item.OwnerPlayerId;
                ledger.TryUpdateOwnership(item.ItemId, ownerId, (byte)item.AccessMode);
            }
        }

        public static bool IsDedicatedServerRestorePush(SpawnObjectMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            return msg != null &&
                   msg.IsBaselineItem &&
                   msg.IsSnapshot &&
                   ((msg.Frame == CoordFrame.Boat && msg.BoatIndex != 0) || (msg.Frame == CoordFrame.World && msg.BoatIndex == 0)) &&
                   msg.Kind == (byte)NetObjKind.Item &&
                   msg.InstanceId > 0 &&
                   fromPeer != null &&
                   SessionGateway.IsServerPushInDedicated(fromPeer);
        }

        public static bool TryAcceptServerRestore(SpawnObjectMsg msg)
        {
            ClientItemLedger ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if (ledger == null) return true;
            return ledger.TryAcceptSnapshot(
                (uint)msg.InstanceId,
                msg.Revision,
                msg.BoatIndex,
                (uint)Math.Max(0, msg.CrateId),
                isBaseline: true,
                explicitRestore: true);
        }

        public static bool ShouldSuppressTombstonedSpawn(SpawnObjectMsg msg)
        {
            if (!SessionGateway.IsDedicatedPlaying || msg == null || msg.InstanceId <= 0 || msg.IsBaselineItem)
                return false;
            ClientItemLedger ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            return ledger != null && ledger.IsTombstoned((uint)msg.InstanceId);
        }

        public static void RecordDedicatedDespawn(int instanceId)
        {
            if (instanceId > 0 && SessionGateway.IsDedicatedPlaying)
                Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger?.MarkTombstone((uint)instanceId);
        }

        /// <summary>
        /// True when a Dedicated item is live (non-tombstoned) in the server-seeded
        /// <see cref="ClientItemLedger"/>, so a peer leader's empty or partial manifest must not
        /// prune it locally.
        /// </summary>
        public static bool ShouldProtectFromPrune(ClientItemLedger ledger, int instanceId)
            => ledger != null && instanceId > 0 && ledger.IsLive((uint)instanceId);

        public static bool IsAuthoritativeLiveItem(int instanceId)
        {
            if (!SessionGateway.IsDedicatedActive || instanceId <= 0) return false;
            return ShouldProtectFromPrune(Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger, instanceId);
        }
    }
}
