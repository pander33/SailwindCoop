using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal static class PrefabInventoryWire
    {
        internal const int MaxGroups = 128, MaxTotalPrefabs = 8192, MaxBytes = 96 * 1024;

        private static void Check(ClientPrefabGroup group, HashSet<string> owners, HashSet<ushort> slots)
        {
            if (group == null || group.OwnerGuid == null || group.OwnerGuid.Trim() != group.OwnerGuid ||
                !owners.Add(group.OwnerGuid) || group.PrefabIndices == null || group.PrefabIndices.Length == 0 ||
                group.PrefabIndices.Length > MaxTotalPrefabs - slots.Count)
                throw new InvalidDataException("Invalid prefab group.");
            int last = 0;
            foreach (ushort id in group.PrefabIndices)
            {
                if (id <= last || !slots.Add(id)) throw new InvalidDataException("Invalid or duplicate prefab slot.");
                last = id;
            }
        }

        internal static void Write(NetDataWriter w, ClientPrefabGroup[] groups)
        {
            if (groups == null || groups.Length > MaxGroups) throw new InvalidDataException("Invalid prefab group count.");
            int start = w.Length;
            w.Put((ushort)groups.Length);
            var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var slots = new HashSet<ushort>();
            foreach (var group in groups)
            {
                Check(group, owners, slots);
                BubbleWire.PutBoundedString(w, group.OwnerGuid, BubbleWire.MaxSmallStringChars);
                BubbleWire.PutBoundedString(w, group.OwnerName, 64);
                BubbleWire.PutBoundedString(w, group.SampleItemName, 64);
                w.Put(group.CatalogDigest);
                w.Put((ushort)group.PrefabIndices.Length);
                foreach (ushort id in group.PrefabIndices) w.Put(id);
                if (w.Length - start > MaxBytes) throw new InvalidDataException("Prefab inventory exceeds byte limit.");
            }
        }

        internal static ClientPrefabGroup[] Read(NetDataReader r)
        {
            int start = r.AvailableBytes;
            int count = BubbleWire.ReadCheckedCount(r, MaxGroups, 18);
            var groups = new ClientPrefabGroup[count];
            var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var slots = new HashSet<ushort>();
            for (int i = 0; i < count; i++)
            {
                var group = groups[i] = new ClientPrefabGroup
                {
                    OwnerGuid = BubbleWire.ReadBoundedString(r, BubbleWire.MaxSmallStringChars),
                    OwnerName = BubbleWire.ReadBoundedString(r, 64),
                    SampleItemName = BubbleWire.ReadBoundedString(r, 64),
                };
                if (r.AvailableBytes < 10) throw new InvalidDataException("Truncated prefab group.");
                group.CatalogDigest = r.GetULong();
                int n = BubbleWire.ReadCheckedCount(r, MaxTotalPrefabs - slots.Count, 2);
                group.PrefabIndices = new ushort[n];
                for (int j = 0; j < n; j++) group.PrefabIndices[j] = r.GetUShort();
                Check(group, owners, slots);
                if (start - r.AvailableBytes > MaxBytes) throw new InvalidDataException("Prefab inventory exceeds byte limit.");
            }
            return groups;
        }
    }
}
