using System;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    internal enum NativeLampSocketAction : byte { AttachFromHand = 1, DetachToHand = 2 }

    // Only the canonical IDs and version witnesses are represented here. The
    // session adapter must authenticate the actor and exact applied vessel
    // lease before asking for a plan. The native joint cannot mint world IDs.
    internal readonly struct NativeLampSocketChange
    {
        internal readonly NativeLampSocketAction Action;
        internal readonly Guid Vessel;
        internal readonly uint Generation, Item, Hook, ItemRevision, HookRevision, ItemLife, HookLife;
        internal readonly int ItemPrefab, HookPrefab;
        internal const byte Format = 1;
        internal const int EncodedLength = 54;

        internal NativeLampSocketChange(NativeLampSocketAction action, Guid vessel, uint generation,
            uint item, int itemPrefab, uint itemRevision, uint itemLife,
            uint hook, int hookPrefab, uint hookRevision, uint hookLife)
        {
            Action = action; Vessel = vessel; Generation = generation;
            Item = item; ItemPrefab = itemPrefab; ItemRevision = itemRevision; ItemLife = itemLife;
            Hook = hook; HookPrefab = hookPrefab; HookRevision = hookRevision; HookLife = hookLife;
        }

        internal bool IsWellFormed =>
            (Action == NativeLampSocketAction.AttachFromHand || Action == NativeLampSocketAction.DetachToHand) &&
            Vessel != Guid.Empty && Generation != 0 && Item > 0 && Item <= int.MaxValue &&
            Hook > 0 && Hook <= int.MaxValue && Item != Hook && NativeLampSocketCatalog.Matches(HookPrefab, ItemPrefab) &&
            ItemRevision > 0 && ItemRevision < uint.MaxValue && ItemLife > 0 && ItemLife < uint.MaxValue &&
            HookRevision > 0 && HookRevision < uint.MaxValue && HookLife > 0 && HookLife < uint.MaxValue;

        internal bool EqualsExact(NativeLampSocketChange other) => Action == other.Action && Vessel == other.Vessel &&
            Generation == other.Generation && Item == other.Item && ItemPrefab == other.ItemPrefab &&
            ItemRevision == other.ItemRevision && ItemLife == other.ItemLife && Hook == other.Hook &&
            HookPrefab == other.HookPrefab && HookRevision == other.HookRevision && HookLife == other.HookLife;

        internal byte[] Encode()
        {
            if (!IsWellFormed) throw new InvalidDataException("Invalid native lamp socket change.");
            using (var stream = new MemoryStream(EncodedLength))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(Format);
                writer.Write((byte)Action);
                writer.Write(Vessel.ToByteArray());
                writer.Write(Generation);
                writer.Write(Item); writer.Write(ItemPrefab); writer.Write(ItemRevision); writer.Write(ItemLife);
                writer.Write(Hook); writer.Write(HookPrefab); writer.Write(HookRevision); writer.Write(HookLife);
                return stream.ToArray();
            }
        }

        internal static bool TryDecode(byte[] wire, out NativeLampSocketChange change)
        {
            change = default;
            if (wire == null || wire.Length != EncodedLength || wire[0] != Format) return false;
            using (var stream = new MemoryStream(wire, false))
            using (var reader = new BinaryReader(stream))
            {
                reader.ReadByte();
                change = new NativeLampSocketChange((NativeLampSocketAction)reader.ReadByte(),
                    new Guid(reader.ReadBytes(16)), reader.ReadUInt32(),
                    reader.ReadUInt32(), reader.ReadInt32(), reader.ReadUInt32(), reader.ReadUInt32(),
                    reader.ReadUInt32(), reader.ReadInt32(), reader.ReadUInt32(), reader.ReadUInt32());
                return change.IsWellFormed;
            }
        }
    }

}
