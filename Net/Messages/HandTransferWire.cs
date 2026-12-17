using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Reserved inside the existing BubbleControlEnvelope. Vanilla/Classic and
    // servers that do not opt in send exactly their original packet layouts.
    internal static class HandTransferWire
    {
        internal const ushort Subtype = 211;
        internal const byte Version = 1;
        private const int HeaderBytes = 1 + 1 + 8 + 16;
        private const int TermsBytes = 16 + 4 + 1 + 4;
        private const int ResultBytes = 1 + 8;
        internal enum Kind : byte { Authorize = 1, Confirm, Status, Result }
        internal enum Outcome : byte { Committed = 1, Refused, Unknown, Uncertain, Pending, Conflict }

        internal readonly struct Control
        {
            internal readonly Kind Action;
            internal readonly ulong Epoch, Operation;
            internal readonly Guid Ticket, Nonce;
            internal readonly uint Other;
            internal readonly byte Currency;
            internal readonly int Amount;
            internal readonly Outcome Status;

            internal Control(Kind action, ulong epoch, Guid ticket, Guid nonce = default, uint other = 0,
                byte currency = 0, int amount = 0, Outcome status = default, ulong operation = 0)
            {
                Action = action; Epoch = epoch; Ticket = ticket; Nonce = nonce;
                Other = other; Currency = currency; Amount = amount; Status = status; Operation = operation;
            }

            internal MoneyOfferTerms Terms => new MoneyOfferTerms(Nonce, Currency, Amount);
            internal Control Confirm() => new Control(Kind.Confirm, Epoch, Ticket, Nonce, Other, Currency, Amount);
            internal BubbleControlEnvelopeMsg Encode()
            {
                var w = new NetDataWriter();
                w.Put(Version); w.Put((byte)Action); w.Put(Epoch); w.Put(Ticket.ToByteArray());
                if (Action == Kind.Authorize || Action == Kind.Confirm)
                {
                    w.Put(Nonce.ToByteArray()); w.Put(Other); w.Put(Currency); w.Put(Amount);
                }
                else if (Action == Kind.Result)
                {
                    w.Put((byte)Status); w.Put(Operation);
                }
                return new BubbleControlEnvelopeMsg { SubType = Subtype, Payload = w.CopyData() };
            }
        }

        internal static bool IsEnvelope(ArraySegment<byte> wire) => wire.Array != null && wire.Count >= sizeof(ushort) &&
            (wire.Array[wire.Offset] | wire.Array[wire.Offset + 1] << 8) == Subtype;

        internal static bool TryRead(BubbleControlEnvelopeMsg msg, bool fromServer, out Control control)
        {
            control = default;
            var data = msg?.Payload;
            if (msg?.SubType != Subtype || data == null || data.Length < HeaderBytes || data[0] != Version)
                return false;
            var action = (Kind)data[1];
            if (fromServer ? action != Kind.Authorize && action != Kind.Result : action != Kind.Confirm && action != Kind.Status)
                return false;
            int extra = action == Kind.Result ? ResultBytes : action == Kind.Status ? 0 : TermsBytes;
            if (data.Length != HeaderBytes + extra) return false;
            var r = new NetDataReader(data);
            r.GetByte(); r.GetByte();
            ulong epoch = r.GetULong();
            Guid ticket = BubbleWire.ReadGuid(r);
            if (epoch == 0 || ticket == Guid.Empty) return false;
            if (action == Kind.Authorize || action == Kind.Confirm)
            {
                Guid nonce = BubbleWire.ReadGuid(r);
                uint other = r.GetUInt();
                byte currency = r.GetByte();
                int amount = r.GetInt();
                if (nonce == Guid.Empty || other == 0 || currency >= 4 || amount <= 0) return false;
                control = new Control(action, epoch, ticket, nonce, other, currency, amount);
            }
            else if (action == Kind.Result)
            {
                var status = (Outcome)r.GetByte();
                ulong op = r.GetULong();
                if (status < Outcome.Committed || status > Outcome.Conflict || (status == Outcome.Committed) != (op != 0))
                    return false;
                control = new Control(action, epoch, ticket, status: status, operation: op);
            }
            else control = new Control(action, epoch, ticket);
            return true;
        }
    }
}
