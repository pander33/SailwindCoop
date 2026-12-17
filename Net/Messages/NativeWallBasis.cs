using System;

namespace SailwindCoop.Net
{
    internal enum NativeWallAction : byte { Place = 1, Detach = 2 }
    internal enum NativeWallFrame : byte { VesselWalkColV1 = 1 }

    // Offline-verified wallAttachment flag on stock 27456040 prefab roots.
    // 260 is an incomplete decor variant; do not claim a native preview for it.
    internal static class NativeWallPrefabs
    {
        internal static bool Supports(int prefab) =>
            prefab == 79 || (prefab >= 115 && prefab <= 129) || prefab == 139 || prefab == 165 ||
            (prefab >= 170 && prefab <= 172) || (prefab >= 185 && prefab <= 187) ||
            (prefab >= 240 && prefab <= 263 && prefab != 260) || prefab == 381;
    }

    // The parent WalkCol is local-only. Network code uses this
    // canonical version key and the observed hull-local pose, never a collider ID.
    internal readonly struct NativeWallBasis
    {
        internal readonly ulong Session, World;
        internal readonly Guid Vessel;
        internal readonly ushort Boat;
        internal readonly uint Generation, Bubble, Epoch, Revision, Lifecycle;
        internal readonly int Item, Prefab;

        internal NativeWallBasis(ulong session, ulong world, Guid vessel, ushort boat, uint generation,
            uint bubble, uint epoch, int item, int prefab, uint revision, uint lifecycle)
        {
            Session = session; World = world; Vessel = vessel; Boat = boat; Generation = generation;
            Bubble = bubble; Epoch = epoch; Item = item; Prefab = prefab; Revision = revision; Lifecycle = lifecycle;
        }

        internal bool HasIdentity => Session != 0 && World != 0 && Vessel != Guid.Empty && Boat > 0 &&
            Boat != ushort.MaxValue && Generation != 0 && Bubble != 0 && Epoch != 0 &&
            Item > 0 && NativeWallPrefabs.Supports(Prefab) && Revision > 0;
        internal bool IsValid => HasIdentity && Lifecycle > 0;

        internal NativeWallBasis WithLifecycle(uint life) => new NativeWallBasis(Session, World, Vessel, Boat,
            Generation, Bubble, Epoch, Item, Prefab, Revision, life);

        internal bool Matches(NativeWallBasis current) =>
            Session == current.Session && World == current.World && Vessel == current.Vessel &&
            Boat == current.Boat && Generation == current.Generation && Bubble == current.Bubble &&
            Epoch == current.Epoch && Item == current.Item && Prefab == current.Prefab &&
            Revision == current.Revision && Lifecycle == current.Lifecycle;
    }
}
