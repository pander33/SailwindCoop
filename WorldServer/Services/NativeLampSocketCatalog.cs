namespace SailwindCoop.WorldServer
{
    // Pinned vanilla 0.39 fixture catalog. IDs are the serialized prefabIndex
    // values on the same objects as the indicated MonoScripts, not their names.
    internal static class NativeLampSocketCatalog
    {
        internal const byte Version = 1;
        internal const string AssemblySha256 = "218C096056C1838AC54BD9FA1A059B8BDD83549FA5ED3D5060739BCB134C6EC4";
        internal const int LampHook = 79;

        internal static bool IsHangable(int prefab) =>
            (prefab >= 110 && prefab <= 114) || (prefab >= 133 && prefab <= 136);

        internal static bool Matches(int hook, int occupant) => hook == LampHook && IsHangable(occupant);
    }
}
