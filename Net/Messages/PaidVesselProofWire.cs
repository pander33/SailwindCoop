using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Private staged protocol, carried by the existing ordered Interactive
    // envelope. No public capability, price, wallet, or simulated item writes.
    internal static class PaidVesselProofWire
    {
        internal const ushort OfferSubtype = 0x6851, BodyAppliedSubtype = 0x6852, CheckpointSubtype = 0x6853;
        private const byte Version = 1;
        private const int HeaderBytes = 1 + ScopedAuthorityWire.LeaseBytes + 16 + 2 * sizeof(ulong) + sizeof(long);
        private const int BodyBytes = HeaderBytes + RefitBody.HullColorSlots * sizeof(int) + 2 * sizeof(float);
        private const int MaximumCheckpointBytes = 4096;
        internal const int MaximumEnvelopeBytes = MaximumCheckpointBytes + sizeof(ushort) + sizeof(int);

        internal sealed class Body
        {
            private readonly int[] _colors;
            internal readonly float Damage, Water;
            internal Body(int[] colors, float damage, float water)
            {
                if (!ShipyardOrderWire.ValidColors(colors) || !Finite(damage) || !Finite(water) || damage < 0 || water < 0)
                    throw new ArgumentException("Invalid staged paid hull state.");
                _colors = (int[])colors.Clone(); Damage = damage; Water = water;
            }
            internal int[] CopyColors() => (int[])_colors.Clone();
            internal bool Matches(int[] colors, float damage, float water) =>
                ShipyardOrderWire.SameColors(_colors, colors) && Damage.Equals(damage) && Water.Equals(water);
            internal bool Same(Body other) => other != null && Matches(other._colors, other.Damage, other.Water);
            internal void Write(NetDataWriter w)
            {
                foreach (int color in _colors) w.Put(color);
                w.Put(Damage); w.Put(Water);
            }
            internal static Body Read(NetDataReader r)
            {
                var colors = new int[RefitBody.HullColorSlots];
                for (int i = 0; i < colors.Length; i++) colors[i] = r.GetInt();
                return new Body(colors, r.GetFloat(), r.GetFloat());
            }
        }

        internal readonly struct Cut
        {
            internal readonly ScopedLease Lease;
            internal readonly Guid Token;
            internal readonly ulong PaidOp, Revision;
            internal Cut(ScopedLease lease, Guid token, ulong paidOp, ulong revision)
            { Lease = lease; Token = token; PaidOp = paidOp; Revision = revision; }
            internal bool Valid => Lease.IsValid && Lease.Generation > 1 && Token != Guid.Empty &&
                PaidOp != 0 && Revision >= PaidOp;
            internal bool Same(Cut x) => Lease.Equals(x.Lease) && Token == x.Token && PaidOp == x.PaidOp && Revision == x.Revision;
            internal void Write(NetDataWriter w)
            {
                Lease.Write(w); BubbleWire.PutGuid(w, Token); w.Put(PaidOp); w.Put(Revision);
            }
            internal static Cut Read(NetDataReader r) => new Cut(ScopedLease.Read(r), BubbleWire.ReadGuid(r), r.GetULong(), r.GetULong());
        }

        internal sealed class Offer
        {
            internal readonly Cut Cut;
            internal readonly Body Canonical;
            internal readonly long FirstTick;
            internal Offer(Cut cut, long firstTick, Body canonical)
            { Cut = cut; Canonical = canonical; FirstTick = firstTick; }
            internal bool Valid => Cut.Valid && Canonical != null && FirstTick > 0 && FirstTick < long.MaxValue;
            internal bool Same(Offer other) => other != null && Cut.Same(other.Cut) &&
                FirstTick == other.FirstTick && Canonical.Same(other.Canonical);
        }

        internal static bool IsSubtype(ushort op) => op >= OfferSubtype && op <= CheckpointSubtype;
        internal static bool ClaimsEnvelope(ArraySegment<byte> wire) => wire.Array != null && wire.Count >= sizeof(ushort) &&
            IsSubtype((ushort)(wire.Array[wire.Offset] | wire.Array[wire.Offset + 1] << 8));

        internal static BubbleControlEnvelopeMsg PackOffer(Offer offer)
        {
            if (offer == null || !offer.Valid) throw Bad();
            return Pack(OfferSubtype, offer.Cut, offer.FirstTick, offer.Canonical.Write);
        }

        internal static BubbleControlEnvelopeMsg PackBodyApplied(Cut cut, long tick, Body seen)
        {
            if (seen == null) throw Bad();
            return Pack(BodyAppliedSubtype, cut, tick, seen.Write);
        }

        internal static BubbleControlEnvelopeMsg PackCheckpoint(Cut cut, long tick, VesselCheckpointDto sample)
        {
            if (!NamesVessel(cut, sample)) throw Bad();
            return Pack(CheckpointSubtype, cut, tick, sample.Write);
        }

        internal static bool TryOffer(BubbleControlEnvelopeMsg message, out Offer offer)
        {
            offer = null;
            if (!ReadBody(message, OfferSubtype, out var cut, out long firstTick, out var body)) return false;
            var parsed = new Offer(cut, firstTick, body);
            if (!parsed.Valid) return false;
            offer = parsed;
            return true;
        }

        internal static bool TryBodyApplied(BubbleControlEnvelopeMsg message, out Cut cut, out long tick, out Body body) =>
            ReadBody(message, BodyAppliedSubtype, out cut, out tick, out body);

        internal static bool TryCheckpoint(BubbleControlEnvelopeMsg message, out Cut cut, out long tick, out VesselCheckpointDto sample)
        {
            sample = null;
            if (!TryHeader(message, CheckpointSubtype, HeaderBytes + 1, MaximumCheckpointBytes, out cut, out tick, out var r)) return false;
            try
            {
                var value = VesselCheckpointDto.Read(r);
                if (!r.EndOfData || !NamesVessel(cut, value)) return false;
                sample = value;
                return true;
            }
            catch (Exception e) when (BadInput(e)) { return false; }
        }

        private static bool NamesVessel(Cut cut, VesselCheckpointDto sample) => sample != null &&
            cut.Lease.Vessel == sample.VesselId && cut.Lease.Boat == sample.BoatIndex && cut.Lease.Generation == sample.Generation;

        private static bool ReadBody(BubbleControlEnvelopeMsg msg, ushort type, out Cut cut, out long tick, out Body body)
        {
            body = null;
            if (!TryHeader(msg, type, BodyBytes, BodyBytes, out cut, out tick, out var r)) return false;
            try { body = Body.Read(r); return r.EndOfData; }
            catch (Exception e) when (BadInput(e)) { return false; }
        }

        private static bool TryHeader(BubbleControlEnvelopeMsg msg, ushort type, int min, int max,
            out Cut cut, out long tick, out NetDataReader reader)
        {
            cut = default; tick = 0; reader = null;
            if (msg?.SubType != type || msg.Payload == null || msg.Payload.Length < min || msg.Payload.Length > max) return false;
            var r = new NetDataReader(msg.Payload, 0, msg.Payload.Length);
            try
            {
                if (r.GetByte() != Version) return false;
                cut = Cut.Read(r); tick = r.GetLong();
                if (!cut.Valid || tick <= 0 || tick == long.MaxValue) return false;
                reader = r;
                return true;
            }
            catch (Exception e) when (BadInput(e)) { return false; }
        }

        private static BubbleControlEnvelopeMsg Pack(ushort type, Cut cut, long tick, Action<NetDataWriter> write)
        {
            if (!cut.Valid || tick <= 0 || tick == long.MaxValue) throw Bad();
            var w = new NetDataWriter();
            w.Put(Version); cut.Write(w); w.Put(tick); write(w);
            if (w.Length > MaximumCheckpointBytes) throw Bad();
            return new BubbleControlEnvelopeMsg { SubType = type, Payload = w.CopyData() };
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static InvalidDataException Bad() => new InvalidDataException("Invalid staged paid vessel proof.");
        private static bool BadInput(Exception e) => e is ArgumentException || e is IOException || e is IndexOutOfRangeException;
    }
}
