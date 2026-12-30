using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // Private WAL basis for the two qualified native releases. Raw observations,
    // never a fee submitted by a player. Signed lease terms provide price/currency.
    internal enum RentalRateSource : byte { NativeCurrencyMarket = 1, AbsentMarketFallback = 2 }
    internal enum RentalSailSource : byte { ConfirmedNotInstalled = 1, Measured = 2 }

    internal readonly struct RentalSailCondition
    {
        internal readonly float Price, Hole, Area, Full;
        internal RentalSailCondition(float price, float hole, float area, float full)
        { Price = price; Hole = hole; Area = area; Full = full; }
    }

    internal sealed class RentalReturnBasis
    {
        // The priced clone must still be the same generation at confirmation.
        internal readonly uint Generation;
        internal readonly RentalRateSource RateSource;
        internal readonly float Rate, HullDamage, WaterCapacity;
        private readonly bool _dirtable;
        private readonly double _minimumCleanShare; // 1 for an exhaustively surveyed empty surface set
        private readonly RentalSailSource _sailSource;
        private readonly float _repairShare;
        private readonly RentalSailCondition[] _sails;
        internal const int MaxSails = 64;
        private const int FixedSize = 32;
        internal const int MaxSize = FixedSize + 16 * MaxSails;

        internal RentalReturnBasis(uint generation, RentalRateSource rateSource, float rate, float hullDamage,
            float waterCapacity, bool dirtable, double minimumCleanShare, RentalSailSource sailSource,
            float repairShare, RentalSailCondition[] sails)
        {
            Generation = generation; RateSource = rateSource; Rate = rate; HullDamage = hullDamage;
            WaterCapacity = waterCapacity; _dirtable = dirtable; _minimumCleanShare = minimumCleanShare;
            _sailSource = sailSource; _repairShare = repairShare;
            _sails = sails == null || sails.Length > MaxSails ? null : (RentalSailCondition[])sails.Clone();
        }

        private static bool Nonnegative(float x) => x >= 0f && x <= float.MaxValue;
        private static bool TryRound(float value, out int cost)
        {
            cost = 0;
            double n = Math.Round((double)value, MidpointRounding.ToEven);
            if (!(n >= 0 && n <= int.MaxValue)) return false;
            cost = (int)n; return true;
        }

        internal bool TryFees(int goldPrice, out int surcharge)
        {
            surcharge = 0;
            if (Generation == 0 || goldPrice <= 0 ||
                (RateSource != RentalRateSource.NativeCurrencyMarket && RateSource != RentalRateSource.AbsentMarketFallback) ||
                !(Rate > 0 && Rate <= 10000) || !Nonnegative(HullDamage) || !Nonnegative(WaterCapacity) ||
                (HullDamage > 0 && WaterCapacity <= 0) || !(_minimumCleanShare >= 0 && _minimumCleanShare <= 1) ||
                !Nonnegative(_repairShare) || _sails == null ||
                (_sailSource != RentalSailSource.Measured &&
                 (_sailSource != RentalSailSource.ConfirmedNotInstalled || _sails.Length != 0 || _repairShare != 0f)))
                return false;

            // EO Rules uses Single products (including intermediate rounding), not double
            // arithmetic/fused multiply-add. The sail sum is rounded only after all sails.
            if (!TryRound(goldPrice * 3.5f, out int shipyard)) return false;
            int hull = 0, clean = 0;
            if (HullDamage > 0 && !TryRound((float)((float)((float)(shipyard * Rate) * HullDamage) * WaterCapacity) * 0.1f, out hull))
                return false;
            if (_dirtable && _minimumCleanShare < 0.95d && !TryRound((float)(shipyard * Rate) * 2.25f, out clean))
                return false;
            float totalSails = 0;
            foreach (var s in _sails)
            {
                if (!Nonnegative(s.Price) || !Nonnegative(s.Hole) || !Nonnegative(s.Area) || !Nonnegative(s.Full)) return false;
                float denominator = Math.Max(1f, s.Area) + s.Full;
                if (!Nonnegative(denominator)) return false;
                float part = s.Price * Rate * _repairShare * s.Hole / denominator;
                totalSails += part;
            }
            if (!TryRound(totalSails, out int sail)) return false;
            long fees = 2L * ((long)hull + sail + clean);
            if (fees > int.MaxValue) return false;
            surcharge = (int)fees; return true;
        }

        internal byte[] Encode()
        {
            if (_sails == null) throw new InvalidDataException("Missing native rental sail observations.");
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                w.Write(Generation); w.Write((byte)RateSource); w.Write(Rate); w.Write(HullDamage); w.Write(WaterCapacity);
                w.Write(_dirtable); w.Write(_minimumCleanShare); w.Write((byte)_sailSource); w.Write(_repairShare);
                w.Write((byte)_sails.Length);
                foreach(var s in _sails) { w.Write(s.Price); w.Write(s.Hole); w.Write(s.Area); w.Write(s.Full); }
                return stream.ToArray();
            }
        }

        internal static RentalReturnBasis Decode(byte[] frame, int offset)
        {
            if (frame == null || offset < 0 || offset > frame.Length || frame.Length - offset < FixedSize ||
                frame.Length - offset > MaxSize) throw new InvalidDataException("Invalid rental basis size.");
            using (var r = new BinaryReader(new MemoryStream(frame, offset, frame.Length-offset, false)))
            {
                uint generation = r.ReadUInt32(); var source = (RentalRateSource)r.ReadByte(); float rate = r.ReadSingle();
                float damage = r.ReadSingle(), capacity = r.ReadSingle(); byte dirtable = r.ReadByte(); double share = r.ReadDouble();
                var sailSource = (RentalSailSource)r.ReadByte(); float repair = r.ReadSingle(); int count = r.ReadByte();
                if (dirtable > 1 || count > MaxSails || frame.Length-offset != FixedSize + 16 * count)
                    throw new InvalidDataException("Invalid rental basis fields.");
                var sails = new RentalSailCondition[count];
                for(int i=0;i<count;i++) sails[i] = new RentalSailCondition(r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
                return new RentalReturnBasis(generation, source, rate, damage, capacity, dirtable == 1, share, sailSource, repair, sails);
            }
        }
    }

    // Server-side adapter contract, not a wire packet. Revalidate exact home cleats (or
    // native no-cleat fallback), unencumbered hull, complete dirt and optional sail samples
    // at the current elected simulator/generation. Read an already captured immutable sample under
    // the WAL lock; never call Unity, block the tick or perform IO there. Unknown/racing returns false.
    // The nonzero stamp identifies the current authority tenure, not the current render frame.
    internal interface IRentalReturnAuthority
    {
        bool TryObserveReturn(WorldClientSession payer, Guid vessel, uint generation, out RentalReturnBasis basis,
            out ulong authorityStamp);
    }
}
