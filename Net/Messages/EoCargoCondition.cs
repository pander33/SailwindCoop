using System;

namespace SailwindCoop.Net
{
    // EO 1.2.4 CargoState is separate from ShipItem.health. The first five slots
    // are always reserved for vanilla SaveablePrefab values. Only authoritative
    // ItemState/SpawnObject carry this extension, never a holder's ItemRequest.
    internal readonly struct EoCargoCondition
    {
        internal const int Length = 10;
        private const float Tag = -124031f;
        internal readonly float Health, Impact, Cover;
        internal readonly byte Flags;
        internal int Exposure => Flags & 3;
        internal bool Fragile => (Flags & 4) != 0;
        internal bool Opened => (Flags & 8) != 0;
        internal bool Wetting => (Flags & 16) != 0;
        internal bool Drying => (Flags & 32) != 0;
        internal bool IsPristine => Health == 100f && Impact == 0f && !Opened;

        internal EoCargoCondition(float health, float impact, byte flags, float cover)
        {
            Health = health; Impact = impact; Flags = flags; Cover = cover;
        }

        // Positive comparisons also exclude NaNs. Exposure 0 is unsettled,
        // 1 and 2 are the native sampling outcomes. Do not mix in loan fields.
        internal bool Valid => Health >= 0f && Health <= 100f && Impact >= 0f && Impact <= 100f &&
            Cover >= 0f && Cover <= 1f && Flags < 64 && Exposure <= 2;

        internal static bool Tagged(float[] values) => values != null && values.Length > 5 && values[5] == Tag;

        internal static bool TryRead(float[] values, out EoCargoCondition row)
        {
            row = default;
            if (!Tagged(values) || values.Length != Length || !(values[8] >= 0 && values[8] < 64) ||
                values[8] != (byte)values[8]) return false;
            row = new EoCargoCondition(values[6], values[7], (byte)values[8], values[9]);
            return row.Valid;
        }

        internal float[] Append(float[] vanilla)
        {
            if (!Valid) throw new ArgumentOutOfRangeException(nameof(Health));
            var values = new float[Length];
            if (vanilla != null) Array.Copy(vanilla, values, Math.Min(5, vanilla.Length));
            values[5] = Tag; values[6] = Health; values[7] = Impact; values[8] = Flags; values[9] = Cover;
            return values;
        }

        internal bool Matches(float[] previous) => TryRead(previous, out var other) &&
            other.Health == Health && other.Impact == Impact && other.Flags == Flags && other.Cover == Cover;
    }
}
