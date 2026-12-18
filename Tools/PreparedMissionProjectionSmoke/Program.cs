using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using Status = SailwindCoop.Runtime.PreparedMissionLogProjection.Status;

internal static class Program
{
    private static void Expect(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    private static void NewScene()
    {
        MissionLog.instance = new MissionLog();
        DayLogs.instance = new DayLogs();
        for (int c = 0; c < DayLogs.instance.dayLogs.Length; c++)
        {
            var log = new DayLog();
            log.daySheets[0] = new DaySheet { day = GameState.day };
            DayLogs.instance.dayLogs[c] = log;
        }
    }

    private static PreparedMissionBook.Receipt Receipt(ulong op, int day, int expected, int actual, int region = 0) =>
        new PreparedMissionBook.Receipt { Operation = op, Day = day, Prefab = 1, Region = region,
            Expected = expected, Actual = actual, Reputation = 3, Count = 1, Destination = "Gold Rock City" };

    public static int Main()
    {
        NewScene();
        Guid player = Guid.Parse("dfef4318-8b2f-4f20-b539-8252558cddf9");
        const int missionCategory = (int)TransactionCategory.mission;
        var book = new PreparedMissionBook();
        book.Append(Receipt(13, 21, 33, 28));
        book.Append(Receipt(14, 21, 17, 0));
        book.Append(Receipt(17, 23, 25, 24));
        var verified = PreparedMissionBook.Decode(book.Encode());
        DayLog gold = DayLogs.instance.dayLogs[0];
        gold.allTimeSheet.profits[1] = 45;
        gold.daySheets[0].profits[1] = 11;
        Expect(PreparedMissionLogProjection.Apply(verified, "world", 9, player, GameState.day) == Status.Applied, "cold load");
        var mission = MissionLog.instance.loggedMissions;
        Expect(mission[0].day == 23 && mission[0].totalReward == 24 &&
            mission[1].day == 21 && mission[1].totalReward == 28 && mission[1].deliveredGoodCount == 2,
            "restores native top-first grouping, original dates and a real zero payout");
        Expect(gold.daySheets[0].day == 25 && gold.daySheets[0].profits[missionCategory] == 0 &&
            gold.daySheets[1].day == 23 && gold.daySheets[2].day == 21 &&
            gold.daySheets[2].profits[missionCategory] == 50 && gold.daySheets[2].expenses[missionCategory] == -22 &&
            gold.allTimeSheet.profits[missionCategory] == 75 && gold.allTimeSheet.expenses[missionCategory] == -23 &&
            gold.allTimeSheet.profits[1] == 45 && gold.daySheets[0].profits[1] == 11,
            "cold book keeps unrelated transactions and restores historic and lifetime nominal/actual values");

        // A warm connection carries the same Unity log objects.
        Expect(PreparedMissionLogProjection.Apply(verified, "world", 9, player, GameState.day) == Status.Applied &&
            ReferenceEquals(mission, MissionLog.instance.loggedMissions) && gold.allTimeSheet.profits[missionCategory] == 75,
            "duplicate snapshot is not added");
        book.Append(Receipt(19, 25, 7, 7));
        var later = PreparedMissionBook.Decode(book.Encode());
        Expect(PreparedMissionLogProjection.Apply(later, "world", 9, player, GameState.day) == Status.Applied &&
            gold.daySheets[0].profits[missionCategory] == 7 &&
            gold.allTimeSheet.profits[missionCategory] == 82 &&
            MissionLog.instance.loggedMissions[0].day == 25 &&
            MissionLog.instance.loggedMissions[0].deliveredGoodCount == 1,
            "warm join appends only the one unseen prepared receipt");
        Expect(PreparedMissionLogProjection.Apply(verified, "world", 9, player, GameState.day) == Status.Applied &&
            gold.allTimeSheet.profits[missionCategory] == 82, "stale snapshot is ignored");
        Expect(PreparedMissionLogProjection.Apply(later, "world", 9, Guid.NewGuid(), GameState.day) == Status.NeedsNewScene,
            "private histories cannot mix in the same live scene");

        for (ulong op = 20; op <= 56; op++) book.Append(Receipt(op, (int)op + 7, 1, 0));
        var gap = PreparedMissionBook.Decode(book.Encode());
        Expect(gap.Recent.Count == PreparedMissionBook.RecentLimit && gap.Days.Count == PreparedMissionBook.DayRows &&
            gap.Missions.Count == PreparedMissionBook.MissionRows &&
            PreparedMissionLogProjection.Apply(gap, "world", 9, player, GameState.day) == Status.NeedsNewScene &&
            gold.allTimeSheet.profits[missionCategory] == 82, "unretained warm gap never fabricates or doubles an entry");
        GameState.day = 66;
        NewScene();
        gold = DayLogs.instance.dayLogs[0];
        Expect(PreparedMissionLogProjection.Apply(gap, "world", 9, player, GameState.day) == Status.Applied &&
            gold.allTimeSheet.profits[missionCategory] == 119 && gold.allTimeSheet.expenses[missionCategory] == -60 &&
            gold.daySheets.Count(x => x != null) == 18 && gold.daySheets[17].day == 47 &&
            MissionLog.instance.loggedMissions[0].day == 63,
            "fresh scene restores compact historic and all-time totals after tail compaction");

        var bad = gap.Encode();
        Array.Resize(ref bad, bad.Length + 1);
        try { PreparedMissionBook.Decode(bad); throw new Exception("accepted trailing bytes"); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS prepared freight native-log cold load, same-scene resume, stale/gap, private identity and rollup");
        return 0;
    }
}
