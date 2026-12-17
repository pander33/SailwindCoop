using System;

namespace SailwindCoop.Runtime
{
    internal static class Sailwind103Abi
    {
        // Steam 27456040. The compatibility hooks below rely on exact native method bodies.
        internal static readonly bool Verified = typeof(StartMenu).Module.ModuleVersionId ==
            new Guid("4faf6eb3-f8f7-4713-af9c-79463d20a494");
    }
}
