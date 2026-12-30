using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // For this mod only, a direct hand is the item's scope; it must not fall through
        // to the boat or shore even when the hand is temporarily unready to author.
        internal bool TryGalleyHandAuthority(uint id, ClientItemLedger ledger, out bool own)
        {
            own = false;
            if (id == 0 || id >= int.MaxValue || !_byInstanceId.TryGetValue((int)id, out var e) || e.Item == null)
                return false;

            uint actor = SessionGateway.LocalNetId();
            if (e.HolderNetId != 0)
            {
                // In particular, a remote holder wins over a stale local pointer.
                own = e.HolderNetId == actor && ledger != null && !ledger.IsTombstoned(id);
                return true;
            }

            // Unlike a guest pickup, the simulator represents its own hand in the native pointer,
            // not HolderNetId. BuildStateInto publishes that identity without rewriting the entry.
            if (!IsHostSession || !NativeSoupSlice.IsPot(e.PrefabIndex) || e.Item.GetType() != typeof(ShipItemSoup) ||
                !LocalHand(e.Item)) return false;

            if (actor == 0 || ledger == null || ledger.IsTombstoned(id) ||
                !_byItem.TryGetValue(e.Item, out var current) || !ReferenceEquals(e, current) ||
                e.InventorySlot >= 0 || IsBeltProjectionPending((int)id) || PersonalInventorySlotOf(e.Item) >= 0 ||
                CrateIdOf(e) != 0 || CargoPortOf(e.Item) >= 0)
                return true;

            // Read only: publishing a snapshot here could recurse through Vittles recipe capture.
            // FlushSoupFrames separately orders the reliable hand before requesting the exact recipe.
            if (TryNativeConsumptionIdentity(e.Item, out uint hand, out uint revision, out _, publishLeaderHand: false) &&
                hand == id && revision != 0)
                own = ledger.TryGet(id, out var row) && row.Revision != 0
                    ? revision >= row.Revision : _hostIds.Contains((int)id);
            return true;
        }
    }
}
