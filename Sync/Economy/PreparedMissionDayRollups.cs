using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // Private prepared-freight day details. Only these details depend on the
    // calendar. Mission rows and all-time amounts have their own operation cut.
    internal sealed class PreparedMissionDayRollups
    {
        private const int MissionCategory = (int)TransactionCategory.mission;
        private readonly List<PreparedMissionBook.Totals> _pending = new List<PreparedMissionBook.Totals>();

        internal PreparedMissionDayRollups Copy()
        {
            var copy = new PreparedMissionDayRollups();
            copy._pending.AddRange(_pending);
            return copy;
        }

        internal static PreparedMissionDayRollups Stage(PreparedMissionBook book, ulong? after,
            PreparedMissionDayRollups previous, DaySheet[][] sheets, DaySheet[] lifetime, int serverDay)
        {
            var staged = after.HasValue && previous != null ? previous.Copy() : new PreparedMissionDayRollups();
            if (after.HasValue)
            {
                foreach (var row in book.Recent)
                {
                    if (row.Operation <= after.Value) continue;
                    lifetime[row.Region] = WithMissionTotals(lifetime[row.Region], row.Expected, row.Actual);
                    staged.Add(ReceiptDay(row));
                }
            }
            else
            {
                for (int c = 0; c < lifetime.Length; c++)
                {
                    var all = book.AllTime[c];
                    lifetime[c] = WithMissionTotals(lifetime[c], all.Expected, all.Actual);
                }
                staged._pending.AddRange(book.Days);
                // Old future dates may occupy the day rollups after rewind.
                // Add only retained receipts for a date with no aggregate.
                foreach (var row in book.Recent)
                    if (!book.Days.Exists(day => day.Day == row.Day && day.Region == row.Region))
                        staged.Add(ReceiptDay(row));
            }

            staged.Flush(sheets, serverDay);
            // At most the day rollup keys plus the retained receipt keys can
            // wait for native rotation. Never reconstruct any discarded facts.
            staged._pending.RemoveAll(row =>
                !book.Days.Exists(day => day.Day == row.Day && day.Region == row.Region) &&
                !book.Recent.Exists(day => day.Day == row.Day && day.Region == row.Region));
            return staged;
        }

        private static PreparedMissionBook.Totals ReceiptDay(PreparedMissionBook.Receipt row) =>
            new PreparedMissionBook.Totals { Day = row.Day, Region = row.Region, Expected = row.Expected, Actual = row.Actual };

        private void Add(PreparedMissionBook.Totals row)
        {
            int at = _pending.FindIndex(x => x.Day == row.Day && x.Region == row.Region);
            if (at < 0) _pending.Add(row);
            else
            {
                row.Expected = PreparedMissionBook.Add(_pending[at].Expected, row.Expected);
                row.Actual = PreparedMissionBook.Add(_pending[at].Actual, row.Actual);
                _pending[at] = row;
            }
        }

        private enum DaySlot { Wait, Expired, Today, Past }

        private static DaySlot Classify(DaySheet[] sheets, int serverDay, int day)
        {
            if (serverDay <= 0 || day > serverDay || sheets == null || sheets.Length == 0 || sheets[0] == null)
                return DaySlot.Wait;
            int nativeDay = sheets[0].day;
            if (day == serverDay) return nativeDay == day ? DaySlot.Today : DaySlot.Wait;
            if ((long)serverDay - day >= sheets.Length) return DaySlot.Expired;
            // A pre-midnight sheet still at [0] must rotate before we can
            // count that date as history; inserting it now would duplicate it.
            return nativeDay == day ? DaySlot.Wait : DaySlot.Past;
        }

        internal bool CanFlush(DayLog[] logs, int serverDay)
        {
            foreach (var row in _pending)
                if (Classify(logs[row.Region]?.daySheets, serverDay, row.Day) != DaySlot.Wait) return true;
            return false;
        }

        internal void Flush(DaySheet[][] sheets, int serverDay)
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                var row = _pending[i];
                var region = sheets[row.Region];
                switch (Classify(region, serverDay, row.Day))
                {
                    case DaySlot.Wait: continue;
                    case DaySlot.Today:
                        region[0] = WithMissionTotals(region[0], row.Expected, row.Actual);
                        break;
                    case DaySlot.Past:
                        AddPastDay(region, row, serverDay);
                        break;
                }
                _pending.RemoveAt(i--);
            }
        }

        private static void AddPastDay(DaySheet[] sheets, PreparedMissionBook.Totals row, int serverDay)
        {
            int existing = Array.FindIndex(sheets, 1, x => x != null && x.day == row.Day);
            if (existing >= 0)
            {
                sheets[existing] = WithMissionTotals(sheets[existing], row.Expected, row.Actual);
                return;
            }
            int at = 1;
            // A rewind leaves previously native future dates in the archive.
            // They cannot crowd a newly visible past day out of the fixed tail.
            while (at < sheets.Length && sheets[at] != null &&
                sheets[at].day <= serverDay && sheets[at].day > row.Day) at++;
            if (at >= sheets.Length) return;
            if (at + 1 < sheets.Length)
                Array.Copy(sheets, at, sheets, at + 1, sheets.Length - at - 1);
            sheets[at] = WithMissionTotals(new DaySheet { day = row.Day }, row.Expected, row.Actual);
        }

        private static DaySheet WithMissionTotals(DaySheet basis, int expected, int actual)
        {
            if (basis.profits == null || basis.expenses == null || basis.profits.Length <= MissionCategory ||
                basis.expenses.Length <= MissionCategory) throw new InvalidDataException("Unrecognized native day sheet layout.");
            var next = new DaySheet { day = basis.day, profits = (int[])basis.profits.Clone(), expenses = (int[])basis.expenses.Clone() };
            next.profits[MissionCategory] = PreparedMissionBook.Add(next.profits[MissionCategory], expected);
            next.expenses[MissionCategory] = PreparedMissionBook.Add(next.expenses[MissionCategory], actual - expected);
            return next;
        }
    }
}
