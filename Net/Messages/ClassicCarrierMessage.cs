using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal enum ClassicCarrierStep : byte { Quote = 1, Offer, Confirm, Status, Saving, Committed, Declined, Refunded, Cancel }

    internal sealed class ClassicCarrierMessage
    {
        internal ClassicCarrierStep Step;
        internal Guid World, Order, Token;
        internal int Item, Prefab, Carrier, Fee, Coin;
        internal bool Withdraw, Personal;
        private const int Bytes = 70;
        internal bool Valid => Step >= ClassicCarrierStep.Quote &&
            Step <= (Personal ? ClassicCarrierStep.Cancel : ClassicCarrierStep.Declined) &&
            World != Guid.Empty && Order != Guid.Empty && Item > 0 && Prefab > 0 &&
            Carrier >= 0 && Carrier < 50 && Fee >= 0 && Coin >= 0 && Coin < 4 &&
            (Step != ClassicCarrierStep.Offer && Step != ClassicCarrierStep.Confirm &&
             Step != ClassicCarrierStep.Cancel && Step != ClassicCarrierStep.Refunded || Token != Guid.Empty);

        internal WorldAdminEnvelopeMsg Encode()
        {
            if (!Valid) throw new InvalidOperationException("Invalid Classic carrier operation.");
            var writer = new NetDataWriter();
            writer.Put((byte)Step); writer.Put(World.ToByteArray()); writer.Put(Order.ToByteArray()); writer.Put(Token.ToByteArray());
            writer.Put(Item); writer.Put(Prefab); writer.Put(Carrier); writer.Put(Fee); writer.Put(Coin); writer.Put(Withdraw);
            if (Personal) writer.Put(true);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.ClassicCarrierTransactions, Payload = writer.CopyData() };
        }

        internal static ClassicCarrierMessage Decode(WorldAdminEnvelopeMsg envelope)
        {
            int length = envelope?.Payload?.Length ?? 0;
            if (envelope?.SubType != (ushort)WorldAdminSubType.ClassicCarrierTransactions ||
                (length != Bytes && length != Bytes + 1) || (length == Bytes + 1 && envelope.Payload[Bytes] != 1))
                return null;
            var reader = new NetDataReader(envelope.Payload);
            var result = new ClassicCarrierMessage
            {
                Step = (ClassicCarrierStep)reader.GetByte(), World = TradeSaleMsg.ReadId(reader), Order = TradeSaleMsg.ReadId(reader),
                Token = TradeSaleMsg.ReadId(reader), Item = reader.GetInt(), Prefab = reader.GetInt(), Carrier = reader.GetInt(),
                Fee = reader.GetInt(), Coin = reader.GetInt(), Withdraw = reader.GetBool(), Personal = length == Bytes + 1
            };
            return result.Valid ? result : null;
        }
    }
}
