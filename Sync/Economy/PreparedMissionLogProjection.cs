using System;
using System.IO;
using System.Runtime.CompilerServices;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    internal static class PreparedMissionLogProjection
    {
        internal enum Status { Applied, NotReady, NeedsNewScene }
        private const int MissionCategory = (int)TransactionCategory.mission;
        private sealed class Cursor
        {
            internal string World;
            internal ulong Epoch, Last;
            internal Guid Player;
            internal LoggedMission[] MissionRows;
            internal DayLog[] DayLogs;
        }

        // A fast reconnect replaces its link and subscriptions, not these native
        // arrays. A scene reload gives fresh arrays (or fresh MonoBehaviours).
        private static readonly ConditionalWeakTable<MissionLog, Cursor> Seen = new ConditionalWeakTable<MissionLog, Cursor>();

        internal static Status Apply(PreparedMissionBook book, string world, ulong epoch, Guid player)
        {
            var missionLog = MissionLog.instance;
            var dayLog = DayLogs.instance;
            if (missionLog == null || dayLog == null || missionLog.loggedMissions == null ||
                missionLog.loggedMissions.Length == 0 || dayLog.dayLogs == null || dayLog.dayLogs.Length != PreparedMissionBook.Regions ||
                PrefabsDirectory.instance == null || PrefabsDirectory.instance.directory == null)
                return Status.NotReady;

            var cursor = Seen.GetValue(missionLog, _ => new Cursor());
            bool sameMissionArray = ReferenceEquals(cursor.MissionRows, missionLog.loggedMissions);
            bool sameDayArrays = ReferenceEquals(cursor.DayLogs, dayLog.dayLogs);
            bool warm = sameMissionArray && sameDayArrays;
            if (sameMissionArray != sameDayArrays ||
                warm && (cursor.World != world || cursor.Epoch != epoch || cursor.Player != player))
                return Status.NeedsNewScene;
            if (warm && cursor.Last >= book.LastOperation) return Status.Applied;
            if (warm && !book.CanResume(cursor.Last)) return Status.NeedsNewScene;

            // Prepare both native logs before replacing either. No replay of
            // GameState, wallet, reputation, or Mission.DeliverGood happens here.
            var missions = (LoggedMission[])missionLog.loggedMissions.Clone();
            var sheets = new DaySheet[PreparedMissionBook.Regions][];
            var lifetime = new DaySheet[PreparedMissionBook.Regions];
            for (int c = 0; c < PreparedMissionBook.Regions; c++)
            {
                DayLog log = dayLog.dayLogs[c];
                if (log == null || log.daySheets == null || log.daySheets.Length == 0 ||
                    log.daySheets[0] == null || log.allTimeSheet == null) return Status.NotReady;
                sheets[c] = (DaySheet[])log.daySheets.Clone();
                lifetime[c] = log.allTimeSheet;
            }

            if (warm)
            {
                foreach (var receipt in book.Recent)
                {
                    if (receipt.Operation <= cursor.Last) continue;
                    AddMissionRow(missions, receipt);
                    lifetime[receipt.Region] = WithMissionTotals(lifetime[receipt.Region], receipt.Expected, receipt.Actual);
                    AddDay(sheets[receipt.Region], receipt.Day, receipt.Expected, receipt.Actual);
                }
            }
            else
            {
                for (int i = book.Missions.Count - 1; i >= 0; i--)
                    AddMissionRow(missions, book.Missions[i]);
                for (int c = 0; c < PreparedMissionBook.Regions; c++)
                {
                    var all = book.AllTime[c];
                    lifetime[c] = WithMissionTotals(lifetime[c], all.Expected, all.Actual);
                }
                foreach (var day in book.Days)
                    AddDay(sheets[day.Region], day.Day, day.Expected, day.Actual);
            }

            for (int i = 0; i < missions.Length; i++)
                if (missions[i] == null) missions[i] = new LoggedMission();
            for (int c = 0; c < PreparedMissionBook.Regions; c++)
            {
                dayLog.dayLogs[c].daySheets = sheets[c];
                dayLog.dayLogs[c].allTimeSheet = lifetime[c];
            }
            missionLog.loggedMissions = missions;
            cursor.World = world;
            cursor.Epoch = epoch;
            cursor.Player = player;
            cursor.Last = book.LastOperation;
            cursor.MissionRows = missions;
            cursor.DayLogs = dayLog.dayLogs;
            try { missionLog.UpdateTexts(); } catch { }
            try
            {
                int region = GameState.currentCurrency;
                if (region >= 0 && region < dayLog.dayLogs.Length) dayLog.dayLogs[region].RefreshTexts();
            }
            catch { }
            return Status.Applied;
        }

        private static void AddMissionRow(LoggedMission[] rows, PreparedMissionBook.Receipt receipt)
        {
            // A missing cosmetic prefab must not corrupt the whole native log.
            // Its region/day totals still remain in the private ledger.
            var prefabs = PrefabsDirectory.instance.directory;
            if (receipt.Prefab >= prefabs.Length || prefabs[receipt.Prefab] == null ||
                prefabs[receipt.Prefab].GetComponent<ShipItem>() == null) return;
            int at = 0;
            while (at < rows.Length && rows[at] != null && rows[at].goodIndex != 0 && rows[at].day > receipt.Day) at++;
            if (at == rows.Length) return;
            var row = rows[at];
            if (row != null && row.day == receipt.Day && row.goodIndex == receipt.Prefab &&
                row.destinationName == receipt.Destination && row.repRegion == receipt.Region)
            {
                receipt.Count = PreparedMissionBook.Add(receipt.Count, row.deliveredGoodCount);
                receipt.Actual = PreparedMissionBook.Add(receipt.Actual, row.totalReward);
                receipt.Reputation = PreparedMissionBook.Add(receipt.Reputation, row.totalRep);
            }
            else if (at + 1 < rows.Length)
                Array.Copy(rows, at, rows, at + 1, rows.Length - at - 1);
            rows[at] = new LoggedMission { day = receipt.Day, goodIndex = receipt.Prefab,
                destinationName = receipt.Destination, deliveredGoodCount = receipt.Count,
                totalReward = receipt.Actual, totalRep = receipt.Reputation, repRegion = receipt.Region };
        }

        private static void AddDay(DaySheet[] sheets, int day, int expected, int actual)
        {
            int existing = Array.FindIndex(sheets, x => x != null && x.day == day);
            if (existing >= 0)
            {
                sheets[existing] = WithMissionTotals(sheets[existing], expected, actual);
                return;
            }
            // Do not repopulate expired days merely because the player was
            // offline. Those receipts have already contributed to all-time.
            if ((long)GameState.day - day >= sheets.Length) return;
            // Native writes only to [0]. Reserve that position for the live
            // day, never for a late old receipt restored after reconnect.
            int at = day == GameState.day ? 0 : 1;
            while (at < sheets.Length && sheets[at] != null && sheets[at].day > day) at++;
            if (at >= sheets.Length) return;
            if (at + 1 < sheets.Length)
                Array.Copy(sheets, at, sheets, at + 1, sheets.Length - at - 1);
            sheets[at] = WithMissionTotals(new DaySheet { day = day }, expected, actual);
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
