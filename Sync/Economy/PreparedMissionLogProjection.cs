using System;
using System.Runtime.CompilerServices;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    internal static class PreparedMissionLogProjection
    {
        internal enum Status { Applied, NotReady, NeedsNewScene }
        private sealed class Cursor
        {
            internal string World;
            internal ulong Epoch, Last;
            internal PreparedMissionDayRollups PendingDays;
            internal Guid Player;
            internal LoggedMission[] MissionRows;
            internal DayLog[] DayLogs;
        }

        // A fast reconnect replaces its link and subscriptions, not these native
        // arrays. A scene reload gives fresh arrays (or fresh MonoBehaviours).
        private static readonly ConditionalWeakTable<MissionLog, Cursor> Seen = new ConditionalWeakTable<MissionLog, Cursor>();

        internal static Status Apply(PreparedMissionBook book, string world, ulong epoch, Guid player, int serverDay)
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
            if (warm && cursor.Last >= book.LastOperation)
            {
                // A duplicate book is not another receipt. Reapply only the
                // retained dated view if the native/calendar cut has moved.
                FlushPendingDays(world, epoch, player, serverDay);
                return Status.Applied;
            }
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
                    if (receipt.Operation > cursor.Last) AddMissionRow(missions, receipt);
            }
            else
                for (int i = book.Missions.Count - 1; i >= 0; i--)
                    AddMissionRow(missions, book.Missions[i]);

            // A date ahead of the current clock never holds up a mission row or
            // all-time totals. Only the exact day bucket waits for a native slot.
            var pendingDays = PreparedMissionDayRollups.Stage(book, warm ? (ulong?)cursor.Last : null,
                warm ? cursor.PendingDays : null, sheets, lifetime, serverDay);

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
            cursor.PendingDays = pendingDays;
            try { missionLog.UpdateTexts(); } catch { }
            RefreshDayLogTexts(dayLog);
            return Status.Applied;
        }

        internal static void FlushPendingDays(string world, ulong epoch, Guid player, int serverDay)
        {
            var missionLog = MissionLog.instance;
            var dayLog = DayLogs.instance;
            if (missionLog == null || dayLog == null || !Seen.TryGetValue(missionLog, out var cursor) ||
                cursor.World != world || cursor.Epoch != epoch || cursor.Player != player ||
                !ReferenceEquals(cursor.MissionRows, missionLog.loggedMissions) ||
                !ReferenceEquals(cursor.DayLogs, dayLog.dayLogs) || cursor.PendingDays == null ||
                !cursor.PendingDays.CanFlush(dayLog.dayLogs, serverDay)) return;

            var sheets = new DaySheet[PreparedMissionBook.Regions][];
            for (int c = 0; c < sheets.Length; c++)
            {
                if (dayLog.dayLogs[c]?.daySheets == null) return;
                sheets[c] = (DaySheet[])dayLog.dayLogs[c].daySheets.Clone();
            }
            var staged = cursor.PendingDays.Copy();
            staged.Flush(sheets, serverDay);
            for (int c = 0; c < sheets.Length; c++) dayLog.dayLogs[c].daySheets = sheets[c];
            cursor.PendingDays = staged;
            RefreshDayLogTexts(dayLog);
        }

        private static void RefreshDayLogTexts(DayLogs dayLog)
        {
            try
            {
                int region = GameState.currentCurrency;
                if (region >= 0 && region < dayLog.dayLogs.Length) dayLog.dayLogs[region].RefreshTexts();
            }
            catch { }
        }

        private static void AddMissionRow(LoggedMission[] rows, PreparedMissionBook.Receipt receipt)
        {
            // A missing cosmetic prefab must not corrupt the whole native log.
            // Its region/day totals still remain in the private ledger.
            var prefabs = PrefabsDirectory.instance.directory;
            if (receipt.Prefab >= prefabs.Length || prefabs[receipt.Prefab] == null ||
                prefabs[receipt.Prefab].GetComponent<ShipItem>() == null) return;
            InsertMissionRow(rows, receipt);
        }

        internal static void InsertMissionRow(LoggedMission[] rows, PreparedMissionBook.Receipt receipt)
        {
            if (rows.Length == 0) return;
            // Native MissionLog is an activity list, not a calendar. Applying
            // operation order lets the first delivery after rewind reach the top.
            int same = Array.FindIndex(rows, row => row != null && row.day == receipt.Day &&
                row.goodIndex == receipt.Prefab && row.destinationName == receipt.Destination &&
                row.repRegion == receipt.Region);
            if (same >= 0)
            {
                var old = rows[same];
                receipt.Count = PreparedMissionBook.Add(receipt.Count, old.deliveredGoodCount);
                receipt.Actual = PreparedMissionBook.Add(receipt.Actual, old.totalReward);
                receipt.Reputation = PreparedMissionBook.Add(receipt.Reputation, old.totalRep);
            }
            // An existing group is moved, not inserted as an extra row. Its
            // former index closes the gap without throwing away another entry.
            int shift = same >= 0 ? same : rows.Length - 1;
            if (shift > 0) Array.Copy(rows, 0, rows, 1, shift);
            rows[0] = new LoggedMission { day = receipt.Day, goodIndex = receipt.Prefab,
                destinationName = receipt.Destination, deliveredGoodCount = receipt.Count,
                totalReward = receipt.Actual, totalRep = receipt.Reputation, repRegion = receipt.Region };
        }
    }
}
