namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        internal bool TryGetAuthoritativeCargoIdentity(ShipItem item, out uint id, out uint revision)
        {
            id = revision = 0;
            if (item == null || !TrySharedIdentity(item, out int instance, out _) ||
                instance <= 0 || !_byItem.TryGetValue(item, out var entry) || entry.Revision == 0 ||
                entry.HolderNetId != 0 || item.held != null || InPersonalInventory(item) || CrateIdOf(entry) != 0)
                return false;
            id = (uint)instance;
            revision = entry.Revision;
            return true;
        }
    }
}
