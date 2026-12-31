using System;
using System.Collections.Generic;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // An unbound journal has no exact generation ID. Keep nonphysical facts
    // for the previously attributed cargo when its slot is closed. Nothing
    // here discovers, moves, deletes, or makes historical cargo sellable.
    internal static class LegacyMissionCargoFence
    {
        internal const int DetachedProjection = -2; // wire view only; -1 is ordinary trade goods
        internal const int MaxItems = 1000000; // the existing WorldDatabase item bound
        private const string Key = "legacy-native-freight-detached:v1";

        internal static bool Contains(WorldDatabase db, uint itemId)
        {
            if (!db.Sidecars.TryGetValue(Key, out byte[] bytes)) return false;
            Validate(bytes);
            int lo = 0, hi = bytes.Length / sizeof(uint) - 1;
            while (lo <= hi)
            {
                int i = lo + ((hi - lo) >> 1);
                uint candidate = ReadId(bytes, i * sizeof(uint));
                if (candidate == itemId) return true;
                if (candidate < itemId) lo = i + 1;
                else hi = i - 1;
            }
            return false;
        }

        internal static int ProjectSlot(WorldDatabase db, ItemRecord item) =>
            item.MissionIndex >= 0 && Contains(db, item.ItemId) ? DetachedProjection : item.MissionIndex;

        internal static void Record(WorldDatabase db, uint[] retired)
        {
            if (retired.Length == 0) return;
            SortedSet<uint> ids = Read(db);
            ids.UnionWith(retired);
            Write(db, ids);
        }

        /// <summary>An admin made them cargo of an open mission again.</summary>
        internal static void Release(WorldDatabase db, IEnumerable<uint> released)
        {
            SortedSet<uint> ids = Read(db);
            int before = ids.Count;
            ids.ExceptWith(released);
            if (ids.Count == before) return;
            if (ids.Count == 0) db.Sidecars.Remove(Key);
            else Write(db, ids);
        }

        private static SortedSet<uint> Read(WorldDatabase db)
        {
            var ids = new SortedSet<uint>();
            if (!db.Sidecars.TryGetValue(Key, out byte[] bytes)) return ids;
            Validate(bytes);
            for (int i = 0; i < bytes.Length; i += sizeof(uint)) ids.Add(ReadId(bytes, i));
            return ids;
        }

        private static void Write(WorldDatabase db, SortedSet<uint> ids)
        {
            using var stream = new MemoryStream(ids.Count * sizeof(uint));
            using var writer = new BinaryWriter(stream);
            foreach (uint id in ids) writer.Write(id);
            db.Sidecars[Key] = stream.ToArray();
        }

        private static void Validate(byte[] bytes)
        {
            if (bytes == null || bytes.Length % sizeof(uint) != 0)
                throw new InvalidDataException("Invalid legacy freight fence.");
        }

        private static uint ReadId(byte[] bytes, int i) =>
            bytes[i] | ((uint)bytes[i + 1] << 8) | ((uint)bytes[i + 2] << 16) | ((uint)bytes[i + 3] << 24);
    }
}
