using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal enum ClassicCarrierStep : byte { Quote = 1, Offer, Confirm, Status, Saving, Committed, Declined }

    internal sealed class ClassicCarrierMessage
    {
        internal ClassicCarrierStep Step;
        internal Guid World, Order, Token;
        internal int Item, Prefab, Carrier, Fee, Coin;
        internal bool Withdraw;
        internal const ModFeatures Feature = ModFeatures.ClassicCarrierTransactions;
        private const int Bytes = 70;
        internal bool Valid => Step >= ClassicCarrierStep.Quote && Step <= ClassicCarrierStep.Declined &&
            World != Guid.Empty && Order != Guid.Empty && Item > 0 && Prefab > 0 &&
            Carrier >= 0 && Carrier < 50 && Fee >= 0 && Coin >= 0 && Coin < 4 &&
            (Step != ClassicCarrierStep.Offer && Step != ClassicCarrierStep.Confirm || Token != Guid.Empty);

        internal WorldAdminEnvelopeMsg Encode()
        {
            if (!Valid) throw new InvalidOperationException("Invalid Classic carrier operation.");
            var writer = new NetDataWriter();
            writer.Put((byte)Step); writer.Put(World.ToByteArray()); writer.Put(Order.ToByteArray()); writer.Put(Token.ToByteArray());
            writer.Put(Item); writer.Put(Prefab); writer.Put(Carrier); writer.Put(Fee); writer.Put(Coin); writer.Put(Withdraw);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.ClassicCarrierTransactions, Payload = writer.CopyData() };
        }

        internal static ClassicCarrierMessage Decode(WorldAdminEnvelopeMsg envelope)
        {
            if (envelope?.SubType != (ushort)WorldAdminSubType.ClassicCarrierTransactions || envelope.Payload?.Length != Bytes)
                return null;
            var reader = new NetDataReader(envelope.Payload);
            var result = new ClassicCarrierMessage
            {
                Step = (ClassicCarrierStep)reader.GetByte(), World = TradeSaleMsg.ReadId(reader), Order = TradeSaleMsg.ReadId(reader),
                Token = TradeSaleMsg.ReadId(reader), Item = reader.GetInt(), Prefab = reader.GetInt(), Carrier = reader.GetInt(),
                Fee = reader.GetInt(), Coin = reader.GetInt(), Withdraw = reader.GetBool()
            };
            return result.Valid ? result : null;
        }

        internal bool SameOrder(ClassicCarrierMessage other) => other != null && World == other.World && Order == other.Order &&
            Item == other.Item && Prefab == other.Prefab && Carrier == other.Carrier && Withdraw == other.Withdraw;

        internal static bool AllowsLegacyMovement(bool negotiated, ItemAction action, int current, int requested) =>
            !negotiated || (action != ItemAction.Cargo && current < 0 && requested < 0);

        internal ClassicCarrierMessage Copy(ClassicCarrierStep step)
        {
            var next = (ClassicCarrierMessage)MemberwiseClone();
            next.Step = step;
            return next;
        }
    }
}
