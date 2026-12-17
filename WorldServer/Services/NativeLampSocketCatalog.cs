namespace SailwindCoop.WorldServer
{
    // Pinned vanilla 1.0.3 (Steam 27456040) fixture catalog. IDs are the serialized prefabIndex
    // values on the same objects as the indicated MonoScripts, not their names.
    internal static class NativeLampSocketCatalog
    {
        internal const byte Version = 1;
        internal const string AssemblySha256 = "812A5CE320D8ACEC4E000467C263B8CC1C72D66895DD82A4180290EC8BA1883D";
        internal const int LampHook = 79;

        internal static bool IsHangable(int prefab) =>
            (prefab >= 110 && prefab <= 114) || (prefab >= 133 && prefab <= 136);

        internal static bool Matches(int hook, int occupant) => hook == LampHook && IsHangable(occupant);
    }
}
