using System;
using System.IO;

namespace SailwindCoop.Net
{
    // Private display projection of the frozen AtomicBoundMissionDelivery Kind 2 schema.
    // These are receipts/terms from the server, not a local freight or payment calculation.
    internal static class AtomicBoundMissionPresentation
    {
        internal const ushort Kind = 2;
        internal const int DestinationPort = 0;
        internal const string Destination = "Gold Rock City";
        private const byte Version = 1;
        private const int RequestBytes = 21, TermsBytes = 100, ReceiptBytes = 39;

        internal readonly struct Cargo : IEquatable<Cargo>
        {
            internal readonly Guid Freight;
            internal readonly uint Item;
            internal Cargo(Guid freight, uint item) { Freight = freight; Item = item; }
            internal bool Valid => Freight != Guid.Empty && Item > 0 && Item <= int.MaxValue;
            public bool Equals(Cargo other) => Freight == other.Freight && Item == other.Item;
            public override bool Equals(object obj) => obj is Cargo other && Equals(other);
            public override int GetHashCode() => Freight.GetHashCode() ^ Item.GetHashCode();

            internal byte[] Encode()
            {
                if (!Valid) throw new ArgumentException("Invalid bound freight identity.");
                using (var buffer = new MemoryStream(RequestBytes))
                using (var writer = new BinaryWriter(buffer))
                {
                    writer.Write(Version); writer.Write(Freight.ToByteArray()); writer.Write(Item);
                    return buffer.ToArray();
                }
            }

            internal static bool TryRead(byte[] bytes, out Cargo cargo)
            {
                cargo = default(Cargo);
                if (bytes == null || bytes.Length != RequestBytes || bytes[0] != Version) return false;
                using (var reader = new BinaryReader(new MemoryStream(bytes, false)))
                {
                    reader.ReadByte();
                    cargo = new Cargo(AtomicIntentWire.ReadGuid(reader), reader.ReadUInt32());
                    return cargo.Valid;
                }
            }
        }

        internal readonly struct Quote
        {
            internal readonly int Slot, Next, Total, Nominal, Amount, Reputation, OriginRegion;
            internal Quote(int slot, int next, int total, int nominal, int amount, int reputation, int originRegion)
            { Slot = slot; Next = next; Total = total; Nominal = nominal; Amount = amount; Reputation = reputation; OriginRegion = originRegion; }
            internal bool Matches(Receipt receipt) => Slot == receipt.Slot && Next == receipt.Delivered &&
                Total == receipt.Total && Amount == receipt.Amount && Reputation == receipt.Reputation;
        }

        internal readonly struct Receipt
        {
            internal readonly Cargo Cargo;
            internal readonly int Slot, Delivered, Total, Amount, Reputation;
            internal Receipt(Cargo cargo, int slot, int delivered, int total, int amount, int reputation)
            { Cargo = cargo; Slot = slot; Delivered = delivered; Total = total; Amount = amount; Reputation = reputation; }
        }

        // Terms V1 contains the exact vanilla journal row preimage, including a canonical
        // empty postal ID. Its fixed length is part of this V1 presentation contract.
        internal static bool TryReadQuote(byte[] bytes, out Quote value)
        {
            value = default(Quote);
            if (bytes == null || bytes.Length != TermsBytes || bytes[0] != Version) return false;
            using (var reader = new BinaryReader(new MemoryStream(bytes, false)))
            {
                reader.ReadByte();
                Guid crew = AtomicIntentWire.ReadGuid(reader);
                uint lifecycle = reader.ReadUInt32(), revision = reader.ReadUInt32();
                int slot = reader.ReadByte(), origin = reader.ReadInt32(), destination = reader.ReadInt32();
                int prefab = reader.ReadInt32(), count = reader.ReadInt32(), price = reader.ReadInt32();
                float insurance = reader.ReadSingle(), distance = reader.ReadSingle();
                int delivered = reader.ReadInt32(), due = reader.ReadInt32();
                if (reader.ReadInt32() != 0 || reader.ReadByte() != 0 || reader.ReadInt32() != 0 ||
                    reader.ReadByte() != 0 || reader.ReadByte() != 0 || reader.ReadByte() != 0) return false;
                int day = reader.ReadInt32(), noDeadline = reader.ReadByte(), region = reader.ReadInt32();
                int treasury = reader.ReadInt32(), currency = reader.ReadByte();
                int nominal = reader.ReadInt32(), amount = reader.ReadInt32(), rep = reader.ReadInt32();
                if (crew == Guid.Empty || lifecycle == 0 || lifecycle == uint.MaxValue || revision == 0 ||
                    origin <= 0 || destination != 0 || prefab <= 0 || price < 0 ||
                    !FiniteNonNegative(insurance) || !FiniteNonNegative(distance) ||
                    due < 0 || day <= 0 || noDeadline > 1 || region < -1 || region == 0 || region > 3 ||
                    treasury < 0 || currency != 0 || nominal < 0 || amount < 0 || rep < 0 ||
                    !ValidProgress(slot, delivered, count) || delivered == count) return false;
                value = new Quote(slot, delivered + 1, count, nominal, amount, rep, region);
                return true;
            }
        }

        internal static bool TryReadReceipt(byte[] bytes, out Receipt value)
        {
            value = default(Receipt);
            if (bytes == null || bytes.Length != ReceiptBytes || bytes[0] != Version) return false;
            using (var reader = new BinaryReader(new MemoryStream(bytes, false)))
            {
                reader.ReadByte();
                var cargo = new Cargo(AtomicIntentWire.ReadGuid(reader), reader.ReadUInt32());
                int slot = reader.ReadByte(), delivered = reader.ReadInt32(), total = reader.ReadInt32();
                int currency = reader.ReadByte(), amount = reader.ReadInt32(), rep = reader.ReadInt32();
                if (!cargo.Valid || currency != 0 || amount < 0 || rep < 0 || delivered == 0 ||
                    !ValidProgress(slot, delivered, total)) return false;
                value = new Receipt(cargo, slot, delivered, total, amount, rep);
                return true;
            }
        }

        private static bool ValidProgress(int slot, int delivered, int count) =>
            slot >= 0 && slot < 5 && count > 0 && count <= 256 && delivered >= 0 && delivered <= count;

        private static bool FiniteNonNegative(float value) => value >= 0 && !float.IsInfinity(value);
    }
}
