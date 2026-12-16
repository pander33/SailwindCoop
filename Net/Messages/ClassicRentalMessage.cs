using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal enum ClassicRentalStep : byte { Quote = 1, Offer, Confirm, Status, Applied, Refused, Snapshot, SavedNeedsReload }
    internal enum ClassicRentalAction : byte { Rent = 1, Return, Installment }

    // The pinned EO save has one native rental. A replicated snapshot contains
    // public lease terms only; identities, shared balances and reputation stay local.
    internal readonly struct ClassicRentalTerms : IEquatable<ClassicRentalTerms>
    {
        internal readonly int Ship, Region, Coin, Start, Last, Charges, Deposit, Daily;
        internal ClassicRentalTerms(int ship, int region, int coin, int start, int last, int charges, int deposit, int daily)
        { Ship = ship; Region = region; Coin = coin; Start = start; Last = last; Charges = charges; Deposit = deposit; Daily = daily; }

        internal bool Valid => Ship > 0 && Ship < 1000 && Region >= 0 && Region < 16 && Coin >= 0 && Coin < 4 &&
            Start >= 0 && Last >= Start && Last <= 10000000 && Charges >= 0 && Charges <= (Last - Start) / 20 &&
            Deposit >= 0 && Deposit <= 100000000 && Daily > 0 && Daily <= 100000000 / 20;

        internal bool TryInstallment(int day, out ClassicRentalTerms next, out int debit)
        {
            next = default; debit = 0;
            if (!Valid || day < Last || day > 10000000 || day < (long)Start + 20L * (Charges + 1)) return false;
            next = new ClassicRentalTerms(Ship, Region, Coin, Start, day, Charges + 1, Deposit, Daily);
            debit = 20 * Daily;
            return next.Valid;
        }

        public bool Equals(ClassicRentalTerms other) => Ship == other.Ship && Region == other.Region && Coin == other.Coin &&
            Start == other.Start && Last == other.Last && Charges == other.Charges && Deposit == other.Deposit && Daily == other.Daily;
        public override bool Equals(object obj) => obj is ClassicRentalTerms terms && Equals(terms);
        public override int GetHashCode() => Ship ^ Start ^ Charges;
        internal void Write(NetDataWriter w)
        {
            w.Put(Ship); w.Put(Region); w.Put(Coin); w.Put(Start); w.Put(Last); w.Put(Charges); w.Put(Deposit); w.Put(Daily);
        }
        internal static ClassicRentalTerms Read(NetDataReader r) => new ClassicRentalTerms(
            r.GetInt(), r.GetInt(), r.GetInt(), r.GetInt(), r.GetInt(), r.GetInt(), r.GetInt(), r.GetInt());
    }

    internal sealed class ClassicRentalMessage
    {
        internal const ModFeatures Feature = ModFeatures.ClassicNativeRental124;
        internal Guid World, Request, OfferToken;
        internal ClassicRentalStep Step;
        internal ClassicRentalAction Action;
        internal int Ship, Day, Coin, Debit;
        internal ClassicRentalTerms Terms;

        internal ClassicRentalMessage With(ClassicRentalStep step)
        {
            var copy = (ClassicRentalMessage)MemberwiseClone();
            copy.Step = step;
            return copy;
        }

        internal bool ScopeMatches(ClassicRentalMessage other) => other != null && World == other.World &&
            Request == other.Request && Action == other.Action && Ship == other.Ship;
        internal bool QuoteMatches(ClassicRentalMessage other) => ScopeMatches(other) &&
            OfferToken == other.OfferToken && Day == other.Day && Coin == other.Coin && Debit == other.Debit && Terms.Equals(other.Terms);

        private bool Valid
        {
            get
            {
                if (World == Guid.Empty || Day < 0 || Day > 10000000 || Coin < 0 || Coin >= 4 ||
                    Math.Abs((long)Debit) > 100000000) return false;
                if (Step == ClassicRentalStep.Snapshot)
                    return Request == Guid.Empty && OfferToken == Guid.Empty && Action == 0 &&
                        (Ship == 0 ? Terms.Equals(default) : Terms.Valid && Terms.Ship == Ship);
                if (Request == Guid.Empty || Ship <= 0 || Ship >= 1000 ||
                    (Action != ClassicRentalAction.Rent && Action != ClassicRentalAction.Return &&
                     Action != ClassicRentalAction.Installment)) return false;
                if (Step == ClassicRentalStep.Offer || Step == ClassicRentalStep.Confirm ||
                    Step == ClassicRentalStep.Applied || Step == ClassicRentalStep.SavedNeedsReload)
                    return OfferToken != Guid.Empty && Terms.Valid && Terms.Ship == Ship && Terms.Coin == Coin;
                return Step == ClassicRentalStep.Quote || Step == ClassicRentalStep.Status || Step == ClassicRentalStep.Refused;
            }
        }

        internal WorldAdminEnvelopeMsg Encode()
        {
            var w = new NetDataWriter();
            w.Put((byte)Step); w.Put((byte)Action);
            w.Put(World.ToByteArray()); w.Put(Request.ToByteArray()); w.Put(OfferToken.ToByteArray());
            w.Put(Ship); w.Put(Day); w.Put(Coin); w.Put(Debit);
            Terms.Write(w);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.ClassicNativeRental, Payload = w.CopyData() };
        }

        internal static ClassicRentalMessage Decode(WorldAdminEnvelopeMsg msg)
        {
            if (msg == null || msg.SubType != (ushort)WorldAdminSubType.ClassicNativeRental || msg.Payload?.Length != 98) return null;
            var r = new NetDataReader(msg.Payload);
            var step = (ClassicRentalStep)r.GetByte();
            var action = (ClassicRentalAction)r.GetByte();
            Guid GetGuid()
            {
                var bytes = new byte[16];
                r.GetBytes(bytes, bytes.Length);
                return new Guid(bytes);
            }
            var value = new ClassicRentalMessage { Step = step, Action = action, World = GetGuid(), Request = GetGuid(),
                OfferToken = GetGuid(), Ship = r.GetInt(), Day = r.GetInt(), Coin = r.GetInt(), Debit = r.GetInt(),
                Terms = ClassicRentalTerms.Read(r) };
            return value.Valid ? value : null;
        }
    }
}