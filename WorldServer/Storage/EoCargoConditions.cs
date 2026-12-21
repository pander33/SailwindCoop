using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // WST7 keeps the original fixed item layout. Save a sparse extension keyed by
    // item + prefab; joins use only the already filtered visible items, by opt-in.
    internal static class EoCargoConditions
    {
        internal const string SidecarKey = "eo.cargo.conditions.v1";
        private const uint Magic = 0x31434F45; // EOC1
        private const int RowSize = 16;

        private static bool RetainsRowForCheckpoint(ItemRecord item) =>
            item.Placement != ItemPlacementKind.Tombstone && EoCargoCondition.Tagged(item.ExtraValues);

        internal static bool HasRowsForCheckpoint(WorldDatabase db)
        {
            foreach (var item in db.Items.Values)
                if (RetainsRowForCheckpoint(item)) return true;
            return false;
        }

        internal static void Save(WorldDatabase db, List<ItemRecord> items)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                Write(writer, items);
                if (stream.Length == 0) db.Sidecars.Remove(SidecarKey);
                else db.Sidecars[SidecarKey] = stream.ToArray();
            }
        }

        internal static void Load(WorldDatabase db)
        {
            if (!db.Sidecars.TryGetValue(SidecarKey, out var bytes)) return;
            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream))
                Read(reader, db.Items);
            // Never reuse a previous checkpoint's rows after an item is retired.
            db.Sidecars.Remove(SidecarKey);
        }

        internal static void Write(BinaryWriter writer, List<ItemRecord> items)
        {
            int count = 0;
            foreach (var item in items)
            {
                if (!RetainsRowForCheckpoint(item)) continue;
                if (!EoCargoCondition.TryRead(item.ExtraValues, out var row) || item.ItemId == 0 ||
                    item.PrefabIndex <= 0 || item.PrefabIndex > ushort.MaxValue)
                    throw new InvalidDataException("Invalid EO condition in item record.");
                if (count++ == 0) writer.Write(Magic);
                writer.Write(item.ItemId);
                writer.Write((ushort)item.PrefabIndex);
                writer.Write(row.Health);
                writer.Write(row.Impact);
                writer.Write(row.Flags);
                writer.Write((byte)Math.Round(row.Cover * 25f)); // EO's 5 x 5 cover grid
            }
        }

        internal static void ReadJoin(BinaryReader reader, List<ItemRecord> items)
        {
            var byId = new Dictionary<uint, ItemRecord>(items.Count);
            foreach (var item in items)
            {
                if (byId.ContainsKey(item.ItemId)) throw new InvalidDataException("Duplicate EO item identity.");
                byId.Add(item.ItemId, item);
            }
            Read(reader, byId);
        }

        private static void Read(BinaryReader reader, Dictionary<uint, ItemRecord> items)
        {
            long length = reader.BaseStream.Length - reader.BaseStream.Position - sizeof(uint);
            if (length <= 0 || length % RowSize != 0 || length / RowSize > items.Count || reader.ReadUInt32() != Magic)
                throw new InvalidDataException("Invalid EO item condition section.");
            for (long i = 0; i < length; i += RowSize)
            {
                uint id = reader.ReadUInt32();
                int prefab = reader.ReadUInt16();
                var row = new EoCargoCondition(reader.ReadSingle(), reader.ReadSingle(), reader.ReadByte(), reader.ReadByte() / 25f);
                if (!row.Valid || id == 0 || prefab == 0 || !items.TryGetValue(id, out var item) ||
                    item.PrefabIndex != prefab || EoCargoCondition.Tagged(item.ExtraValues) ||
                    item.Placement == ItemPlacementKind.Tombstone)
                    throw new InvalidDataException("Invalid EO condition or missing item.");
                item.ExtraValues = row.Append(item.ExtraValues);
            }
        }
    }
}
