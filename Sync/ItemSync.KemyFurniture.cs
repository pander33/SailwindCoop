namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        internal bool CanRelayKemyAutoLevel(ShipItem item)
        {
            if ((!IsHostSession && !IsClientSession) || item == null || !item.gameObject.activeInHierarchy ||
                !item.nailed || item.held != null || item.itemRigidbodyC?.GetBody() == null ||
                !_byItem.TryGetValue(item, out var entry) || !IsCurrentItemEntry(entry) ||
                entry.HolderNetId != 0 || _pendingClientItems.Contains(item) ||
                CrateIdOf(item) != 0 || CargoPortOf(item) >= 0 || InStove(entry))
                return false;

            // Both versions share the same existing author and ItemState
            // packet. Do not start a prefab lookup that could disconnect a
            // player for attempting this optional visual interaction.
            return IsHostSession || _baselineReady && _hostIds.Contains(entry.InstanceId) && !IsGuestOnlyPrefab(entry.PrefabIndex);
        }
    }
}
