using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        private const byte LegacyPluginSetItemNailedAction = 4, PluginSetItemNailedAction = 5;
        private const int MaxItemsForFixtureScan = 32768;

        internal bool PluginSetVesselItemNailed(Guid vesselId, uint id, uint expectedRevision, bool nailed, long nowMs,
            Func<bool> persistPredecessor, out ItemRecord item, out bool changed, out uint revision, out string error)
        {
            item = null;
            changed = false;
            revision = 0;
            error = "Only a loose, non-cargo item on this vessel can be fastened or released.";
            lock (_txLock)
            {
                if (id == 0 || vesselId == Guid.Empty || BlocksNativeSocketItem(id) ||
                    !_db.Items.TryGetValue(id, out var target) || target == null || target.UnpaidPurchase ||
                    target.VesselId != vesselId || target.Placement != ItemPlacementKind.VesselDeck ||
                    target.ParentItemId != 0 || target.HolderPlayerId != Guid.Empty || target.SlotKey != 0 ||
                    !string.IsNullOrEmpty(target.SceneKey) || target.MissionIndex >= 0 || !target.IsSold)
                    return false;
                revision = target.ItemRevision;
                if (revision == 0 || revision != expectedRevision)
                {
                    error = "The item revision changed.";
                    return false;
                }
                // There is no parent index in WorldDatabase. This discrete capability
                // is not a hot-path batch move; bound the scan and fail safely in large worlds.
                if (_db.Items.Count > MaxItemsForFixtureScan || HasLiveFixtureChildren(id))
                {
                    error = "Item has nested contents or the fixture item limit was reached.";
                    return false;
                }
                item = target;
                if (nailed == target.Nailed)
                {
                    error = "";
                    return true;
                }
                if (revision == uint.MaxValue || target.LifecycleRevision == uint.MaxValue)
                {
                    error = "Item revision limit reached.";
                    return false;
                }

                // Ordinary player placements are checkpoint-driven, not journalled.
                // Persist the precise predecessor before issuing a delta-only WAL.
                if (persistPredecessor?.Invoke() != true)
                {
                    error = "The fixture predecessor could not be saved.";
                    return false;
                }
                uint itemRevision = revision + 1;
                uint lifecycleRevision = target.LifecycleRevision + 1;
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.PluginItemMutation, nowMs, bw =>
                {
                    bw.Write(PluginSetItemNailedAction);
                    bw.Write(id);
                    bw.Write(vesselId.ToByteArray());
                    bw.Write(target.PrefabIndex);
                    bw.Write(nailed);
                    bw.Write(itemRevision);
                    bw.Write(lifecycleRevision);
                    bw.Write(nowMs);
                }, () => ApplyPluginSetVesselItemNailed(id, nailed, itemRevision, lifecycleRevision, nowMs));
                changed = true;
                revision = itemRevision;
                error = "";
                return true;
            }
        }

        private bool HasLiveFixtureChildren(uint id)
        {
            foreach (var child in _db.Items.Values)
                if (child != null && child.ParentItemId == id && child.Placement != ItemPlacementKind.Tombstone)
                    return true;
            return false;
        }

        private void ApplyPluginSetVesselItemNailed(uint id, bool nailed, uint revision, uint lifecycleRevision, long nowMs)
        {
            if (!_db.Items.TryGetValue(id, out var item) || item == null || item.ItemRevision > revision ||
                item.Placement != ItemPlacementKind.VesselDeck)
                return;
            item.Nailed = nailed;
            item.ItemRevision = revision;
            item.LifecycleRevision = lifecycleRevision;
            item.LastTickUtcMs = nowMs;
            item.LastConfirmedKind = SupportAnchorKind.Vessel;
            item.LastConfirmedVesselId = item.VesselId;
            item.LastConfirmedSceneKey = "";
            item.LastConfirmedPos = item.LocalPos;
            item.LastConfirmedRot = item.LocalRot;
        }

        private void ReadPluginSetItemNailedWal(BinaryReader reader, bool legacy)
        {
            if (reader.BaseStream.Length - reader.BaseStream.Position != 4 + (legacy ? 0 : 20) + 1 + 4 + 4 + 8)
                throw new InvalidDataException("Invalid PluginSetVesselItemNailed WAL record.");
            uint id = reader.ReadUInt32();
            Guid vessel = legacy ? Guid.Empty : new Guid(reader.ReadBytes(16));
            int prefab = legacy ? 0 : reader.ReadInt32();
            bool nailed = reader.ReadBoolean();
            uint revision = reader.ReadUInt32(), lifecycle = reader.ReadUInt32();
            long time = reader.ReadInt64();
            if (!_db.Items.TryGetValue(id, out var item) || item == null ||
                item.Placement != ItemPlacementKind.VesselDeck || item.VesselId == Guid.Empty ||
                !legacy && (item.VesselId != vessel || item.PrefabIndex != prefab) ||
                revision <= 1 || lifecycle <= 1 || item.ItemRevision != revision - 1 ||
                item.LifecycleRevision != lifecycle - 1 || item.Nailed == nailed)
                throw new InvalidDataException("The durable vessel fixture predecessor is missing or differs. Restore the matching world backup.");
            ApplyPluginSetVesselItemNailed(id, nailed, revision, lifecycle, time);
        }
    }
}
