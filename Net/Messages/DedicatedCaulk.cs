using System;
using System.Runtime.InteropServices;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // One idempotent native action. The requester supplies site/scope and an upper
    // bound on the amount, never an edited hull or an absolute item count.
    internal readonly struct CaulkIntent : IEquatable<CaulkIntent>
    {
        internal readonly ulong World;
        internal readonly uint Bubble, Epoch, Generation, LayoutHash;
        internal readonly ushort Boat;
        internal readonly int Item, Prefab;

        internal CaulkIntent(ulong world, uint bubble, uint epoch, ushort boat, uint generation, uint layout,
            int item, int prefab)
        {
            World = world; Bubble = bubble; Epoch = epoch; Boat = boat; Generation = generation;
            LayoutHash = layout; Item = item; Prefab = prefab;
        }

        internal bool Valid => World != 0 && Bubble != 0 && Boat != 0 && Boat != ushort.MaxValue &&
            Generation != 0 && LayoutHash != 0 && Item > 0 && Prefab > 0;
        internal bool InScope(ulong world, uint bubble, uint epoch) =>
            Valid && World == world && Bubble == bubble && Epoch == epoch;
        internal bool NamesHull(BoatDamageStateMsg hull) => hull != null && hull.BoatIndex == Boat &&
            hull.Generation == Generation && hull.LayoutHash == LayoutHash;
        internal bool NamesItem(ItemStateMsg item) => item != null && item.InstanceId == Item && item.PrefabIndex == Prefab;

        public bool Equals(CaulkIntent other) => World == other.World && Bubble == other.Bubble &&
            Epoch == other.Epoch && Boat == other.Boat && Generation == other.Generation &&
            LayoutHash == other.LayoutHash && Item == other.Item && Prefab == other.Prefab;

        internal void Write(NetDataWriter w)
        {
            w.Put(World); w.Put(Bubble); w.Put(Epoch); w.Put(Boat); w.Put(Generation); w.Put(LayoutHash);
            w.Put(Item); w.Put(Prefab);
        }
        internal static CaulkIntent Read(NetDataReader r) => new CaulkIntent(r.GetULong(), r.GetUInt(), r.GetUInt(),
            r.GetUShort(), r.GetUInt(), r.GetUInt(), r.GetInt(), r.GetInt());
    }

    internal static class NativeCaulkCatalog
    {
        // Steam 27491577: PrefabsDirectory slot 166 is the sole root with ShipItemOakum,
        // sharedassets1.assets object 3095 with a matching SaveablePrefab index.
        internal const string GameVersion = "1.0.4";
        internal const int OakumPrefab = 166;
        internal const string PrefabAssetDigest = "4e998153631792491342d9e807c6874a852b52edbd21a44b805ae96e37bb932f";
        // SHA-256 of lowercase hex assembly|level24|globalgamemanagers.assets|sharedassets1.assets.
        internal const string CatalogDigest = "acf8ecc392ee569082b3f0ed482da552a4a7410fada311fc7552e72373af3218";

        internal static bool Matches(string version, string digest) =>
            string.Equals(version, GameVersion, StringComparison.Ordinal) &&
            string.Equals(digest, CatalogDigest, StringComparison.OrdinalIgnoreCase);
    }

    internal static class CaulkMath
    {
        internal const float MinimumNativeUse = 0.01f;
        internal static bool Positive(float value) => Finite(value) && value > MinimumNativeUse;
        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool TrySpend(float damage, float units, float oakum, float available, float requested,
            out float filled, out float remaining, out float accepted)
        {
            filled = oakum; remaining = available; accepted = 0f;
            // Do not normalize unrelated broken saves or affect other damage actions.
            if (!Finite(damage) || damage <= 0f || !Finite(units) || units <= 0f ||
                !Finite(oakum) || oakum < 0f || !Positive(available) || !Positive(requested)) return false;
            float limit = damage * units; // the denominator used by vanilla GetCaulkMult()
            if (!Finite(limit)) return false;
            double step = Math.Min(Math.Min((double)limit - oakum, available), requested);
            if (step <= MinimumNativeUse) return false;
            float nextHull = (float)(oakum + step);
            // Rounding up by an ulp must not spend past the stack or request.
            // Use the nearest representable hull fill below that bound.
            if ((double)nextHull - oakum > step)
            {
                var bits = new PositiveFloat { Value = nextHull };
                bits.Bits--;
                nextHull = bits.Value;
            }
            float realized = nextHull - oakum;
            if (!Positive(realized) || realized > available || realized > requested) return false;
            float nextItem = available - realized;
            if (nextItem >= available) return false;
            filled = nextHull; remaining = nextItem; accepted = realized;
            return true;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct PositiveFloat
        {
            [FieldOffset(0)] internal float Value;
            [FieldOffset(0)] internal uint Bits;
        }
    }
}
