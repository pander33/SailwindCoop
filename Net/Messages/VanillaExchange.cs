using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal enum ExchangeResult : byte { Applied, Stale, Insufficient, Unavailable, Duplicate, Uncertain }

    // One confirmation. Never infer a trade from unrelated wallet deltas.
    internal sealed class VanillaExchange
    {
        internal const int Limit = 10000;
        internal const float Fee = 0.01f, ChangeFactor = 0.002f; // vanilla level24, CurrencyMarket 177708
        internal Guid Id, Treasury;
        internal ulong Revision;
        internal byte Sell, Buy;
        internal int Cost, Amount;
        internal float Rate;

        internal bool Valid =>
            Id != Guid.Empty && Revision < ulong.MaxValue && Sell < 4 && Buy < 4 && Sell != Buy &&
            Cost > 0 && Cost <= Limit && Amount > 0 && Amount <= Limit &&
            Rate > 0 && !float.IsInfinity(Rate) &&
            (Math.Floor((float)(Cost * Rate)) == Amount || Math.Ceiling((float)(Amount / Rate)) == Cost);

        internal WorldAdminEnvelopeMsg Encode()
        {
            var w = new NetDataWriter();
            w.Put(Id.ToByteArray()); w.Put(Treasury.ToByteArray()); w.Put(Revision);
            w.Put(Sell); w.Put(Buy); w.Put(Cost); w.Put(Amount); w.Put(Rate);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.VanillaExchange, Payload = w.CopyData() };
        }

        internal static VanillaExchange Decode(byte[] payload)
        {
            if (payload?.Length != 54) return null;
            var r = new NetDataReader(payload);
            return new VanillaExchange
            {
                Id = BubbleWire.ReadGuid(r), Treasury = BubbleWire.ReadGuid(r), Revision = r.GetULong(),
                Sell = r.GetByte(), Buy = r.GetByte(), Cost = r.GetInt(), Amount = r.GetInt(), Rate = r.GetFloat()
            };
        }

        internal WorldAdminEnvelopeMsg Reply(ExchangeResult result)
        {
            var w = new NetDataWriter();
            w.Put(Id.ToByteArray()); w.Put((byte)result);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.VanillaExchangeResult, Payload = w.CopyData() };
        }

        internal bool Matches(byte[] reply, out ExchangeResult result)
        {
            result = ExchangeResult.Unavailable;
            if (reply?.Length != 17) return false;
            var r = new NetDataReader(reply);
            if (BubbleWire.ReadGuid(r) != Id) return false;
            byte code = r.GetByte();
            if (code > (byte)ExchangeResult.Uncertain) return false;
            result = (ExchangeResult)code;
            return true;
        }
    }
}
