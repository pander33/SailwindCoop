using System.Reflection;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private static FieldInfo _nativeCargoParent;

        internal static bool TryNativeCargoScope(ShipItem item, out int slot, out int parent)
        {
            slot = -1;
            parent = -1;
            if (item == null || item.held != null || item.nailed) return false;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || save.currentCrateId != 0) return false;
            if (_nativeCargoParent == null)
                _nativeCargoParent = AccessTools.DeclaredField(typeof(SaveablePrefab), "parentObject");
            if (_nativeCargoParent?.FieldType != typeof(int) || _nativeCargoParent.IsStatic) return false;
            parent = (int)_nativeCargoParent.GetValue(save);
            slot = item.GetCurrentInventorySlot();
            var body = item.GetItemRigidbody();
            return body == null || body.GetCurrentBox() == null;
        }

        internal static bool IsLooseWarehouseCargo(ShipItem item) =>
            TryNativeCargoScope(item, out int slot, out int parent) && slot == -1 && parent <= 0;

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
