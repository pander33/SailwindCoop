using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static class ItemTemplateWireTests
    {
        internal static void Run(List<string> failures)
        {
            void Check(bool ok, string what) { if (!ok) failures.Add("Item report: " + what); }
            ItemTemplate Item(int i) => new ItemTemplate
            {
                Prefab = i, SavedId = i, Component = "ShipItemMod", Name = "Предмет " + i, Health = i * 0.1f, Amount = i / 3f,
                Footprint = 1.25f, HasExtras = i % 2 == 0,
            };
            foreach (int count in new[] { 0, 1, 64, 65, 1024 })
            {
                var rows = Enumerable.Range(1, count).Select(Item).ToList();
                var parts = ItemTemplateWire.Encode(rows);
                Check(parts.Count == Math.Max(1, (count + 63) / 64), count + " rows: number of parts");
                var read = new List<ItemTemplate>();
                for (int i = 0; i < parts.Count; i++)
                {
                    bool ok = ItemTemplateWire.TryRead(parts[i], out int part, out int total, out var some);
                    Check(ok && part == i && total == parts.Count, count + " rows: part " + i);
                    if (ok) read.AddRange(some);
                    Check(parts[i].Length < 16 * 1024, "a part stays small");
                }
                Check(read.Count == count && read.Zip(rows, (a, b) => a.SameAs(b) && a.Footprint == b.Footprint).All(same => same), count + " rows survive");
            }
            bool threw = false;
            try { ItemTemplateWire.Encode(Enumerable.Range(1, 1025).Select(Item).ToList()); } catch (ArgumentException) { threw = true; }
            Check(threw, "1025 rows are refused");

            byte[] valid = ItemTemplateWire.Encode(new[] { Item(5), Item(6) })[0];
            bool Reads(byte[] bytes) => ItemTemplateWire.TryRead(bytes, out _, out _, out _);
            void Refused(string what, Action<byte[]> change)
            {
                byte[] copy = (byte[])valid.Clone();
                change(copy);
                Check(!Reads(copy), what + " is refused");
            }
            Check(Reads(valid), "the valid part is read");
            Check(!Reads(null) && !Reads(new byte[0]) && !Reads(valid.Take(valid.Length - 1).ToArray()), "a truncated part is refused");
            Check(!Reads(valid.Concat(new byte[] { 0 }).ToArray()), "trailing data is refused");
            Refused("another version", b => b[0] = 2);
            Refused("part beyond the total", b => b[1] = 1);
            Refused("no parts", b => b[2] = 0);
            Refused("too many parts", b => b[2] = 17);
            Refused("prefab 0", b => b[4] = b[5] = 0);
            // Row: prefab 2, saved id 2, extras 1, then the three numbers.
            Refused("not a number", b => BitConverter.GetBytes(float.NaN).CopyTo(b, 9));
            Refused("an infinite number", b => BitConverter.GetBytes(float.PositiveInfinity).CopyTo(b, 13));
            Refused("a negative number", b => BitConverter.GetBytes(-1f).CopyTo(b, 17));
            Refused("extras 2", b => b[8] = 2);
            Check(!Reads(ItemTemplateWire.Encode(new[] { Item(5), Item(5) })[0]), "a repeated prefab is refused");

            // One odd mod item must not cost the player the whole report.
            var odd = Item(7);
            odd.Health = float.NaN; odd.Amount = -3f; odd.Footprint = float.PositiveInfinity; odd.SavedId = -1; odd.Name = new string('ж', 200); odd.HasExtras = false;
            Check(ItemTemplateWire.TryRead(ItemTemplateWire.Encode(new[] { odd })[0], out _, out _, out var fixedRows) && fixedRows[0].HasExtras &&
                fixedRows[0].SavedId == 0 && fixedRows[0].Health == 0f && fixedRows[0].Name == new string('ж', 48), "an odd item is sent as one with an unknown start state");
        }
    }
}
