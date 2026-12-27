using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // What the buyer paid for one EO 1.3.3 cargo. EO caps a resale in the same port by it
    // (CouncilTrade.Sale), so it belongs to the item and follows it to every seller.
    internal readonly struct EoCargoPurchase
    {
        internal const int WireBytes = 11;
        internal readonly int Paid;
        internal readonly byte Currency;
        internal readonly ushort Port; // EO's paidPort: port index + 1, 0 = nothing recorded
        internal readonly float Cut;

        internal EoCargoPurchase(int paid, byte currency, ushort port, float cut)
        {
            Paid = paid; Currency = currency; Port = port; Cut = cut;
        }

        internal bool Recorded => Port != 0;
        internal bool Valid => Port != 0 && Paid >= 0 && Currency < 32 && Cut >= 0f && Cut <= 1f;

        internal bool Same(EoCargoPurchase other) =>
            Paid == other.Paid && Currency == other.Currency && Port == other.Port && Cut == other.Cut;

        internal void Write(NetDataWriter w) { w.Put(Paid); w.Put(Currency); w.Put(Port); w.Put(Cut); }

        internal static EoCargoPurchase Read(NetDataReader r)
        {
            var value = new EoCargoPurchase(r.GetInt(), r.GetByte(), r.GetUShort(), r.GetFloat());
            return value.Valid ? value : default;
        }
    }

    // EO 1.2.4 CargoState is separate from ShipItem.health. The first five slots
    // are always reserved for vanilla SaveablePrefab values. Only authoritative
    // ItemState/SpawnObject carry this extension, never a holder's ItemRequest.
    internal readonly struct EoCargoCondition
    {
        internal const int Length = 10;
        // EO 1.3.3 only: the purchase follows the condition. Without one the row keeps its original length.
        internal const int PurchaseLength = 15;
        private const float Tag = -124031f;
        internal readonly float Health, Impact, Cover;
        internal readonly byte Flags;
        internal readonly EoCargoPurchase Purchase;
        internal int Exposure => Flags & 3;
        internal bool Fragile => (Flags & 4) != 0;
        internal bool Opened => (Flags & 8) != 0;
        internal bool Wetting => (Flags & 16) != 0;
        internal bool Drying => (Flags & 32) != 0;
        internal bool IsPristine => Health == 100f && Impact == 0f && !Opened;

        internal EoCargoCondition(float health, float impact, byte flags, float cover, EoCargoPurchase purchase = default)
        {
            Health = health; Impact = impact; Flags = flags; Cover = cover; Purchase = purchase;
        }

        // Positive comparisons also exclude NaNs. Exposure 0 is unsettled,
        // 1 and 2 are the native sampling outcomes. Do not mix in loan fields.
        internal bool Valid => Health >= 0f && Health <= 100f && Impact >= 0f && Impact <= 100f &&
            Cover >= 0f && Cover <= 1f && Flags < 64 && Exposure <= 2 && (!Purchase.Recorded || Purchase.Valid);

        internal static bool Tagged(float[] values) => values != null && values.Length > 5 && values[5] == Tag;

        internal static bool TryRead(float[] values, out EoCargoCondition row)
        {
            row = default;
            if (!Tagged(values) || (values.Length != Length && values.Length != PurchaseLength) ||
                !Whole(values[8], 63, out int flags)) return false;
            EoCargoPurchase purchase = default;
            if (values.Length == PurchaseLength)
            {
                // Two halves keep every int exact in float slots.
                if (!Whole(values[10], short.MaxValue, out int high) || !Whole(values[11], ushort.MaxValue, out int low) ||
                    !Whole(values[12], byte.MaxValue, out int currency) || !Whole(values[13], ushort.MaxValue, out int port)) return false;
                purchase = new EoCargoPurchase((high << 16) | low, (byte)currency, (ushort)port, values[14]);
                if (!purchase.Valid) return false;
            }
            row = new EoCargoCondition(values[6], values[7], (byte)flags, values[9], purchase);
            return row.Valid;
        }

        private static bool Whole(float value, int max, out int whole)
        {
            whole = value >= 0f && value <= max ? (int)value : -1;
            return whole == value;
        }

        internal float[] Append(float[] vanilla)
        {
            if (!Valid) throw new ArgumentOutOfRangeException(nameof(Health));
            var values = new float[Purchase.Recorded ? PurchaseLength : Length];
            if (vanilla != null) Array.Copy(vanilla, values, Math.Min(5, vanilla.Length));
            values[5] = Tag; values[6] = Health; values[7] = Impact; values[8] = Flags; values[9] = Cover;
            if (Purchase.Recorded)
            {
                values[10] = Purchase.Paid >> 16; values[11] = Purchase.Paid & ushort.MaxValue;
                values[12] = Purchase.Currency; values[13] = Purchase.Port; values[14] = Purchase.Cut;
            }
            return values;
        }

        // A sender that has not received the purchase yet must not erase it.
        internal EoCargoCondition KeepPurchase(EoCargoCondition previous) =>
            Purchase.Recorded || !previous.Purchase.Recorded ? this
                : new EoCargoCondition(Health, Impact, Flags, Cover, previous.Purchase);

        internal bool Matches(float[] previous) => TryRead(previous, out var other) && Same(other);

        internal bool Same(EoCargoCondition other) => other.Health == Health && other.Impact == Impact && other.Flags == Flags && other.Cover == Cover &&
            other.Purchase.Same(Purchase);
    }
}
