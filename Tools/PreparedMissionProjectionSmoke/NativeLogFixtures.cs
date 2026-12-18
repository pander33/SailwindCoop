// Thin Unity-free model of the verified native log fields, used only to run the real projector.
public class ShipItem { }
public class Prefab
{
    internal T GetComponent<T>() where T : new() => new T();
}
public class PrefabsDirectory
{
    public static PrefabsDirectory instance = new PrefabsDirectory();
    public Prefab[] directory = new[] { null, new Prefab(), new Prefab() };
}
public static class GameState
{
    public static int day = 25;
    public static int currentCurrency;
}
public class LoggedMission
{
    public int day, goodIndex, deliveredGoodCount, totalReward, totalRep, repRegion;
    public string destinationName;
}
public class MissionLog
{
    public static MissionLog instance;
    public LoggedMission[] loggedMissions = new LoggedMission[10];
    public void UpdateTexts() { }
}

public enum TransactionCategory
{
    mission = 10,
}
public class DaySheet
{
    public int day;
    public int[] profits = new int[15], expenses = new int[15];
}
public class DayLog
{
    public DaySheet[] daySheets = new DaySheet[20];
    public DaySheet allTimeSheet = new DaySheet();
    public void RefreshTexts() { }
}
public class DayLogs
{
    public static DayLogs instance;
    public DayLog[] dayLogs = new DayLog[4];
}
