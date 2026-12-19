using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyPreparedMissionDays()
    {
        using (var vanilla = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        {
            var office = vanilla.MainModule.GetType("IslandMissionOffice").Methods.Single(m => m.Name == "AcceptMission");
            var reduce = vanilla.MainModule.GetType("Port").Methods.Single(m => m.Name == "ReduceDemand");
            bool ReadsQuantity(MethodDefinition m) => m.Body.Instructions.Any(i =>
                i.Operand is FieldReference f && f.DeclaringType.Name == "Mission" && f.Name == "goodCount");
            Assert(ReadsQuantity(office) && ReadsQuantity(reduce),
                "native supply and demand consume the Mission descriptor's quantity");
            var log = vanilla.MainModule.GetType("MissionLog").Methods.Single(m => m.Name == "AddToLog");
            Assert(log.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "PushListDown"),
                "native activity appends at the front rather than discarding entries dated earlier than a rewind");
        }
        using (var compiled = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var apply = compiled.MainModule.Types.Single(t => t.Name == "PreparedMissionLogProjection")
                .Methods.Single(m => m.Name == "Apply");
            var calls = apply.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToArray();
            Assert(Array.IndexOf(calls, "FlushPendingDays") >= 0 &&
                Array.IndexOf(calls, "FlushPendingDays") < Array.IndexOf(calls, "Stage"),
                "the duplicate-book branch can refresh the dated view without applying lifetime or the mission log again");
        }
        WithVanillaSaveTypes((plugin, save) =>
        {
            const BindingFlags allInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags staticInternal = BindingFlags.Static | BindingFlags.NonPublic;
            var daySheetType = save.Assembly.GetType("DaySheet", true);
            var logType = save.Assembly.GetType("DayLog", true);
            var gameDay = save.Assembly.GetType("GameState", true).GetField("day");
            int originalDay = (int)gameDay.GetValue(null);
            int mission = Convert.ToInt32(Enum.Parse(save.Assembly.GetType("TransactionCategory", true), "mission"));
            var sheetsField = logType.GetField("daySheets");
            var dayField = daySheetType.GetField("day");
            var profits = daySheetType.GetField("profits");
            var expenses = daySheetType.GetField("expenses");
            var bookType = plugin.GetType("SailwindCoop.Net.PreparedMissionBook", true);
            var receiptType = bookType.GetNestedType("Receipt", BindingFlags.NonPublic);
            var projector = plugin.GetType("SailwindCoop.Runtime.PreparedMissionDayRollups", true);
            var book = Activator.CreateInstance(bookType, true);
            var loggedMissionType = save.Assembly.GetType("LoggedMission", true);
            var missionDate = loggedMissionType.GetField("day");
            var missionReward = loggedMissionType.GetField("totalReward");
            var insertMission = plugin.GetType("SailwindCoop.Runtime.PreparedMissionLogProjection", true)
                .GetMethod("InsertMissionRow", staticInternal);

            object Sheet(int day, int otherProfit = 0)
            {
                var sheet = Activator.CreateInstance(daySheetType);
                dayField.SetValue(sheet, day);
                ((int[])profits.GetValue(sheet))[0] = otherProfit;
                return sheet;
            }
            Array Sheets(int headDay)
            {
                var regions = Array.CreateInstance(daySheetType.MakeArrayType(), 4);
                for (int c = 0; c < regions.Length; c++)
                {
                    var row = Array.CreateInstance(daySheetType, 20);
                    row.SetValue(Sheet(headDay, otherProfit: 7), 0);
                    regions.SetValue(row, c);
                }
                return regions;
            }
            Array Lifetime()
            {
                var totals = Array.CreateInstance(daySheetType, 4);
                for (int c = 0; c < totals.Length; c++) totals.SetValue(Sheet(0, otherProfit: 11), c);
                return totals;
            }
            Array FirstRegion(Array rows) => (Array)rows.GetValue(0);
            object Head(Array rows) => FirstRegion(rows).GetValue(0);
            int Date(object sheet) => (int)dayField.GetValue(sheet);
            int Profit(object sheet) => ((int[])profits.GetValue(sheet))[mission];
            int Expense(object sheet) => ((int[])expenses.GetValue(sheet))[mission];
            int CountDate(Array rows, int date) => FirstRegion(rows).Cast<object>().Count(x => x != null && Date(x) == date);
            object FindDate(Array rows, int date) => FirstRegion(rows).Cast<object>().Single(x => x != null && Date(x) == date);
            object Receipt(ulong op, int day, int expected, int actual, int region = 0)
            {
                var row = Activator.CreateInstance(receiptType);
                void Field(string name, object value) => receiptType.GetField(name).SetValue(row, value);
                Field("Operation", op); Field("Day", day); Field("Prefab", 55); Field("Region", region);
                Field("Expected", expected); Field("Actual", actual); Field("Destination", "Gold Rock"); Field("Count", 1);
                return row;
            }
            void Append(ulong op, int day, int expected, int actual, int region = 0) =>
                bookType.GetMethod("Append", allInstance).Invoke(book, new[] { Receipt(op, day, expected, actual, region) });
            void Insert(Array rows, object row) => insertMission.Invoke(null, new object[] { rows, row });
            int MissionDate(object row) => (int)missionDate.GetValue(row);
            object Stage(ulong? last, object previous, Array sheets, Array lifetime, int serverDay) =>
                projector.GetMethod("Stage", staticInternal).Invoke(null, new object[] { book, last, previous, sheets, lifetime, serverDay });
            void Flush(object pending, Array sheets, int serverDay) =>
                projector.GetMethod("Flush", allInstance).Invoke(pending, new object[] { sheets, serverDay });
            Array NativeLogs(Array sheets, Array lifetime)
            {
                var logs = Array.CreateInstance(logType, sheets.Length);
                for (int c = 0; c < logs.Length; c++)
                {
                    var log = Activator.CreateInstance(logType);
                    sheetsField.SetValue(log, sheets.GetValue(c));
                    logType.GetField("allTimeSheet").SetValue(log, lifetime.GetValue(c));
                    logs.SetValue(log, c);
                }
                return logs;
            }
            bool CanFlush(object projection, Array sheets, Array lifetime, int serverDay) =>
                (bool)projector.GetMethod("CanFlush", allInstance)
                    .Invoke(projection, new object[] { NativeLogs(sheets, lifetime), serverDay });
            void LogNativeMissionMoney(Array sheets, Array lifetime, int region, int amount)
            {
                var categoryType = save.Assembly.GetType("TransactionCategory", true);
                logType.GetMethod("LogTransaction", new[] { typeof(int), categoryType }).Invoke(
                    NativeLogs(sheets, lifetime).GetValue(region), new[] { (object)amount, Enum.ToObject(categoryType, mission) });
            }
            object NativeLastDays(Array sheets, Array lifetime, int region = 0)
            {
                var log = NativeLogs(sheets, lifetime).GetValue(region);
                logType.GetMethod("UpdateLastDays", allInstance).Invoke(log, null);
                return logType.GetField("lastDaysSheet").GetValue(log);
            }
            void AdvanceNative(Array sheets, int day)
            {
                gameDay.SetValue(null, day);
                foreach (Array rows in sheets)
                {
                    var nativeLog = Activator.CreateInstance(logType);
                    sheetsField.SetValue(nativeLog, rows);
                    logType.GetMethod("NewDaySheet").Invoke(nativeLog, null);
                }
            }

            try
            {
                // Market history from the new date can precede its control-channel
                // clock packet, and the native sheet can lag even after the clock.
                var sheets = Sheets(80);
                var all = Lifetime();
                Append(1, 80, 40, 35);
                Append(2, 81, 90, 85);
                var pending = Stage(null, null, sheets, all, 80);
                Assert(Profit(all.GetValue(0)) == 130 && Expense(all.GetValue(0)) == -10 &&
                    Date(Head(sheets)) == 80 && Profit(Head(sheets)) == 40 && CountDate(sheets, 81) == 0,
                    "Cold history counts both receipts all-time, but does not insert tomorrow over today's native sheet.");
                var beforeRotation = Head(sheets);
                Flush(pending, sheets, 81);
                Assert(ReferenceEquals(beforeRotation, Head(sheets)) && CountDate(sheets, 81) == 0,
                    "Receiving the clock is not enough while native index zero still refers to yesterday.");
                AdvanceNative(sheets, 81);
                Flush(pending, sheets, 81);
                Flush(pending, sheets, 81);
                Assert(CountDate(sheets, 81) == 1 && Date(Head(sheets)) == 81 && Profit(Head(sheets)) == 90 &&
                    Profit(FindDate(sheets, 80)) == 40 && ((int[])profits.GetValue(FindDate(sheets, 80)))[0] == 7 &&
                    Profit(all.GetValue(0)) == 130, "Real native midnight merges into one new day without duplicating either ledger.");

                // The operator rewinds the authoritative date. The game has not
                // relabelled its old head, but new work must remain visible.
                var staleHead = Head(sheets);
                ((int[])profits.GetValue(staleHead))[0] = 9; // independent native amount
                Append(3, 90, 99, 98);
                Append(4, 77, 10, 9);
                pending = Stage(2, pending, sheets, all, 77);
                Append(5, 77, 11, 11);
                Append(6, 76, 20, 19);
                pending = Stage(4, pending, sheets, all, 77);
                Assert(Profit(all.GetValue(0)) == 270 && Expense(all.GetValue(0)) == -13 &&
                    Date(Head(sheets)) == 81 && Profit(Head(sheets)) == 0 && ((int[])profits.GetValue(Head(sheets)))[0] == 9 &&
                    Profit(FindDate(sheets, 76)) == 20 && CountDate(sheets, 77) == 0 && CountDate(sheets, 90) == 0,
                    "Warm history progresses after rewind; withdrawing our future profit leaves the native date and non-mission amount intact.");
                AdvanceNative(sheets, 78);
                Flush(pending, sheets, 78);
                Flush(pending, sheets, 78);
                Assert(Date(Head(sheets)) == 78 && Profit(Head(sheets)) == 0 &&
                    Profit(FindDate(sheets, 77)) == 21 && CountDate(sheets, 90) == 0 && Profit(all.GetValue(0)) == 270,
                    "The resumed calendar receives the exact day bucket without applying lifetime twice.");

                var fresh = Sheets(77);
                var freshAll = Lifetime();
                Stage(null, null, fresh, freshAll, 77);
                Assert(Date(Head(fresh)) == 77 && Profit(Head(fresh)) == 21 &&
                    Profit(FindDate(fresh, 76)) == 20 && CountDate(fresh, 81) == 0 && CountDate(fresh, 90) == 0 &&
                    Profit(freshAll.GetValue(0)) == 270 && Expense(freshAll.GetValue(0)) == -13,
                    "A cold scene after rewind rebuilds matching historical days and all-time totals without waiting for a future date.");

                // The retained day rollups may all be ahead of a date rewind.
                // A new low day survives native rotation using its own recent
                // receipts, without needing that day in the older aggregates.
                book = Activator.CreateInstance(bookType, true);
                for (ulong op = 1; op <= 20; op++) Append(op, 100 + (int)op, 5, 5);
                var fullWarm = Sheets(120);
                var fullWarmAll = Lifetime();
                var fullPending = Stage(null, null, fullWarm, fullWarmAll, 120);
                Append(21, 77, 12, 11);
                fullPending = Stage(20, fullPending, fullWarm, fullWarmAll, 77);
                var fullCold = Sheets(77);
                var fullColdAll = Lifetime();
                Stage(null, null, fullCold, fullColdAll, 77);
                Assert(Profit(Head(fullCold)) == 12 && Expense(Head(fullCold)) == -1 &&
                    Profit(fullColdAll.GetValue(0)) == 112 && Profit(fullWarmAll.GetValue(0)) == 112 &&
                    CountDate(fullCold, 120) == 0 && CountDate(fullWarm, 77) == 0,
                    "Cold projection uses a retained current receipt absent from the future-only aggregates; warm history never relabels the head.");
                AdvanceNative(fullWarm, 78);
                Flush(fullPending, fullWarm, 78);
                Assert(CountDate(fullWarm, 77) == 1 && Profit(FindDate(fullWarm, 77)) == 12 && Date(Head(fullWarm)) == 78 &&
                    Profit(fullWarmAll.GetValue(0)) == 112, "A waiting current receipt is not forgotten just because all 20 day rollups are in the future.");

                // A capped activity list can also be full of future dates. The
                // newest operation after rewind is its first row, not discarded.
                var warmMissions = Array.CreateInstance(loggedMissionType, 10);
                for (ulong op = 1; op <= 10; op++) Insert(warmMissions, Receipt(op, 100 + (int)op, 5, 5));
                Insert(warmMissions, Receipt(11, 77, 9, 8));
                Assert(MissionDate(warmMissions.GetValue(0)) == 77 && MissionDate(warmMissions.GetValue(9)) == 102,
                    "A full warm native activity log keeps the newest operation after rewind.");
                Insert(warmMissions, Receipt(12, 105, 3, 3));
                Assert(MissionDate(warmMissions.GetValue(0)) == 105 && (int)missionReward.GetValue(warmMissions.GetValue(0)) == 8 &&
                    MissionDate(warmMissions.GetValue(9)) == 102 &&
                    warmMissions.Cast<object>().Count(row => MissionDate(row) == 105) == 1,
                    "Merging a revisited group moves exactly one row without discarding another receipt.");
                var coldMissions = Array.CreateInstance(loggedMissionType, 10);
                var savedMissionRows = ((System.Collections.IEnumerable)bookType.GetField("Missions", allInstance).GetValue(book))
                    .Cast<object>().Reverse().ToArray();
                foreach (var row in savedMissionRows) Insert(coldMissions, row);
                Assert(MissionDate(coldMissions.GetValue(0)) == 77 && MissionDate(coldMissions.GetValue(1)) == 120,
                    "Cold replay follows the server's receipt order even when the actual dates regress.");

                // Same book, same scene: day 23 was outside the day-55 window
                // when op 2 arrived. A date correction must not need op 3.
                book = Activator.CreateInstance(bookType, true);
                Append(1, 55, 17, 17);
                Append(2, 23, 31, 26);
                var rewindSheets = Sheets(55);
                var rewindAll = Lifetime();
                var rewind = Stage(null, null, rewindSheets, rewindAll, 55);
                Assert(CountDate(rewindSheets, 23) == 0 && Profit(rewindAll.GetValue(0)) == 48 &&
                    Profit(NativeLastDays(rewindSheets, rewindAll)) == 17 &&
                    !CanFlush(rewind, rewindSheets, rewindAll, 55) && CanFlush(rewind, rewindSheets, rewindAll, 24),
                    "A date change, not a new receipt or a stable Unity tick, reopens the retained dated view.");
                Flush(rewind, rewindSheets, 24);
                rewind = Stage(2, rewind, rewindSheets, rewindAll, 24);
                var coldAfterRewind = Sheets(24);
                var coldAfterRewindAll = Lifetime();
                Stage(null, null, coldAfterRewind, coldAfterRewindAll, 24);
                Assert(CountDate(rewindSheets, 23) == 1 && Profit(FindDate(rewindSheets, 23)) == 31 &&
                    Expense(FindDate(rewindSheets, 23)) == -5 && Profit(FindDate(coldAfterRewind, 23)) == 31 &&
                    Expense(FindDate(coldAfterRewind, 23)) == -5 && Profit(rewindAll.GetValue(0)) == 48 &&
                    Expense(rewindAll.GetValue(0)) == -5 && Date(Head(rewindSheets)) == 55 && Profit(Head(rewindSheets)) == 0 &&
                    ((int[])profits.GetValue(Head(rewindSheets)))[0] == 7 &&
                    Profit(NativeLastDays(rewindSheets, rewindAll)) == 31 &&
                    Profit(NativeLastDays(coldAfterRewind, coldAfterRewindAll)) == 31,
                    "Warm and cold agree on retained day 23 without touching the old native head or lifetime.");
                for (int i = 0; i < 2; i++)
                {
                    Flush(rewind, rewindSheets, 55);
                    Assert(Profit(NativeLastDays(rewindSheets, rewindAll)) == 17 && Profit(Head(rewindSheets)) == 17,
                        "the old current day restores once and the newly expired prepared day leaves Last Days");
                    Flush(rewind, rewindSheets, 24);
                    Assert(Profit(NativeLastDays(rewindSheets, rewindAll)) == 31 && Profit(Head(rewindSheets)) == 0,
                        "only the dates in the rewound window contribute prepared money");
                }
                Assert(Profit(FindDate(rewindSheets, 23)) == 31 && Expense(FindDate(rewindSheets, 23)) == -5 &&
                    Date(Head(rewindSheets)) == 55 && ((int[])profits.GetValue(Head(rewindSheets)))[0] == 7,
                    "Repeated calendar sweeps cannot double-credit a surviving sheet or relabel its native head.");
                for (int day = 25; day <= 55; day++)
                {
                    AdvanceNative(rewindSheets, day);
                    Flush(rewind, rewindSheets, day);
                }
                Assert(CountDate(rewindSheets, 23) == 0, "native rotation and expiration remove the original day-23 detail");
                Flush(rewind, rewindSheets, 24);
                Flush(rewind, rewindSheets, 24);
                Assert(Profit(FindDate(rewindSheets, 23)) == 31 && Expense(FindDate(rewindSheets, 23)) == -5 &&
                    Profit(rewindAll.GetValue(0)) == 48 && Date(Head(rewindSheets)) == 55 && Profit(Head(rewindSheets)) == 0,
                    "Retained facts can rebuild an evicted sheet once without inflating either today or all-time.");

                // When native revisits a date it can hold two sheets for it.
                // Transfer only the original prepared amounts into the new
                // head, keeping native income and expenses in both sheets.
                book = Activator.CreateInstance(bookType, true);
                Append(1, 23, 31, 26);
                Append(2, 23, 19, 16, region: 2);
                var revisited = Sheets(23);
                var revisitedAll = Lifetime();
                LogNativeMissionMoney(revisited, revisitedAll, 0, 7);
                LogNativeMissionMoney(revisited, revisitedAll, 0, -2);
                var original = Stage(null, null, revisited, revisitedAll, 23);
                LogNativeMissionMoney(revisited, revisitedAll, 0, 9); // vanilla writes into the same stamped object
                AdvanceNative(revisited, 24);
                Flush(original, revisited, 24);
                // The two clock frames can arrive in one poll, before the
                // day view observes the intermediate date 22.
                AdvanceNative(revisited, 23);
                LogNativeMissionMoney(revisited, revisitedAll, 0, 4);
                Assert(CanFlush(original, revisited, revisitedAll, 23), "the new native head forces reconciliation");
                Flush(original, revisited, 23);
                Flush(original, revisited, 23);
                var older = FirstRegion(revisited).GetValue(2);
                var otherCurrency = (Array)revisited.GetValue(2);
                Assert(CountDate(revisited, 23) == 2 && Date(older) == 23 && Profit(older) == 16 && Expense(older) == -2 &&
                    ((int[])profits.GetValue(older))[0] == 7 && Profit(Head(revisited)) == 35 && Expense(Head(revisited)) == -5 &&
                    Profit(otherCurrency.GetValue(0)) == 19 && Expense(otherCurrency.GetValue(0)) == -3 &&
                    Profit(otherCurrency.GetValue(2)) == 0 &&
                    Profit(revisitedAll.GetValue(0)) == 51 && Expense(revisitedAll.GetValue(0)) == -7 &&
                    Profit(revisitedAll.GetValue(2)) == 19 && Expense(revisitedAll.GetValue(2)) == -3,
                    "Only prepared money moves; native history, discounts, other currencies and lifetime keep their exact amounts.");

                // Native amounts cannot be displaced just to show a retained
                // historical bucket. The full archive is kept read-only here.
                var occupied = Sheets(55);
                var occupiedRegion = FirstRegion(occupied);
                for (int i = 1; i < occupiedRegion.Length; i++) occupiedRegion.SetValue(Sheet(55 - i, i), i);
                var nativeBefore = occupiedRegion.Clone();
                var occupiedAll = Lifetime();
                Stage(null, null, occupied, occupiedAll, 24);
                Assert(occupiedRegion.Cast<object>().SequenceEqual(((Array)nativeBefore).Cast<object>()) &&
                    Profit(occupiedAll.GetValue(0)) == 31 && CountDate(occupied, 23) == 0,
                    "A full archive of native sums is never overwritten by the prepared day detail.");

                // Old day 23 eventually disappears from both retention windows;
                // a previously unprojected, unretained amount cannot reappear.
                book = Activator.CreateInstance(bookType, true);
                Append(1, 23, 31, 26);
                var discardedSheets = Sheets(55);
                var discardedAll = Lifetime();
                var discarded = Stage(null, null, discardedSheets, discardedAll, 55);
                for (ulong op = 2; op <= 21; op++) Append(op, 100 + (int)op, 1, 1);
                discarded = Stage(1, discarded, discardedSheets, discardedAll, 55);
                for (ulong op = 22; op <= 53; op++) Append(op, 121, 1, 1);
                discarded = Stage(21, discarded, discardedSheets, discardedAll, 55);
                Flush(discarded, discardedSheets, 24);
                Assert(CountDate(discardedSheets, 23) == 0 && Profit(discardedAll.GetValue(0)) == 83 &&
                    Expense(discardedAll.GetValue(0)) == -5, "Do not reconstruct an unretained day; keep the independently credited lifetime.");
            }
            finally { gameDay.SetValue(null, originalDay); }
        });
    }
}
