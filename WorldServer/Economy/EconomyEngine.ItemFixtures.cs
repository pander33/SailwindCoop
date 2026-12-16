using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        private const byte PluginSetItemNailedAction = 4;
        private const int MaxItemsForFixtureScan = 32768;

        internal bool PluginSetVesselItemNailed(Guid vesselId, uint id, uint expectedRevision, bool nailed, long nowMs,
            out ItemRecord item, out bool changed, out uint revision, out string error)
        {
            item = null;
            changed = false;
            revision = 0;
            error = "Only a loose, non-cargo item on this vessel can be fastened or released.";
            lock (_txLock)
            {
                if (id == 0 || vesselId == Guid.Empty || !_db.Items.TryGetValue(id, out var target) || target == null ||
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

                uint itemRevision = revision + 1;
                uint lifecycleRevision = target.LifecycleRevision + 1;
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.PluginItemMutation, nowMs, bw =>
                {
                    bw.Write(PluginSetItemNailedAction);
                    bw.Write(id);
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

        private void ReadPluginSetItemNailedWal(BinaryReader reader)
        {
            if (reader.BaseStream.Length - reader.BaseStream.Position != 4 + 1 + 4 + 4 + 8)
                throw new InvalidDataException("Invalid PluginSetVesselItemNailed WAL record.");
            ApplyPluginSetVesselItemNailed(reader.ReadUInt32(), reader.ReadBoolean(), reader.ReadUInt32(),
                reader.ReadUInt32(), reader.ReadInt64());
        }
    }
}
