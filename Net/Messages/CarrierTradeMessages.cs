using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Dedicated-only. PortId is the game's CargoCarrier.portIndex, not a quote
    // currency or a client-supplied fee. There is no reputation/condition claim.
    public sealed class CarrierQuoteRequestMsg : INetMessage
    {
        public const int MaxCarrierId = 49; // installed native CargoCarrier.carriers has 50 slots
        public Guid RequestId;
        public ulong WorldEpoch;
        public uint ItemId, ItemRevision;
        public int PortId;
        public bool Withdraw;
        public MsgType Type => MsgType.CarrierQuoteRequest;
        public void Serialize(NetDataWriter w)
        {
            CargoTxWire.PutGuid(w, RequestId); w.Put(WorldEpoch); w.Put(ItemId); w.Put(ItemRevision); w.Put(PortId); w.Put(Withdraw);
        }
        public void Deserialize(NetDataReader r)
        {
            RequestId = CargoTxWire.ReadGuid(r); WorldEpoch = r.GetULong(); ItemId = r.GetUInt(); ItemRevision = r.GetUInt();
            PortId = r.GetInt(); byte action = r.GetByte();
            if (action > 1) throw new FormatException("Invalid carrier action.");
            Withdraw = action == 1;
            CargoTxWire.End(r);
        }
    }

    public sealed class CarrierQuoteMsg : INetMessage
    {
        public Guid RequestId, QuoteId;
        public CargoTxCode Code;
        public int Fee;
        public byte Currency;
        public string Detail = "";
        public MsgType Type => MsgType.CarrierQuote;
        public void Serialize(NetDataWriter w)
        {
            CargoTxWire.PutGuid(w, RequestId); CargoTxWire.PutGuid(w, QuoteId); w.Put((byte)Code);
            w.Put(Fee); w.Put(Currency); CargoTxWire.Detail(w, Detail);
        }
        public void Deserialize(NetDataReader r)
        {
            RequestId = CargoTxWire.ReadGuid(r); QuoteId = CargoTxWire.ReadGuid(r); Code = CargoTxWire.ReadCode(r);
            Fee = r.GetInt(); Currency = r.GetByte(); Detail = CargoTxWire.ReadDetail(r);
            if (Fee < 0 || Currency > 3) throw new FormatException("Invalid carrier quote.");
            CargoTxWire.End(r);
        }
    }

    public sealed class CarrierCommitMsg : INetMessage
    {
        public Guid RequestId, QuoteId;
        public ulong WorldEpoch;
        public MsgType Type => MsgType.CarrierCommit;
        public void Serialize(NetDataWriter w)
        { CargoTxWire.PutGuid(w, RequestId); CargoTxWire.PutGuid(w, QuoteId); w.Put(WorldEpoch); }
        public void Deserialize(NetDataReader r)
        { RequestId = CargoTxWire.ReadGuid(r); QuoteId = CargoTxWire.ReadGuid(r); WorldEpoch = r.GetULong(); CargoTxWire.End(r); }
    }

    public sealed class CarrierStatusMsg : INetMessage
    {
        public Guid RequestId;
        public ulong WorldEpoch;
        public MsgType Type => MsgType.CarrierStatus;
        public void Serialize(NetDataWriter w) { CargoTxWire.PutGuid(w, RequestId); w.Put(WorldEpoch); }
        public void Deserialize(NetDataReader r)
        { RequestId = CargoTxWire.ReadGuid(r); WorldEpoch = r.GetULong(); CargoTxWire.End(r); }
    }

    public sealed class CarrierReceiptMsg : INetMessage
    {
        public Guid RequestId;
        public ulong WorldEpoch, OperationId;
        public CargoTxCode Code;
        public uint ItemId, ItemRevision;
        public int Fee;
        public byte Currency;
        public string Detail = "";
        public MsgType Type => MsgType.CarrierReceipt;
        public void Serialize(NetDataWriter w)
        {
            CargoTxWire.PutGuid(w, RequestId); w.Put(WorldEpoch); w.Put(OperationId); w.Put((byte)Code);
            w.Put(ItemId); w.Put(ItemRevision); w.Put(Fee); w.Put(Currency); CargoTxWire.Detail(w, Detail);
        }
        public void Deserialize(NetDataReader r)
        {
            RequestId = CargoTxWire.ReadGuid(r); WorldEpoch = r.GetULong(); OperationId = r.GetULong(); Code = CargoTxWire.ReadCode(r);
            ItemId = r.GetUInt(); ItemRevision = r.GetUInt(); Fee = r.GetInt(); Currency = r.GetByte(); Detail = CargoTxWire.ReadDetail(r);
            if (Fee < 0 || Currency > 3) throw new FormatException("Invalid carrier receipt.");
            CargoTxWire.End(r);
        }
    }

    // Direct authoritative projection. Never relayed from a client or treated
    // as a new pickup/withdraw request by the receiving simulator.
    public sealed class CarrierPlacementMsg : INetMessage
    {
        public ulong WorldEpoch;
        public uint ActorNetId;
        public SpawnObjectMsg Item = new SpawnObjectMsg();
        public MsgType Type => MsgType.CarrierPlacement;
        public void Serialize(NetDataWriter w)
        {
            w.Put(WorldEpoch); w.Put(ActorNetId);
            (Item ?? new SpawnObjectMsg()).Serialize(w);
        }
        public void Deserialize(NetDataReader r)
        {
            WorldEpoch = r.GetULong(); ActorNetId = r.GetUInt();
            Item = new SpawnObjectMsg();
            Item.Deserialize(r);
            CargoTxWire.End(r);
        }
    }

}
