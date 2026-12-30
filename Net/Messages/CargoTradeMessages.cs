using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Dedicated/Embedded capability only. These packets are independent of
    // Classic's trade effects and the general Mod API operation receipt channel.
    public enum CargoTxCode : byte { Ok, Disabled, Invalid, StaleQuote, NotFound, Conflict, Rejected, Busy }
    public struct CargoBuyLine { public int Good; public ushort Quantity; }
    public struct CargoSellLine { public uint ItemId, Revision; }

    internal static class CargoTxWire
    {
        public const int Limit = 12;
        public const int NativeLimit = 20;
        internal const string BulkPlacementRefusal = "Bulk purchase needs verified warehouse placement for every crate. Buy one at a time.";
        public static void End(NetDataReader r)
        {
            if (r.AvailableBytes != 0) throw new FormatException("Unexpected cargo data.");
        }
        public static byte ReadCount(NetDataReader r)
        {
            var n = r.GetByte();
            if (n > NativeLimit) throw new FormatException("Too many cargo lines.");
            return n;
        }
        public static byte Count(int n)
        {
            if (n > NativeLimit) throw new ArgumentOutOfRangeException(nameof(n));
            return (byte)n;
        }
        public static CargoTxCode ReadCode(NetDataReader r)
        {
            byte value = r.GetByte();
            if (value > (byte)CargoTxCode.Busy) throw new FormatException("Unknown cargo status.");
            return (CargoTxCode)value;
        }
        public static Guid ReadGuid(NetDataReader r) => TradeSaleMsg.ReadId(r);
        public static void PutGuid(NetDataWriter w, Guid g) => w.Put(g.ToByteArray());
        public static void Detail(NetDataWriter w, string value)
            => BubbleWire.PutBoundedString(w, value ?? "", 160);
        public static string ReadDetail(NetDataReader r) => BubbleWire.ReadBoundedString(r, 160);
    }

    public sealed class CargoTradeQuoteRequestMsg : INetMessage
    {
        public Guid RequestId;
        public int PortId;
        public byte Currency;
        public bool Borrow;
        // A payoff names only a collateral object. The lender and currency come
        // from the server ledger, never from a client-side market selection.
        public uint PayoffItemId;
        internal bool IsStandalonePayoff => PayoffItemId > 0 && PayoffItemId <= int.MaxValue &&
            !Borrow && PortId == -1 && Currency == byte.MaxValue && Buys.Length == 0 && Sales.Length == 0;
        public CargoBuyLine[] Buys = Array.Empty<CargoBuyLine>();
        public CargoSellLine[] Sales = Array.Empty<CargoSellLine>();
        public MsgType Type => MsgType.CargoTradeQuoteRequest;
        public void Serialize(NetDataWriter w)
        {
            CargoTxWire.PutGuid(w, RequestId);
            w.Put(PortId); w.Put(Currency);
            w.Put(CargoTxWire.Count(Buys.Length));
            foreach (var b in Buys) { w.Put(b.Good); w.Put(b.Quantity); }
            w.Put(CargoTxWire.Count(Sales.Length));
            foreach (var s in Sales) { w.Put(s.ItemId); w.Put(s.Revision); }
            if (PayoffItemId != 0)
            {
                if (!IsStandalonePayoff) throw new FormatException("Invalid standalone repayment.");
                w.Put((byte)2); w.Put(PayoffItemId);
            }
            else if (Borrow) w.Put((byte)1); // negotiated extension; default payload is unchanged
        }
        public void Deserialize(NetDataReader r)
        {
            RequestId = CargoTxWire.ReadGuid(r); PortId = r.GetInt(); Currency = r.GetByte(); Borrow = false; PayoffItemId = 0;
            Buys = new CargoBuyLine[CargoTxWire.ReadCount(r)];
            for (int i = 0; i < Buys.Length; i++) Buys[i] = new CargoBuyLine { Good = r.GetInt(), Quantity = r.GetUShort() };
            Sales = new CargoSellLine[CargoTxWire.ReadCount(r)];
            for (int i = 0; i < Sales.Length; i++) Sales[i] = new CargoSellLine { ItemId = r.GetUInt(), Revision = r.GetUInt() };
            if (r.AvailableBytes != 0)
            {
                byte action = r.GetByte();
                if (action == 1) Borrow = true;
                else if (action == 2 && r.AvailableBytes == 4)
                {
                    PayoffItemId = r.GetUInt();
                    if (!IsStandalonePayoff) throw new FormatException("Invalid standalone repayment.");
                }
                else throw new FormatException("Invalid cargo credit action.");
            }
            CargoTxWire.End(r);
        }
    }

    // Optional settlement preview. A sale names its existing collateral; a purchase is
    // ordered exactly like the later GrantedIds. Nothing in this packet moves items or money.
    public struct CargoUnitTerm
    {
        public uint ItemId;
        public int Good, Price, Principal, Interest;
    }

    public sealed class CargoTradeQuoteMsg : INetMessage
    {
        public Guid RequestId, QuoteId;
        public CargoTxCode Code;
        public int NetCost;
        public uint PortRevision;
        public string Detail = "";
        // Only sent to a client advertising CargoUnitReceiptV1. The default wire bytes and the
        // separately persisted committed/status reply are unchanged for legacy Protocol 158.
        public CargoUnitTerm[] UnitTerms = Array.Empty<CargoUnitTerm>();
        public MsgType Type => MsgType.CargoTradeQuote;

        internal bool TryMerchandiseTotal(out int total)
        {
            total = 0;
            if (Code != CargoTxCode.Ok || UnitTerms == null || UnitTerms.Length == 0 || UnitTerms.Length > CargoTxWire.NativeLimit) return false;
            bool buying = UnitTerms[0].ItemId == 0, financed = false;
            long gross = 0, net = 0;
            for (int i = 0; i < UnitTerms.Length; i++)
            {
                var u = UnitTerms[i];
                if (u.Good <= 0 || u.Good != UnitTerms[0].Good || (u.ItemId == 0) != buying ||
                    u.ItemId > int.MaxValue || u.Price < 0 || u.Principal < 0 || u.Interest < 0 ||
                    (u.Principal == 0 && u.Interest != 0) || (buying && u.Principal > u.Price)) return false;
                for (int j = 0; !buying && j < i; j++) if (UnitTerms[j].ItemId == u.ItemId) return false;
                gross += u.Price;
                net += buying ? (long)u.Price - u.Principal : (long)u.Principal + u.Interest - u.Price;
                financed |= u.Principal != 0;
            }
            if (!financed || net != NetCost || gross > int.MaxValue) return false;
            total = (int)gross; return true;
        }
        public void Serialize(NetDataWriter w)
        {
            CargoTxWire.PutGuid(w, RequestId); CargoTxWire.PutGuid(w, QuoteId);
            w.Put((byte)Code); w.Put(NetCost); w.Put(PortRevision);
            CargoTxWire.Detail(w, Detail);
            if (UnitTerms != null && UnitTerms.Length != 0)
            {
                if (!TryMerchandiseTotal(out _)) throw new FormatException("Invalid itemized cargo quote.");
                w.Put((byte)1); w.Put(CargoTxWire.Count(UnitTerms.Length));
                foreach (var u in UnitTerms) { w.Put(u.ItemId); w.Put(u.Good); w.Put(u.Price); w.Put(u.Principal); w.Put(u.Interest); }
            }
        }
        public void Deserialize(NetDataReader r)
        {
            RequestId = CargoTxWire.ReadGuid(r); QuoteId = CargoTxWire.ReadGuid(r);
            Code = CargoTxWire.ReadCode(r); NetCost = r.GetInt(); PortRevision = r.GetUInt();
            Detail = CargoTxWire.ReadDetail(r); UnitTerms = Array.Empty<CargoUnitTerm>();
            if (r.AvailableBytes != 0)
            {
                if (r.GetByte() != 1) throw new FormatException("Unknown cargo quote attachment.");
                int count = CargoTxWire.ReadCount(r);
                if (count == 0 || r.AvailableBytes != count * 20) throw new FormatException("Incomplete itemized cargo quote.");
                UnitTerms = new CargoUnitTerm[count];
                for (int i = 0; i < count; i++) UnitTerms[i] = new CargoUnitTerm { ItemId=r.GetUInt(), Good=r.GetInt(),
                    Price=r.GetInt(), Principal=r.GetInt(), Interest=r.GetInt() };
                if (!TryMerchandiseTotal(out _)) throw new FormatException("Invalid itemized cargo quote.");
            }
            CargoTxWire.End(r);
        }
    }

    public sealed class CargoTradeCommitMsg : INetMessage
    {
        public Guid RequestId, QuoteId;
        public ulong WorldEpoch;
        public MsgType Type => MsgType.CargoTradeCommit;
        public void Serialize(NetDataWriter w)
        {
            CargoTxWire.PutGuid(w, RequestId); CargoTxWire.PutGuid(w, QuoteId); w.Put(WorldEpoch);
        }
        public void Deserialize(NetDataReader r)
        {
            RequestId = CargoTxWire.ReadGuid(r); QuoteId = CargoTxWire.ReadGuid(r); WorldEpoch = r.GetULong();
            CargoTxWire.End(r);
        }
    }

    public sealed class CargoTradeStatusMsg : INetMessage
    {
        public Guid RequestId;
        public ulong WorldEpoch;
        public MsgType Type => MsgType.CargoTradeStatus;
        public void Serialize(NetDataWriter w) { CargoTxWire.PutGuid(w, RequestId); w.Put(WorldEpoch); }
        public void Deserialize(NetDataReader r)
        {
            RequestId = CargoTxWire.ReadGuid(r); WorldEpoch = r.GetULong(); CargoTxWire.End(r);
        }
    }

    public sealed class CargoTradeReceiptMsg : INetMessage
    {
        public Guid RequestId;
        public ulong WorldEpoch, OperationId;
        public CargoTxCode Code;
        public int NetCost;
        public uint PortRevision;
        public uint[] GrantedIds = Array.Empty<uint>();
        public uint[] SoldIds = Array.Empty<uint>();
        public string Detail = "";
        internal bool ChangedCredit { get; set; } // transient server fanout marker, not a wire field
        public MsgType Type => MsgType.CargoTradeReceipt;
        public void Serialize(NetDataWriter w)
        {
            CargoTxWire.PutGuid(w, RequestId); w.Put(WorldEpoch); w.Put(OperationId);
            w.Put((byte)Code); w.Put(NetCost); w.Put(PortRevision);
            w.Put(CargoTxWire.Count(GrantedIds.Length)); foreach (var id in GrantedIds) w.Put(id);
            w.Put(CargoTxWire.Count(SoldIds.Length)); foreach (var id in SoldIds) w.Put(id);
            CargoTxWire.Detail(w, Detail);
        }
        public void Deserialize(NetDataReader r)
        {
            RequestId = CargoTxWire.ReadGuid(r); WorldEpoch = r.GetULong(); OperationId = r.GetULong();
            Code = CargoTxWire.ReadCode(r); NetCost = r.GetInt(); PortRevision = r.GetUInt();
            GrantedIds = new uint[CargoTxWire.ReadCount(r)]; for (int i = 0; i < GrantedIds.Length; i++) GrantedIds[i] = r.GetUInt();
            SoldIds = new uint[CargoTxWire.ReadCount(r)]; for (int i = 0; i < SoldIds.Length; i++) SoldIds[i] = r.GetUInt();
            Detail = CargoTxWire.ReadDetail(r); CargoTxWire.End(r);
        }
    }
}
