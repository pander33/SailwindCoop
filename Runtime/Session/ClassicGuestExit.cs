using System;

namespace SailwindCoop.Runtime
{
    internal static class ClassicGuestExit
    {
        internal delegate bool SelectSlot(out int slot, out string error);

        internal static bool TryChangeSelection(bool canManage, Func<bool> preserve, Action flush,
            SelectSlot select, out int slot, out string error)
        {
            slot = -1;
            if (!canManage)
            {
                error = "Disconnect or finish loading before switching client profiles.";
                return false;
            }
            if (!preserve())
            {
                error = "Could not save your character. Your current client profile is still selected; try again.";
                return false;
            }
            flush();
            return select(out slot, out error);
        }

        internal static bool TryPreserveProfile(bool canSave, bool connected, Func<bool> save) =>
            canSave ? save() : !connected;
    }
}
