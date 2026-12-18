namespace SailwindCoop.Net
{
    // A held projection uses the existing hull-local SpawnObject format, not the
    // IsSnapshot + IsBaselineItem combination reserved for body-local world restores.
    internal static class PublicHandSnapshot
    {
        internal static bool IsSnapshot(SpawnObjectMsg spawn) =>
            spawn != null && spawn.Kind == (byte)NetObjKind.Item &&
            spawn.IsSnapshot && !spawn.IsBaselineItem && spawn.InstanceId > 0 && spawn.PrefabIndex > 0 &&
            spawn.HolderNetId != 0 && spawn.Sold && spawn.CrateId == 0 &&
            spawn.CargoPort < 0 && spawn.InventorySlot < 0 && !spawn.Attached;

        // A reliable public identity may describe a pose the observer's state gate has
        // already accepted. Restore only presentation, never roll the gate backwards.
        internal static ItemStateMsg CommittedObserverPose(ItemStateMsg snapshot, ItemStateMsg previous,
            uint holder, int slot, uint revision, long poseTick)
        {
            if (holder == 0 || slot >= 0 || holder != snapshot.HolderNetId || revision != snapshot.Revision) return null;
            if (poseTick == snapshot.SampleTick) return snapshot;
            return poseTick > snapshot.SampleTick && previous != null && previous.SampleTick == poseTick &&
                previous.Revision == revision && previous.HolderNetId == holder && previous.InventorySlot < 0 &&
                previous.Sold && !previous.Attached && previous.CrateId == 0 && previous.CargoPort < 0 &&
                previous.Frame == snapshot.Frame && (previous.Frame != CoordFrame.Boat || previous.BoatIndex == snapshot.BoatIndex)
                ? previous : null;
        }
    }
}
