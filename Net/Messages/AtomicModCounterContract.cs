using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    // Private sample grammar inside the existing AtomicIntent request, terms and result.
    // These are mod-owned counters, not a game's wallet or item replica.
    internal static class AtomicModCounterContract
    {
        internal const ushort Kind = 3;

        internal readonly struct Subject : IEquatable<Subject>
        {
            internal readonly string Owner;
            internal readonly ushort Schema, CreditKey, TokenKey;

            internal Subject(string owner, ushort schema, ushort creditKey, ushort tokenKey)
            { Owner = owner; Schema = schema; CreditKey = creditKey; TokenKey = tokenKey; }

            internal uint ModId => ModIdHasher.ComputeModId(Owner);
            internal bool Valid => ModIdHasher.IsValidModGuid(Owner) && Owner == Owner.Trim().ToLowerInvariant() &&
                Schema != 0 && CreditKey != TokenKey;
            public bool Equals(Subject other) => string.Equals(Owner, other.Owner, StringComparison.Ordinal) &&
                Schema == other.Schema && CreditKey == other.CreditKey && TokenKey == other.TokenKey;
            public override bool Equals(object obj) => obj is Subject other && Equals(other);
            public override int GetHashCode() => (Owner?.GetHashCode() ?? 0) ^ Schema ^ CreditKey ^ (TokenKey << 16);
        }

        internal readonly struct Command : IEquatable<Command>
        {
            internal readonly Subject Subject;
            internal readonly ushort Price, Quantity;

            internal Command(Subject subject, ushort price, ushort quantity)
            { Subject = subject; Price = price; Quantity = quantity; }

            internal bool Valid => Subject.Valid && Price != 0 && Quantity != 0;
            internal uint Cost => (uint)Price * Quantity;
            public bool Equals(Command other) => Subject.Equals(other.Subject) && Price == other.Price && Quantity == other.Quantity;
            public override bool Equals(object obj) => obj is Command other && Equals(other);
            public override int GetHashCode() => Subject.GetHashCode() ^ Price ^ (Quantity << 16);

            internal byte[] Encode()
            {
                if (!Valid) throw new ArgumentException("Invalid mod counter command.");
                using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
                byte[] owner = Encoding.ASCII.GetBytes(Subject.Owner);
                writer.Write((byte)1); writer.Write((byte)owner.Length); writer.Write(owner);
                writer.Write(Subject.Schema); writer.Write(Subject.CreditKey); writer.Write(Subject.TokenKey);
                writer.Write(Price); writer.Write(Quantity);
                return stream.ToArray();
            }

            internal static bool TryRead(byte[] bytes, out Command command)
            {
                command = default;
                if (bytes == null || bytes.Length < ModIdHasher.MinGuidChars + 12 ||
                    bytes.Length > ModIdHasher.MaxGuidChars + 12 || bytes[0] != 1 || bytes.Length != bytes[1] + 12) return false;
                using var reader = new BinaryReader(new MemoryStream(bytes, false));
                reader.ReadByte(); int size = reader.ReadByte();
                var subject = new Subject(Encoding.ASCII.GetString(reader.ReadBytes(size)),
                    reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadUInt16());
                // Non-ASCII maps to '?' and fails the exact mod GUID alphabet; case and surrounding whitespace are invalid.
                var candidate = new Command(subject, reader.ReadUInt16(), reader.ReadUInt16());
                if (!candidate.Valid) return false;
                command = candidate; return true;
            }
        }

        internal readonly struct Counters
        {
            internal readonly uint Credits, CreditRevision, Tokens, TokenRevision;
            internal Counters(uint credits, uint creditRevision, uint tokens, uint tokenRevision)
            { Credits = credits; CreditRevision = creditRevision; Tokens = tokens; TokenRevision = tokenRevision; }

            internal bool CanExchange(Command command) => Credits >= command.Cost && Tokens <= uint.MaxValue - command.Quantity;

            internal bool IsPossibleResult(Command command) =>
                Tokens >= command.Quantity && Credits <= uint.MaxValue - command.Cost &&
                CreditRevision != uint.MaxValue && TokenRevision == CreditRevision + 1;

            internal bool Matches(Command command, Counters result) => CanExchange(command) &&
                result.IsPossibleResult(command) && result.Credits == Credits - command.Cost &&
                result.Tokens == Tokens + command.Quantity && result.CreditRevision > Math.Max(CreditRevision, TokenRevision);

            internal byte[] Encode()
            {
                using var stream = new MemoryStream(16); using var writer = new BinaryWriter(stream);
                writer.Write(Credits); writer.Write(CreditRevision); writer.Write(Tokens); writer.Write(TokenRevision);
                return stream.ToArray();
            }

            internal static bool TryRead(byte[] bytes, out Counters counters)
            {
                counters = default;
                if (bytes == null || bytes.Length != 16) return false;
                uint cr = ReadUInt(bytes, 4), tr = ReadUInt(bytes, 12);
                if (cr == 0 || tr == 0) return false;
                counters = new Counters(ReadUInt(bytes, 0), cr, ReadUInt(bytes, 8), tr);
                return true;
            }
        }

        internal static uint ReadUInt(byte[] value, int offset) =>
            (uint)value[offset] | (uint)value[offset + 1] << 8 | (uint)value[offset + 2] << 16 | (uint)value[offset + 3] << 24;
    }
}
