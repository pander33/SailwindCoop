using System;

namespace SailwindCoop.Runtime
{
    internal static class ClientProfileSelection
    {
        internal delegate bool SelectSlot(out int slot, out string error);

        internal static bool TryChangeSelection(bool canManage, Action flush,
            SelectSlot select, out int slot, out string error)
        {
            slot = -1;
            if (!canManage)
            {
                error = "Disconnect or finish loading before switching client profiles.";
                return false;
            }
            flush();
            return select(out slot, out error);
        }
    }
}
