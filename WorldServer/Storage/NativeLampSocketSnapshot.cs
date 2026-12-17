using System;
using System.Collections.Generic;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // Bounded typed relation section in the checkpoint, separate from the
    // legacy row layout and generic plugin sidecars. The world layout gates
    // when it exists; attachment hints in old records cannot enable it.
    internal static class NativeLampSocketSnapshot
    {
        private const uint Magic = 0x4c534b31u; // LSK1
        private const int EntryBytes = 6 * sizeof(uint);

        internal static void Write(BinaryWriter writer, WorldDatabase db)
        {
            if (!db.IsDurableCommandWorld)
                throw new InvalidDataException("A legacy world cannot store native lamp sockets.");
            var attached = new SortedDictionary<uint, ItemRecord>();
            foreach (var item in db.Items.Values)
            {
                if (item == null || item.NativeSocket == NativeSocketKind.None) continue;
                if (item.NativeSocket != NativeSocketKind.VanillaLamp ||
                    attached.Count >= NativeLampSocketPlacement.MaxActive || attached.ContainsKey(item.ItemId))
                    throw new InvalidDataException("Invalid snapshot of native lamp sockets.");
                attached.Add(item.ItemId, item);
            }
            Validate(db, attached);
            writer.Write(Magic);
            writer.Write(attached.Count);
            foreach (var row in attached.Values)
            {
                writer.Write(row.ItemId);
                writer.Write(row.ParentItemId);
                writer.Write(row.PrefabIndex);
                writer.Write(row.ItemRevision);
                writer.Write(row.LifecycleRevision);
                writer.Write(db.Items[row.ParentItemId].PrefabIndex);
            }
        }

        internal static void Read(BinaryReader reader, WorldDatabase db)
        {
            long length = reader.BaseStream.Length - reader.BaseStream.Position;
            if (!db.IsDurableCommandWorld || length < 8 || reader.ReadUInt32() != Magic)
                throw new InvalidDataException("Invalid native lamp socket snapshot header.");
            int count = reader.ReadInt32();
            if (count < 0 || count > NativeLampSocketPlacement.MaxActive ||
                length != 8L + count * EntryBytes)
                throw new InvalidDataException("Invalid native lamp socket snapshot size.");
            var attached = new SortedDictionary<uint, ItemRecord>();
            uint previous = 0;
            for (int i = 0; i < count; ++i)
            {
                uint item = reader.ReadUInt32(), hook = reader.ReadUInt32();
                int prefab = reader.ReadInt32();
                uint revision = reader.ReadUInt32(), lifecycle = reader.ReadUInt32();
                int hookPrefab = reader.ReadInt32();
                if (item <= previous || !db.Items.TryGetValue(item, out var child) || child == null ||
                    child.ParentItemId != hook || child.PrefabIndex != prefab || child.ItemRevision != revision ||
                    child.LifecycleRevision != lifecycle || child.NativeSocket != NativeSocketKind.None ||
                    !db.Items.TryGetValue(hook, out var mount) || mount == null || mount.PrefabIndex != hookPrefab)
                    throw new InvalidDataException("Native lamp socket snapshot and checkpoint item identities disagree.");
                attached.Add(item, child);
                previous = item;
            }
            Validate(db, attached);
            foreach (var occupant in attached.Values)
                occupant.NativeSocket = NativeSocketKind.VanillaLamp;
        }

        private static void Validate(WorldDatabase db, SortedDictionary<uint, ItemRecord> items)
        {
            var occupancy = new Dictionary<uint, uint>();
            foreach (var row in items.Values)
            {
                if (!db.Items.TryGetValue(row.ParentItemId, out var hook) ||
                    !NativeLampSocketPlacement.MatchesAttached(row, hook) ||
                    row.ItemId > int.MaxValue || hook.ItemId > int.MaxValue || row.PrefabIndex <= 0 ||
                    hook.PrefabIndex <= 0 || row.ItemRevision < 2 || row.LifecycleRevision < 2 ||
                    !db.Vessels.TryGetValue(hook.VesselId, out var vessel) || vessel == null || vessel.IsStored ||
                    vessel.Generation == 0 || occupancy.ContainsKey(hook.ItemId))
                    throw new InvalidDataException("Native lamp socket snapshot contains a contradictory bond.");
                occupancy.Add(hook.ItemId, row.ItemId);
            }
            foreach (var row in db.Items.Values)
                if (row != null && row.Placement != ItemPlacementKind.Tombstone &&
                    (items.ContainsKey(row.ParentItemId) ||
                     occupancy.TryGetValue(row.ParentItemId, out var occupant) && occupant != row.ItemId))
                    throw new InvalidDataException("Native lamp socket snapshot overlaps a different placement edge.");
        }
    }
}
