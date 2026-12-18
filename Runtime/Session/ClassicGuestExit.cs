using System;

namespace SailwindCoop.Runtime
{
    internal static class ClassicGuestExit
    {
        internal static bool TryPreserveProfile(bool canSave, bool connected, Func<bool> save) =>
            canSave ? save() : !connected;
    }
}
