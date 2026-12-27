using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LiteNetLib.Utils;
using SailwindCoop.Sync;

internal static class Program
{
    internal static int HouseAtRefresh, RegionsAtRefresh;
    internal static int[] TreasuryAtRefresh;
    internal static Exception RejectedPacket;

    private static void Check(bool success, string description)
    {
        if (!success) throw new Exception(description);
    }

    private static int Main()
    {
        const int newerRegions = 4;
        var treasury = Enumerable.Range(1, 16).ToArray();
        var earned = Enumerable.Range(101, 16).ToArray();
        EconomyOverhaulCompat.UseWorld<NewWorld>(typeof(NewOffice));
        NewWorld.State.office = new NewOffice { treasuryRegions = newerRegions, treasury = treasury, earned = earned, regionDay = 73 };
        byte[] snapshot = EconomyOverhaulCompat.ReadOffice();

        // This is the v1 envelope as seen by a pre-change Coop reader. It
        // recognizes only the named array fields belonging to its adapter.
        ReadLegacyArrays(snapshot, out var legacyTreasury, out var legacyEarned);
        Check(legacyTreasury.SequenceEqual(treasury) && legacyEarned.SequenceEqual(earned),
            "Old v1 reader must retain both arrays, ignoring the extra named value");

        // Test a virgin office and the same saved baseline after a late join.
        for (int i = 0; i < 2; i++)
        {
            NewWorld.State = new NewWorld();
            RegionsAtRefresh = -1;
            EconomyOverhaulCompat.WriteOffice(snapshot);
            Check(NewWorld.State.office.treasuryRegions == newerRegions && NewWorld.State.office.regionDay == 73 &&
                NewWorld.State.office.earned.SequenceEqual(earned) &&
                HouseAtRefresh == 117 && RegionsAtRefresh == newerRegions && TreasuryAtRefresh.SequenceEqual(treasury),
                "First or late-joining follower must have the full treasury layout before refresh");
        }

        // Old EO has no scalar; its exact v1 payload is still accepted in both
        // native layouts. A missing scalar is not evidence of its sender's count.
        EconomyOverhaulCompat.UseWorld<OldWorld>(typeof(OldOffice), useLegacyHouseField: true);
        OldWorld.State.office = new OldOffice { treasury = treasury, earned = earned };
        byte[] oldSnapshot = EconomyOverhaulCompat.ReadOffice();
        var r = new NetDataReader(oldSnapshot);
        Check(r.GetByte() == 1 && r.GetByte() == 2, "Old EO must not send an extra field");
        OldWorld.State = new OldWorld();
        HouseAtRefresh = -1;
        EconomyOverhaulCompat.WriteOffice(snapshot);
        Check(OldWorld.State.office.treasury.SequenceEqual(treasury),
            "New Coop attached to old EO must ignore a layout marker it cannot represent");
        Check(HouseAtRefresh == 219, "Legacy static Houses field must still refresh its office");

        EconomyOverhaulCompat.UseWorld<NewWorld>(typeof(NewOffice));
        NewWorld.State = new NewWorld { office = new NewOffice { treasuryRegions = newerRegions } };
        EconomyOverhaulCompat.WriteOffice(oldSnapshot);
        Check(NewWorld.State.office.treasuryRegions == newerRegions &&
              NewWorld.State.office.treasury.SequenceEqual(treasury),
            "An old Coop authority updates arrays without clobbering known layout metadata");

        byte[] invalid = (byte[])snapshot.Clone();
        for (int i = invalid.Length - sizeof(int); i < invalid.Length; i++) invalid[i] = 0xff;
        var existing = NewWorld.State.office;
        RejectedPacket = null;
        EconomyOverhaulCompat.WriteOffice(invalid);
        Check(RejectedPacket is FormatException &&
            ReferenceEquals(NewWorld.State.office, existing) &&
            NewWorld.State.office.treasuryRegions == newerRegions,
            "An invalid region marker must reject the entire snapshot before applying fields");
        byte[] SnapshotWith(int regions, int[] coins, int[] income)
        {
            NewWorld.State.office = new NewOffice { treasuryRegions = regions, treasury = coins, earned = income };
            try { return EconomyOverhaulCompat.ReadOffice(); }
            finally { NewWorld.State.office = existing; }
        }

        foreach (bool badTreasury in new[] { true, false })
        {
            var partialRow = new[] { 777, 888, 999 };
            byte[] badLayout = SnapshotWith(newerRegions,
                badTreasury ? partialRow : treasury, badTreasury ? earned : partialRow);
            var priorTreasury = existing.treasury;
            var priorEarned = existing.earned;
            RejectedPacket = null;
            HouseAtRefresh = -1;
            EconomyOverhaulCompat.WriteOffice(badLayout);
            Check(RejectedPacket is FormatException &&
                ReferenceEquals(NewWorld.State.office, existing) &&
                ReferenceEquals(existing.treasury, priorTreasury) &&
                ReferenceEquals(existing.earned, priorEarned) &&
                existing.treasuryRegions == newerRegions && HouseAtRefresh == -1,
                "A positive marker incompatible with either array must leave all state and refresh unchanged");
        }

        RejectedPacket = null;
        EconomyOverhaulCompat.WriteOffice(SnapshotWith(newerRegions, null, Array.Empty<int>()));
        Check(RejectedPacket == null && existing.treasury == null && existing.earned.Length == 0,
            "A positive marker can accompany absent or empty amounts");

        EconomyOverhaulCompat.WriteOffice(SnapshotWith(0, treasury, earned));
        Check(RejectedPacket == null && existing.treasuryRegions == 0 && existing.treasury.SequenceEqual(treasury),
            "EO's explicit zero legacy sentinel must not be interpreted as a positive row count");

        EconomyOverhaulCompat.WriteOffice(SnapshotWith(newerRegions, treasury, new int[8]));
        Check(RejectedPacket == null && existing.treasuryRegions == newerRegions &&
                existing.treasury.Length == 16 && existing.earned.Length == 8,
            "Different coin counts are valid when each array contains complete region rows");
        Console.WriteLine("Office compatibility: first creation, late join, mixed v1 readers, native layouts and validation passed");
        OfficeTimingTests.Run(snapshot);
        OfficeWageTests.Run();
        CouncilTests.Run();
        MissionTests.Run();
        return 0;
    }

    private static void ReadLegacyArrays(byte[] snapshot, out int[] treasury, out int[] earned)
    {
        treasury = earned = null;
        var r = new NetDataReader(snapshot);
        Check(r.GetByte() == 1, "Office payload version changed");
        int count = r.GetByte();
        for (int i = 0; i < count; i++)
        {
            string key = r.GetString();
            Check(r.GetByte() == 1, "Legacy reader can only decode the standard int array in this fixture");
            int length = r.GetInt();
            var value = new int[length];
            for (int j = 0; j < length; j++) value[j] = r.GetInt();
            if (key == "treasury") treasury = value;
            if (key == "earned") earned = value;
        }
        Check(r.AvailableBytes == 0, "Legacy reader must consume the entire v1 envelope");
    }
}

public sealed class NewOffice
{
    public int regionDay;
    public int treasuryRegions;
    public int[] treasury, earned;
}

public sealed class OldOffice
{
    public int[] treasury, earned;
}

public sealed class NewWorld
{
    public static NewWorld State = new NewWorld();
    public static bool Ready = true;
    public NewOffice office;
}

public sealed class OldWorld
{
    public static OldWorld State = new OldWorld();
    public OldOffice office;
}

namespace HarmonyLib
{
    internal static class AccessTools
    {
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance;

        public static FieldInfo Field(Type type, string name) => type?.GetField(name, Flags);
        public static MethodInfo Method(Type type, string name, Type[] args = null) =>
            type == null ? null : args == null ? type.GetMethod(name, Flags) :
                type.GetMethod(name, Flags, null, args, null);
    }
}

namespace SailwindCoop
{
    internal static class Plugin
    {
        public static LoggerStub Logger { get; } = new LoggerStub();

        internal sealed class LoggerStub
        {
            public void LogInfo(string message) { }
            public void LogWarning(string message) => throw new Exception(message);
        }
    }
}

namespace SailwindCoop.Net { }

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static FieldInfo _state;
        private static Type _fixtureType;
        private static bool _useLegacyHouseField;
        internal static bool Present => true;
        private static bool AdapterOn => true;

        internal static void UseWorld<T>(Type office, bool useLegacyHouseField = false)
        {
            _state = typeof(T).GetField("State");
            _fixtureType = office;
            _useLegacyHouseField = useLegacyHouseField;
            _officeResolved = false;
            _officeTreasuryRegions = null;
            CouncilTests.On = false;
        }

        internal static void UseCouncilWorld()
        {
            UseWorld<CouncilWorld>(typeof(CouncilOffice));
            CouncilTests.On = true;
            _worldMarkets = typeof(CouncilWorld).GetField("Markets");
            _marketData = typeof(CouncilWorld).GetMethod("MarketData");
            _bonus = typeof(MarketFixture).GetField("bonus");
            _award = typeof(EconomyFixture).GetMethod("Award");
        }

        internal static void ReceiveBonus(int port, float bonus) => ApplyCapacity(CouncilWorld.MarketData(port), port, bonus);

        private static FieldInfo _worldMarkets, _bonus;
        private static MethodInfo _marketData, _award;

        private static void Fault(string site, Exception error) => Program.RejectedPacket = error;

        private static Type T(string name) =>
            name == "OfficeState" ? _fixtureType :
            name == "Office" ? (_useLegacyHouseField ? typeof(LegacyOffice) : typeof(Office)) :
            name == "OfficeSites" ? typeof(OfficeSites) :
            !CouncilTests.On ? null :
            name == "MarketState" ? typeof(MarketFixture) :
            name == "TraderState" ? typeof(TraderFixture) :
            name == "Council" ? typeof(CouncilFixture) : null;

        private static class Office
        {
            internal static NewOffice normalized;
            private static int[] Houses => new[] { 117 };
        }

        private static class LegacyOffice
        {
            internal static readonly int[] Houses = { 219 };
        }

        private static class OfficeSites
        {
            private static void Refresh(int house)
            {
                Program.HouseAtRefresh = house;
                if (!CouncilTests.On && NewWorld.State.office != null)
                {
                    if (!_useLegacyHouseField && ReferenceEquals(Office.normalized, NewWorld.State.office))
                        throw new Exception("Stale Office.normalized cache during refresh");
                    if (!_useLegacyHouseField) Office.normalized = NewWorld.State.office;
                    Program.RegionsAtRefresh = NewWorld.State.office.treasuryRegions;
                    Program.TreasuryAtRefresh = NewWorld.State.office.treasury;
                }
            }
        }
    }
}
