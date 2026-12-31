using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    // The signed direct restore snapshot represents the canonical saved item
    // record. In particular CoordFrame.Boat + snapshot/baseline here denotes
    // saveable BODY-local position and rotation, unlike a leader's live item
    // pose. Bootstrap reconciliation projects that body into the native hull.
    internal static class DirectItemRestoreRecord
    {
        internal static ItemRecord FromSnapshot(SpawnObjectMsg msg, ItemPlacementKind placement)
            => new ItemRecord
            {
                ItemId = (uint)msg.InstanceId, PrefabIndex = msg.PrefabIndex, ItemRevision = msg.Revision,
                Placement = placement, IsSold = msg.Sold,
                ParentItemId = (uint)msg.CrateId, LocalPos = msg.Pos, LocalRot = msg.Rot,
                SceneKey = msg.CargoPort >= 0 ? "inv:" + (100 + msg.CargoPort) : "",
                ExtraValues = msg.Extras, Amount = msg.Amount, Health = msg.Health, Nailed = msg.Nailed, MissionIndex = msg.MissionIndex
            };
    }
}
