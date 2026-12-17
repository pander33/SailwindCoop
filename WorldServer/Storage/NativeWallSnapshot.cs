using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // WST8+NativeWallsV1 only. ItemRecord owns the sole pose. The relation
    // stores exactly which physical root and hull the accepted pose belongs to.
    internal static class NativeWallSnapshot
    {
        internal const int MaxActive = 4096;
        private const uint Magic = 0x314C4157; // WAL1
        private const int EntryBytes = 1 + 16 + 2 + 6 * 4;

        internal static void Write(BinaryWriter writer, WorldDatabase db)
        {
            if (!db.RequiresNativeWalls) throw new InvalidDataException("A legacy layout cannot store wall marks.");
            var rows = new SortedDictionary<uint, NativeWallMountMark>();
            foreach (var row in db.Items.Values)
            {
                if (row?.NativeWall == null) continue;
                if (rows.Count >= MaxActive || rows.ContainsKey(row.ItemId))
                    throw new InvalidDataException("Invalid native wall mark count or identity.");
                rows.Add(row.ItemId, row.NativeWall.Value);
            }
            Validate(db, rows);
            ValidateChildren(db);
            writer.Write(Magic);
            writer.Write(rows.Count);
            foreach (var mark in rows.Values)
            {
                writer.Write((byte)mark.Frame);
                writer.Write(mark.Vessel.ToByteArray());
                writer.Write(mark.Boat);
                writer.Write(mark.Generation);
                writer.Write(mark.HullPrefab);
                writer.Write(mark.Item);
                writer.Write(mark.Prefab);
                writer.Write(db.Items[mark.Item].ItemRevision);
                writer.Write(mark.MountedLifecycle);
            }
        }

        // Always immediately precedes the independently framed lamp section.
        internal static void Read(BinaryReader reader, WorldDatabase db)
        {
            long length = reader.BaseStream.Length - reader.BaseStream.Position;
            if (!db.RequiresNativeWalls || length < 16 || reader.ReadUInt32() != Magic)
                throw new InvalidDataException("Invalid wall section.");
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxActive || length < 16L + count * EntryBytes)
                throw new InvalidDataException("Invalid native wall section size.");
            var rows = new SortedDictionary<uint, NativeWallMountMark>();
            uint prior = 0;
            for (int i = 0; i < count; ++i)
            {
                var frame = (NativeWallFrame)reader.ReadByte();
                Guid vessel = new Guid(reader.ReadBytes(16));
                ushort boat = reader.ReadUInt16();
                uint generation = reader.ReadUInt32();
                int hull = reader.ReadInt32();
                uint item = reader.ReadUInt32();
                int prefab = reader.ReadInt32();
                uint revision = reader.ReadUInt32(), life = reader.ReadUInt32();
                if (item <= prior || !db.Items.TryGetValue(item, out var row) || row == null ||
                    row.NativeWall.HasValue || row.ItemRevision != revision)
                    throw new InvalidDataException("Wall section disagrees with the item records.");
                rows.Add(item, new NativeWallMountMark(frame, vessel, generation, item, prefab, life, boat, hull));
                prior = item;
            }
            Validate(db, rows);
            foreach (var row in rows) db.Items[row.Key].NativeWall = row.Value;
        }

        internal static void ValidateChildren(WorldDatabase db)
        {
            foreach (var item in db.Items.Values)
                if (item != null && item.Placement != ItemPlacementKind.Tombstone && item.ParentItemId != 0 &&
                    db.Items.TryGetValue(item.ParentItemId, out var parent) && parent?.NativeWall != null &&
                    (item.NativeSocket != NativeSocketKind.VanillaLamp ||
                     !NativeLampSocketPlacement.MatchesAttached(item, parent)))
                    throw new InvalidDataException("Native wall mount has an unrelated child.");
        }

        private static void Validate(WorldDatabase db, SortedDictionary<uint, NativeWallMountMark> rows)
        {
            foreach (var pair in rows)
                if (pair.Key > int.MaxValue || pair.Value.MountedLifecycle < 2 ||
                    !NativeWallPlacementPlanner.TryResolveMount(db, pair.Key, pair.Value, out _) ||
                    db.Items[pair.Key].ItemRevision < 2)
                    throw new InvalidDataException("Unresolvable native wall mount.");
        }
    }
}
