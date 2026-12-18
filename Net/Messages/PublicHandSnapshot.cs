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
    }
}
