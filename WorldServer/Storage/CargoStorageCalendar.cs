using System;
using System.Collections.Generic;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // An independent sidecar keeps older world-state and join item schemas
    // readable. Join/bootstrap already carries the canonical accrued age.
    internal static class CargoStorageCalendar
    {
        private const string Key = "item:cargo_storage_calendar.v1";
        private const uint Magic = 0x31415343u; // CSA1

        internal static bool AdvanceAge(ItemRecord item, int previousDay, int day)
        {
            int since = item.CargoStorageLastCountedDay > 0 ?
                item.CargoStorageLastCountedDay : Math.Max(1, previousDay);
            item.CargoStorageLastCountedDay = Math.Max(since, day);
            long elapsed = (long)item.CargoStorageLastCountedDay - since;
            int age = (int)Math.Min(int.MaxValue, Math.Max(0, item.DaysInStorage) + elapsed);
            if (age == item.DaysInStorage) return false;
            item.DaysInStorage = age;
            return true;
        }

        internal static void Save(WorldDatabase db)
        {
            var rows = new List<ItemRecord>();
            foreach (var item in db.Items.Values)
                if (item.CargoStorageLastCountedDay > 0 && WorldServerHost.CargoCarrierIndex(item) >= 0)
                    rows.Add(item);
            if (rows.Count == 0) { db.Sidecars.Remove(Key); return; }
            rows.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));
            using var stream = new MemoryStream(4 + 8 * rows.Count);
            using var w = new BinaryWriter(stream);
            w.Write(Magic);
            foreach (var row in rows) { w.Write(row.ItemId); w.Write(row.CargoStorageLastCountedDay); }
            db.Sidecars[Key] = stream.ToArray();
        }

        internal static void Load(WorldDatabase db)
        {
            if (db.Sidecars.TryGetValue(Key, out var bytes))
            {
                if (bytes == null || bytes.Length < 4 || (bytes.Length - 4) % 8 != 0 ||
                    (bytes.Length - 4) / 8 > 1000000)
                    throw new InvalidDataException("Invalid cargo storage calendar length.");
                using var r = new BinaryReader(new MemoryStream(bytes, false));
                if (r.ReadUInt32() != Magic) throw new InvalidDataException("Invalid cargo storage calendar header.");
                uint previous = 0;
                while (r.BaseStream.Position < r.BaseStream.Length)
                {
                    uint id = r.ReadUInt32();
                    int day = r.ReadInt32();
                    if (id <= previous || day < 1) throw new InvalidDataException("Invalid cargo storage calendar row.");
                    previous = id;
                    if (db.Items.TryGetValue(id, out var item) && WorldServerHost.CargoCarrierIndex(item) >= 0)
                        item.CargoStorageLastCountedDay = day;
                }
            }
            foreach (var item in db.Items.Values)
                if (WorldServerHost.CargoCarrierIndex(item) >= 0)
                    item.DaysInStorage = Math.Max(0, item.DaysInStorage);
        }
    }
}
