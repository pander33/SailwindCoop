using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal enum ShipyardOrderStep : byte { Quote = 1, Confirm = 2, Status = 3 }
    internal enum ShipyardOrderResult : byte { Refused = 1, Quote = 2, Committed = 3, Projection = 4 }
    internal enum ShipyardProjectionMode { Ignore, Wait, AppearanceOnly, AppearanceAndRepair }

    // Only certified native hull paint and repair. This lane cannot carry a client price,
    // a rig array or any client-claimed shop/crew/currency. New operations need another version.
    internal static class ShipyardOrderWire
    {
        internal const ushort RequestSubtype = 170, ReplySubtype = 171;
        private const byte Version = 1;
        private const int RequestBytes = 1 + 1 + 8 + 16 + 16 + 2 + 4 + 1 + 5 * 4;

        internal sealed class Order
        {
            internal ShipyardOrderStep Step;
            internal ulong Epoch;
            internal Guid Id, Ticket;
            internal ushort Boat;
            internal uint Generation;
            internal bool Repair;
            internal int[] Colors;
        }

        internal sealed class Reply
        {
            internal ShipyardOrderResult Result;
            internal ulong Epoch, Op;
            internal Guid Id, Ticket;
            internal ushort Boat;
            internal uint Generation;
            internal byte Currency;
            internal int Cost;
            internal bool Repair;
            internal int[] Colors;
            internal string Notice;
        }

        internal static ShipyardProjectionMode ProjectionMode(GenerationOrder generation, bool frozen)
        {
            if (generation == GenerationOrder.Past) return ShipyardProjectionMode.Ignore;
            if (frozen) return ShipyardProjectionMode.Wait;
            // A manifest or handover snapshot can have advanced this exact generation before
            // the market-lane receipt, and already contain newer damage within that generation.
            return generation == GenerationOrder.Future ? ShipyardProjectionMode.AppearanceAndRepair :
                ShipyardProjectionMode.AppearanceOnly;
        }

        internal static ShipyardProjectionMode ClosedPreviewCutMode(GenerationOrder generation, bool frozen,
            bool closedPreviewSettling, bool sameBody) =>
            closedPreviewSettling && sameBody ? ProjectionMode(generation, frozen) : ShipyardProjectionMode.Wait;

        internal static bool ValidColors(int[] colors)
        {
            if (colors == null || colors.Length != RefitBody.HullColorSlots) return false;
            foreach (int color in colors) if (color < -1 || color >= 24) return false;
            return true;
        }

        internal static bool SameColors(int[] a, int[] b)
        {
            if (!ValidColors(a) || !ValidColors(b)) return false;
            for (int i = 0; i < a.Length; ++i) if (a[i] != b[i]) return false;
            return true;
        }

        internal static WorldAdminEnvelopeMsg Pack(Order value)
        {
            var w = new NetDataWriter();
            w.Put(Version); w.Put((byte)value.Step); w.Put(value.Epoch);
            BubbleWire.PutGuid(w, value.Id); BubbleWire.PutGuid(w, value.Ticket);
            w.Put(value.Boat); w.Put(value.Generation); w.Put((byte)(value.Repair ? 1 : 0));
            foreach (int color in value.Colors) w.Put(color);
            return new WorldAdminEnvelopeMsg { SubType = RequestSubtype, Payload = w.CopyData() };
        }

        internal static bool TryOrder(WorldAdminEnvelopeMsg envelope, out Order value)
        {
            value = null;
            if (envelope?.SubType != RequestSubtype || envelope.Payload?.Length != RequestBytes) return false;
            var r = new NetDataReader(envelope.Payload);
            if (r.GetByte() != Version) return false;
            var step = (ShipyardOrderStep)r.GetByte();
            if (step < ShipyardOrderStep.Quote || step > ShipyardOrderStep.Status) return false;
            var a = new Order { Step = step, Epoch = r.GetULong(), Id = BubbleWire.ReadGuid(r), Ticket = BubbleWire.ReadGuid(r),
                Boat = r.GetUShort(), Generation = r.GetUInt() };
            byte repair = r.GetByte();
            a.Repair = repair == 1;
            a.Colors = ReadColors(r);
            if (!r.EndOfData || repair > 1 || !ValidColors(a.Colors) || a.Epoch == 0 || a.Id == Guid.Empty ||
                (step == ShipyardOrderStep.Quote ? a.Ticket != Guid.Empty : a.Ticket == Guid.Empty) ||
                a.Boat == 0 || a.Boat == ushort.MaxValue || a.Generation == 0) return false;
            value = a;
            return true;
        }

        internal static WorldAdminEnvelopeMsg Pack(Reply value)
        {
            var w = new NetDataWriter();
            w.Put(Version); w.Put((byte)value.Result); w.Put(value.Epoch); w.Put(value.Op);
            BubbleWire.PutGuid(w, value.Id); BubbleWire.PutGuid(w, value.Ticket);
            w.Put(value.Boat); w.Put(value.Generation); w.Put(value.Currency); w.Put(value.Cost);
            w.Put((byte)(value.Repair ? 1 : 0));
            foreach (int color in value.Colors) w.Put(color);
            BubbleWire.PutBoundedString(w, value.Notice ?? "", 160);
            return new WorldAdminEnvelopeMsg { SubType = ReplySubtype, Payload = w.CopyData() };
        }

        internal static bool TryReply(WorldAdminEnvelopeMsg envelope, out Reply value)
        {
            value = null;
            if (envelope?.SubType != ReplySubtype || envelope.Payload == null ||
                envelope.Payload.Length < RequestBytes + 15 || envelope.Payload.Length > RequestBytes + 15 + 160 * 4) return false;
            var r = new NetDataReader(envelope.Payload);
            if (r.GetByte() != Version) return false;
            var result = (ShipyardOrderResult)r.GetByte();
            if (result < ShipyardOrderResult.Refused || result > ShipyardOrderResult.Projection) return false;
            var a = new Reply { Result = result, Epoch = r.GetULong(), Op = r.GetULong(), Id = BubbleWire.ReadGuid(r),
                Ticket = BubbleWire.ReadGuid(r), Boat = r.GetUShort(), Generation = r.GetUInt(), Currency = r.GetByte(), Cost = r.GetInt() };
            byte repair = r.GetByte();
            a.Repair = repair == 1;
            a.Colors = ReadColors(r);
            a.Notice = BubbleWire.ReadBoundedString(r, 160);
            if (!r.EndOfData || repair > 1 || !ValidColors(a.Colors) || a.Epoch == 0 || a.Boat == 0 ||
                a.Boat == ushort.MaxValue || a.Generation == 0 || a.Currency >= 4 || a.Cost < 0 ||
                (a.Result == ShipyardOrderResult.Projection ? a.Id != Guid.Empty || a.Ticket != Guid.Empty : a.Id == Guid.Empty) ||
                ((a.Result == ShipyardOrderResult.Committed || a.Result == ShipyardOrderResult.Projection) != (a.Op != 0)) ||
                (a.Result == ShipyardOrderResult.Quote && (a.Ticket == Guid.Empty || a.Cost == 0))) return false;
            value = a;
            return true;
        }

        private static int[] ReadColors(NetDataReader r)
        {
            var colors = new int[RefitBody.HullColorSlots];
            for (int i = 0; i < colors.Length; ++i) colors[i] = r.GetInt();
            return colors;
        }
    }
}
