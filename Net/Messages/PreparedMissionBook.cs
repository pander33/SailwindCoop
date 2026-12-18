using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    // Private display-only ledger for prepared freight. Wallet, reputation and
    // mission progress are independent canonical projections; none are replayed here.
    internal sealed partial class PreparedMissionBook
    {
        internal const int RecentLimit = 32, MissionRows = 10, DayRows = 20, Regions = 4;
        internal const int MaxBytes = 8192, NameBytes = 96;
        private const uint Magic = 0x31484D50u; // PMH1

        internal struct Receipt
        {
            public ulong Operation;
            public int Day, Prefab, Region, Expected, Actual, Reputation, Count;
            public string Destination;
        }

        internal struct Totals
        {
            public int Day, Region, Expected, Actual;
        }

        internal ulong DiscardedThrough;
        internal readonly List<Receipt> Recent = new List<Receipt>();
        internal readonly List<Receipt> Missions = new List<Receipt>(); // newest grouped row first
        internal readonly List<Totals> Days = new List<Totals>();       // newest distinct days per currency first
        internal readonly Totals[] AllTime = new Totals[Regions];
        internal ulong LastOperation => Recent.Count > 0 ? Recent[Recent.Count - 1].Operation : 0;
        internal bool CanResume(ulong from) => from >= DiscardedThrough && from <= LastOperation &&
            (from == DiscardedThrough || Recent.Exists(x => x.Operation == from));

        internal void Append(Receipt entry)
        {
            if (entry.Operation == 0 || !ValidReceipt(entry, single: true))
                throw new InvalidDataException("Invalid prepared mission receipt.");
            if (entry.Operation <= LastOperation) return;
            Recent.Add(entry);
            if (Recent.Count > RecentLimit)
            {
                DiscardedThrough = Recent[0].Operation;
                Recent.RemoveAt(0);
            }

            if (Missions.Count != 0 && SameRow(Missions[0], entry))
            {
                var old = Missions[0];
                entry.Expected = Add(old.Expected, entry.Expected);
                entry.Actual = Add(old.Actual, entry.Actual);
                entry.Reputation = Add(old.Reputation, entry.Reputation);
                entry.Count = Add(old.Count, entry.Count);
                Missions[0] = entry;
            }
            else
            {
                Missions.Insert(0, entry);
                if (Missions.Count > MissionRows) Missions.RemoveAt(Missions.Count - 1);
            }

            // Rollups use the original single event, not its grouped MissionLog row.
            entry = Recent[Recent.Count - 1];
            int i = Days.FindIndex(x => x.Day == entry.Day && x.Region == entry.Region);
            if (i < 0)
                Days.Add(new Totals { Day = entry.Day, Region = entry.Region, Expected = entry.Expected, Actual = entry.Actual });
            else
            {
                var day = Days[i];
                day.Expected = Add(day.Expected, entry.Expected);
                day.Actual = Add(day.Actual, entry.Actual);
                Days[i] = day;
            }
            Days.Sort((a, b) => a.Day != b.Day ? b.Day.CompareTo(a.Day) : a.Region.CompareTo(b.Region));
            int seen = 0;
            for (int j = 0; j < Days.Count; j++)
            {
                if (Days[j].Region != entry.Region) continue;
                if (++seen > DayRows) Days.RemoveAt(j--);
            }
            AllTime[entry.Region].Expected = Add(AllTime[entry.Region].Expected, entry.Expected);
            AllTime[entry.Region].Actual = Add(AllTime[entry.Region].Actual, entry.Actual);
        }

        internal static bool SameRow(Receipt a, Receipt b) =>
            a.Day == b.Day && a.Prefab == b.Prefab && a.Region == b.Region && a.Destination == b.Destination;

        internal static int Add(int a, int b) => (int)Math.Min(int.MaxValue, Math.Max(int.MinValue, (long)a + b));

        internal byte[] Encode()
        {
            using var stream = new MemoryStream(2048);
            using var w = new BinaryWriter(stream, Encoding.UTF8, true);
            w.Write(Magic);
            w.Write(DiscardedThrough);
            w.Write((byte)Recent.Count);
            foreach (var row in Recent) WriteReceipt(w, row);
            w.Write((byte)Missions.Count);
            foreach (var row in Missions) WriteReceipt(w, row);
            w.Write((byte)Days.Count);
            foreach (var day in Days)
            {
                w.Write(day.Day);
                w.Write((byte)day.Region);
                w.Write(day.Expected);
                w.Write(day.Actual);
            }
            foreach (var total in AllTime) { w.Write(total.Expected); w.Write(total.Actual); }
            w.Flush();
            if (stream.Length > MaxBytes) throw new InvalidDataException("Prepared mission history exceeds the size limit.");
            return stream.ToArray();
        }

        internal static PreparedMissionBook Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length > MaxBytes) throw new InvalidDataException("Invalid prepared mission history size.");
            using var stream = new MemoryStream(bytes, false);
            using var r = new BinaryReader(stream, Encoding.UTF8, true);
            if (r.ReadUInt32() != Magic) throw new InvalidDataException("Unknown prepared mission history format.");
            var book = new PreparedMissionBook { DiscardedThrough = r.ReadUInt64() };
            int n = ReadCount(r, RecentLimit);
            ulong previous = book.DiscardedThrough;
            for (int i = 0; i < n; i++)
            {
                var receipt = ReadReceipt(r, single: true);
                if (receipt.Operation <= previous) throw new InvalidDataException("Unordered prepared mission receipts.");
                previous = receipt.Operation;
                book.Recent.Add(receipt);
            }
            if (n == 0 && book.DiscardedThrough != 0) throw new InvalidDataException("Missing prepared mission receipt tail.");
            n = ReadCount(r, MissionRows);
            ulong next = ulong.MaxValue;
            for (int i = 0; i < n; i++)
            {
                var row = ReadReceipt(r, single: false);
                if (row.Operation >= next || row.Operation > book.LastOperation)
                    throw new InvalidDataException("Unordered prepared mission rows.");
                next = row.Operation;
                book.Missions.Add(row);
            }
            n = ReadCount(r, DayRows * Regions);
            var count = new int[Regions];
            var seen = new HashSet<long>();
            for (int i = 0; i < n; i++)
            {
                var row = new Totals { Day = r.ReadInt32(), Region = r.ReadByte(), Expected = r.ReadInt32(), Actual = r.ReadInt32() };
                if (row.Day < 1 || row.Region >= Regions || !ValidAmounts(row.Expected, row.Actual) ||
                    ++count[row.Region] > DayRows || !seen.Add(((long)row.Day << 8) | (byte)row.Region))
                    throw new InvalidDataException("Invalid prepared mission day rollup.");
                book.Days.Add(row);
            }
            for (int i = 0; i < Regions; i++)
            {
                int expected = r.ReadInt32(), actual = r.ReadInt32();
                if (!ValidAmounts(expected, actual)) throw new InvalidDataException("Invalid lifetime freight totals.");
                book.AllTime[i] = new Totals { Region = i, Expected = expected, Actual = actual };
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing prepared mission history bytes.");
            return book;
        }

        private static bool ValidAmounts(int expected, int actual) => 0 <= actual && actual <= expected;

        private static bool ValidReceipt(Receipt row, bool single) =>
            row.Operation != 0 && row.Day >= 1 && row.Prefab > 0 && row.Region >= 0 && row.Region < Regions &&
            ValidAmounts(row.Expected, row.Actual) && row.Reputation >= 0 && row.Count >= 1 && (!single || row.Count == 1) &&
            !string.IsNullOrEmpty(row.Destination) && Encoding.UTF8.GetByteCount(row.Destination) <= NameBytes;

        private static int ReadCount(BinaryReader r, int max)
        {
            int n = r.ReadByte();
            if (n > max) throw new InvalidDataException("Too many prepared mission history rows.");
            return n;
        }

        private static void WriteReceipt(BinaryWriter w, Receipt row)
        {
            w.Write(row.Operation);
            w.Write(row.Day);
            w.Write(row.Prefab);
            w.Write((byte)row.Region);
            w.Write(row.Expected);
            w.Write(row.Actual);
            w.Write(row.Reputation);
            w.Write(row.Count);
            WriteName(w, row.Destination);
        }

        private static Receipt ReadReceipt(BinaryReader r, bool single)
        {
            var row = new Receipt
            {
                Operation = r.ReadUInt64(), Day = r.ReadInt32(), Prefab = r.ReadInt32(), Region = r.ReadByte(),
                Expected = r.ReadInt32(), Actual = r.ReadInt32(), Reputation = r.ReadInt32(), Count = r.ReadInt32(),
                Destination = ReadName(r),
            };
            if (!ValidReceipt(row, single)) throw new InvalidDataException("Invalid prepared mission history row.");
            return row;
        }

        internal static void WriteName(BinaryWriter w, string value)
        {
            byte[] name = Encoding.UTF8.GetBytes(value ?? "");
            if (name.Length < 1 || name.Length > NameBytes) throw new InvalidDataException("Invalid mission destination name.");
            w.Write((byte)name.Length);
            w.Write(name);
        }

        internal static string ReadName(BinaryReader r)
        {
            int n = ReadCount(r, NameBytes);
            byte[] name = r.ReadBytes(n);
            if (n < 1 || name.Length != n) throw new InvalidDataException("Truncated mission destination name.");
            return new UTF8Encoding(false, true).GetString(name);
        }
    }
}
