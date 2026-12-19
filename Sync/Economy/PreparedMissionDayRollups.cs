using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // Private prepared-freight day details. The retained facts and the actual
    // native sheets displaying them have independent lifetimes (clock rewind
    // moves the view, while native midnight moves DaySheet object references).
    internal sealed class PreparedMissionDayRollups
    {
        private const int MissionCategory = (int)TransactionCategory.mission;
        private readonly List<Fact> _retained = new List<Fact>();
        private PreparedMissionBook.Receipt[] _recent = Array.Empty<PreparedMissionBook.Receipt>();
        private ulong _bookOperation;
        private int _serverDay;
        private readonly RegionView[] _views = new RegionView[PreparedMissionBook.Regions];

        private struct Fact
        {
            internal PreparedMissionBook.Totals Total;
            internal bool Aggregate;
        }

        private struct Credit
        {
            internal int Day, Expected, Actual, WrittenProfit, WrittenExpense;
            internal ulong Through;
            internal bool Synthetic; // this archive sheet was made by us, not the native ledger
        }

        private sealed class RegionView
        {
            internal DaySheet[] Layout;
            internal DaySheet Head;
            // Only stamps for currently visible sheets survive a reconciliation.
            internal readonly Dictionary<DaySheet, Credit> Credits = new Dictionary<DaySheet, Credit>();
        }

        private PreparedMissionDayRollups()
        {
            for (int c = 0; c < _views.Length; c++) _views[c] = new RegionView();
        }

        internal PreparedMissionDayRollups Copy()
        {
            var copy = new PreparedMissionDayRollups { _bookOperation = _bookOperation, _recent = _recent, _serverDay = _serverDay };
            copy._retained.AddRange(_retained);
            for (int c = 0; c < _views.Length; c++)
            {
                copy._views[c].Layout = _views[c].Layout;
                copy._views[c].Head = _views[c].Head;
                foreach (var claim in _views[c].Credits) copy._views[c].Credits.Add(claim.Key, claim.Value);
            }
            return copy;
        }

        internal static PreparedMissionDayRollups Stage(PreparedMissionBook book, ulong? after,
            PreparedMissionDayRollups previous, DaySheet[][] sheets, DaySheet[] lifetime, int serverDay)
        {
            var staged = after.HasValue && previous != null ? previous.Copy() : new PreparedMissionDayRollups();
            if (after.HasValue)
            {
                foreach (var row in book.Recent)
                    if (row.Operation > after.Value)
                        lifetime[row.Region] = WithMissionTotals(lifetime[row.Region], row.Expected, row.Actual - row.Expected);
            }
            else
            {
                for (int c = 0; c < lifetime.Length; c++)
                {
                    var all = book.AllTime[c];
                    lifetime[c] = WithMissionTotals(lifetime[c], all.Expected, all.Actual - all.Expected);
                }
            }

            staged.Retain(book);
            staged.Flush(sheets, serverDay);
            return staged;
        }

        private void Retain(PreparedMissionBook book)
        {
            _retained.Clear();
            _bookOperation = book.LastOperation;
            _recent = book.Recent.ToArray();
            foreach (var row in book.Days) _retained.Add(new Fact { Total = row, Aggregate = true });
            foreach (var row in _recent)
            {
                int at = _retained.FindIndex(f => f.Total.Day == row.Day && f.Total.Region == row.Region);
                if (at < 0)
                    _retained.Add(new Fact { Total = new PreparedMissionBook.Totals
                    { Day = row.Day, Region = row.Region, Expected = row.Expected, Actual = row.Actual } });
                else if (!_retained[at].Aggregate)
                {
                    var fact = _retained[at];
                    fact.Total.Expected = PreparedMissionBook.Add(fact.Total.Expected, row.Expected);
                    fact.Total.Actual = PreparedMissionBook.Add(fact.Total.Actual, row.Actual);
                    _retained[at] = fact;
                }
            }
            // Prefer newer calendar days when the native archive has limited space.
            _retained.Sort((a, b) => b.Total.Day.CompareTo(a.Total.Day));
        }

        internal bool CanFlush(DayLog[] logs, int serverDay)
        {
            if (_retained.Count == 0)
            {
                bool hasCredits = false;
                for (int c = 0; c < _views.Length; c++) hasCredits |= _views[c].Credits.Count != 0;
                if (!hasCredits) return false;
            }
            if (serverDay != _serverDay) return true;
            // A regular Unity tick does not scan or allocate the day archive.
            // NewDaySheet shifts it in place, but always creates a new head.
            for (int c = 0; c < _views.Length; c++)
            {
                var layout = logs[c]?.daySheets;
                if (!ReferenceEquals(layout, _views[c].Layout) ||
                    layout != null && layout.Length != 0 && !ReferenceEquals(layout[0], _views[c].Head))
                    return true;
            }
            return false;
        }

        internal void Flush(DaySheet[][] sheets, int serverDay)
        {
            if (serverDay > 0)
                for (int c = 0; c < _views.Length; c++)
                    HideOutsideWindow(sheets[c], _views[c], serverDay);
            foreach (var fact in _retained)
                ReconcileDay(fact, sheets[fact.Total.Region], _views[fact.Total.Region], serverDay);

            _serverDay = serverDay;
            for (int c = 0; c < _views.Length; c++)
            {
                var layout = sheets[c];
                var view = _views[c];
                view.Layout = layout;
                view.Head = layout != null && layout.Length != 0 ? layout[0] : null;
                if (view.Credits.Count == 0) continue;
                var evicted = new List<DaySheet>();
                foreach (var claim in view.Credits)
                    if (layout == null || Array.IndexOf(layout, claim.Key) < 0) evicted.Add(claim.Key);
                foreach (var old in evicted) view.Credits.Remove(old);
            }
        }

        private static void HideOutsideWindow(DaySheet[] sheets, RegionView view, int serverDay)
        {
            if (sheets == null || view.Credits.Count == 0) return;
            for (int i = 0; i < sheets.Length; i++)
            {
                var sheet = sheets[i];
                if (sheet == null || sheet.day <= serverDay && (long)serverDay - sheet.day < sheets.Length ||
                    !view.Credits.TryGetValue(sheet, out var credit) || credit.Day != sheet.day) continue;
                // Native Last Days sums every sheet, even a future sheet
                // remaining at [0] after rewind. Withdraw only our own delta.
                DetachCredit(sheets, view, i, credit);
            }
        }

        private static void DetachCredit(DaySheet[] sheets, RegionView view, int at, Credit credit)
        {
            var source = sheets[at];
            sheets[at] = at > 0 && credit.Synthetic && IsPureProjection(source, credit) ? null :
                WithMissionTotals(source, -credit.WrittenProfit, -credit.WrittenExpense);
            view.Credits.Remove(source);
        }

        private void ReconcileDay(Fact fact, DaySheet[] sheets, RegionView view, int serverDay)
        {
            var row = fact.Total;
            if (serverDay <= 0 || row.Day > serverDay || sheets == null || sheets.Length == 0 || sheets[0] == null ||
                (long)serverDay - row.Day >= sheets.Length) return;
            bool today = row.Day == serverDay;
            // Never install a replacement head or insert a second copy of the
            // pre-midnight head while the native calendar is catching up.
            if (today ? sheets[0].day != row.Day : sheets[0].day == row.Day) return;

            int target = today ? 0 : Array.FindIndex(sheets, 1, x => x != null && x.day == row.Day);
            bool synthetic = target < 0;
            if (synthetic)
            {
                target = ReservePastSlot(sheets, view, serverDay, row.Day);
                if (target < 0) return; // no free row: keep native transactions rather than evict them
                sheets[target] = new DaySheet { day = row.Day };
            }

            int prior = FindCredit(sheets, view, row.Day, target, out var old);
            int expected = row.Expected, actual = row.Actual;
            if (prior >= 0 && !fact.Aggregate)
            {
                // Receipt-tail compaction is not a debit. Preserve a surviving
                // native sheet's exact credited history and apply only newer
                // retained receipts. A rebuilt sheet has only retained facts.
                expected = old.Expected;
                actual = old.Actual;
                foreach (var receipt in _recent)
                {
                    if (receipt.Region != row.Region || receipt.Day != row.Day || receipt.Operation <= old.Through) continue;
                    expected = PreparedMissionBook.Add(expected, receipt.Expected);
                    actual = PreparedMissionBook.Add(actual, receipt.Actual);
                }
            }

            if (prior >= 0 && prior != target)
                DetachCredit(sheets, view, prior, old);

            var basis = sheets[target];
            bool updating = prior == target;
            if (updating && old.Expected == expected && old.Actual == actual)
            {
                old.Through = _bookOperation;
                view.Credits[basis] = old;
                return;
            }
            ValidateLayout(basis);
            int baseProfit = PreparedMissionBook.Add(basis.profits[MissionCategory], updating ? -old.WrittenProfit : 0);
            int baseExpense = PreparedMissionBook.Add(basis.expenses[MissionCategory], updating ? -old.WrittenExpense : 0);
            int profit = PreparedMissionBook.Add(baseProfit, expected);
            int expense = PreparedMissionBook.Add(baseExpense, actual - expected);
            var next = SetMissionTotals(basis, profit, expense);
            view.Credits.Remove(basis);
            view.Credits.Add(next, new Credit { Day = row.Day, Expected = expected, Actual = actual, Through = _bookOperation,
                WrittenProfit = profit - baseProfit, WrittenExpense = expense - baseExpense,
                Synthetic = synthetic || updating && old.Synthetic });
            sheets[target] = next;
        }

        private static int FindCredit(DaySheet[] sheets, RegionView view, int day, int target, out Credit credit)
        {
            if (view.Credits.TryGetValue(sheets[target], out credit) && credit.Day == day) return target;
            for (int i = 0; i < sheets.Length; i++)
                if (sheets[i] != null && sheets[i].day == day &&
                    view.Credits.TryGetValue(sheets[i], out credit) && credit.Day == day) return i;
            credit = default;
            return -1;
        }

        private static int ReservePastSlot(DaySheet[] sheets, RegionView view, int serverDay, int day)
        {
            int free = Array.FindIndex(sheets, 1, x => x == null);
            if (free < 0)
            {
                for (int i = sheets.Length - 1; i > 0; i--)
                {
                    var old = sheets[i];
                    if (old.day <= serverDay && (long)serverDay - old.day < sheets.Length) continue;
                    bool ourSummary = view.Credits.TryGetValue(old, out var claim) && claim.Synthetic &&
                        claim.Day == old.day && IsPureProjection(old, claim);
                    if (!ourSummary && !IsPureProjection(old, default)) continue;
                    // Reclaim a hidden empty row or our own hidden summary,
                    // never a row that carries another native transaction.
                    view.Credits.Remove(old);
                    free = i;
                    break;
                }
                if (free < 0) return -1;
            }

            int at = 1;
            while (at < free && sheets[at] != null && sheets[at].day <= serverDay && sheets[at].day > day) at++;
            if (at < free) Array.Copy(sheets, at, sheets, at + 1, free - at);
            return at;
        }

        private static bool IsPureProjection(DaySheet sheet, Credit credit)
        {
            ValidateLayout(sheet);
            for (int i = 0; i < sheet.profits.Length; i++)
                if (sheet.profits[i] != (i == MissionCategory ? credit.WrittenProfit : 0)) return false;
            for (int i = 0; i < sheet.expenses.Length; i++)
                if (sheet.expenses[i] != (i == MissionCategory ? credit.WrittenExpense : 0)) return false;
            return true;
        }

        private static void ValidateLayout(DaySheet basis)
        {
            if (basis.profits == null || basis.expenses == null || basis.profits.Length <= MissionCategory ||
                basis.expenses.Length <= MissionCategory) throw new InvalidDataException("Unrecognized native day sheet layout.");
        }

        private static DaySheet WithMissionTotals(DaySheet basis, int profitDelta, int expenseDelta)
        {
            ValidateLayout(basis);
            return SetMissionTotals(basis, PreparedMissionBook.Add(basis.profits[MissionCategory], profitDelta),
                PreparedMissionBook.Add(basis.expenses[MissionCategory], expenseDelta));
        }

        private static DaySheet SetMissionTotals(DaySheet basis, int profit, int expense)
        {
            var next = new DaySheet { day = basis.day, profits = (int[])basis.profits.Clone(), expenses = (int[])basis.expenses.Clone() };
            next.profits[MissionCategory] = profit;
            next.expenses[MissionCategory] = expense;
            return next;
        }
    }
}
