using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Sync;

// Small native shapes exercise the real adapter without loading Unity or EO.
internal sealed class Mission { internal int missionIndex = -1; }
internal static class PlayerMissions { internal static Mission[] missions = new Mission[5]; }
internal sealed class NativeWorld
{
    public static NativeWorld State = new NativeWorld();
    public List<NativeRecord> missions = new List<NativeRecord>();
}

internal sealed class NativeRecord
{
    public int slot, origin, destination, prefab, dueDay, totalPrice, modifiers, offered, creditedDeliveries, category;
    public bool world, awarded;
}

internal static class MissionTests
{
    private static int accepted;
    private static bool permit;

    private static bool Prefix(Mission mission) => permit && mission.missionIndex < 0;
    private static int Category(Mission mission) => 1;
    private static void Accepted(Mission mission)
    {
        accepted++;
        NativeWorld.State.missions.Add(new NativeRecord
        {
            slot = mission.missionIndex, origin = 4, destination = 7, prefab = 210, dueDay = 15,
            totalPrice = 900, modifiers = 9, world = true, offered = 20, category = 4,
            awarded = false, creditedDeliveries = 0
        });
    }

    private static void Check(bool success, string description)
    {
        if (!success) throw new Exception(description);
    }

    internal static void Run()
    {
        EconomyOverhaulCompat.UseNativeMissions(typeof(MissionTests));
        var m = new Mission();
        Check(!EconomyOverhaulCompat.CanAcceptCrewMission(m), "Native reputation limit must be respected");
        permit = true;
        Check(EconomyOverhaulCompat.CanAcceptCrewMission(m), "Unassigned offer should pass native check");
        EconomyOverhaulCompat.CompleteCrewMissionAccept(m);
        m.missionIndex = 2;
        EconomyOverhaulCompat.CompleteCrewMissionAccept(m);
        Check(accepted == 0, "Never consume an unassigned or unrelated offer");
        PlayerMissions.missions[2] = m;
        EconomyOverhaulCompat.CompleteCrewMissionAccept(m);
        var entry = new MissionEntry
        {
            MissionIndex = 2, OriginPort = 4, DestinationPort = 7, GoodPrefabIndex = 210, DueDay = 15, TotalPrice = 900
        };
        Check(EconomyOverhaulCompat.ReadRecord(ref entry) && entry.ModFlags == 43 &&
            entry.ModModifiers == 9 && entry.ModOffered == 20 && accepted == 1,
            "First cross-crew snapshot must already include the native world offer");
        var saved = NativeWorld.State.missions[0];
        saved.awarded = true;
        Check(EconomyOverhaulCompat.ReadRecord(ref entry) && entry.ModFlags == 47, "Award latch must be observable");
        for (int i = 0; i < 6; i++)
        {
            var other = entry;
            switch (i)
            {
                case 0: other.MissionIndex++; break;
                case 1: other.OriginPort++; break;
                case 2: other.DestinationPort++; break;
                case 3: other.GoodPrefabIndex++; break;
                case 4: other.DueDay++; break;
                case 5: other.TotalPrice++; break;
            }
            Check(!EconomyOverhaulCompat.ReadRecord(ref other), "Reused slot must not inherit stale EO metadata " + i);
        }

        NativeWorld.State = new NativeWorld();
        PlayerMissions.missions[2] = new Mission { missionIndex = 2 };
        entry.DeliveredGoods = 12;
        EconomyOverhaulCompat.MirrorRecords(new[] { entry });
        EconomyOverhaulCompat.MirrorRecords(new[] { entry });
        var mirrored = NativeWorld.State.missions[0];
        Check(accepted == 1 && NativeWorld.State.missions.Count == 1 && mirrored.awarded &&
            mirrored.creditedDeliveries == 12 && mirrored.category == 4 && mirrored.world &&
            mirrored.offered == 20 && mirrored.modifiers == 9,
            "Replay/late join must not consume the board twice or forget capacity credit");
        entry.ModFlags = 3;
        EconomyOverhaulCompat.MirrorRecords(new[] { entry });
        Check(NativeWorld.State.missions[0].category == 1 && !NativeWorld.State.missions[0].awarded,
            "Old journals derive category from the native mission");
        EconomyOverhaulCompat.MirrorRecords(Array.Empty<MissionEntry>());
        Check(NativeWorld.State.missions.Count == 0, "Cleared crew journal must clear native metadata");
        Console.WriteLine("Mission compatibility: native gates, cross-crew accept, identity, replay and legacy journals passed");
    }
}

namespace SailwindCoop.Net
{
    internal struct MissionEntry
    {
        internal byte MissionIndex, ModFlags;
        internal int OriginPort, DestinationPort, GoodPrefabIndex, DueDay, TotalPrice, DeliveredGoods, ModModifiers, ModOffered;
    }
}

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static Type _missionStateType;
        private static MethodInfo _category;

        internal static void UseNativeMissions(Type hooks)
        {
            _state = typeof(NativeWorld).GetField("State");
            _missionStateType = typeof(NativeRecord);
            _category = HarmonyLib.AccessTools.Method(hooks, "Category");
            ResolveMissionHooks(hooks, hooks);
        }
    }
}
