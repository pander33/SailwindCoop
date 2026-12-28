namespace SailwindCoop.Net
{
    // Shared by world allocation, persisted records and client materialization.
    internal static class BoatSlots
    {
        internal const ushort LegacyStart = 1000;
        internal const ushort CloneStart = 10000;
        internal const ushort Stride = 10;

        // Old clones keep their IDs in the WAL and until the server moves them on world load.
        // Their template was in the old scene range. A native hull at 1000 has prefab 1000.
        internal static bool IsClone(int boat, int prefab) =>
            boat >= CloneStart || (boat >= LegacyStart && prefab > 0 && prefab < LegacyStart);
    }
}
