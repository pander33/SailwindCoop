using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static MethodInfo _acceptCrewMission, _checkCrewMission;

        internal static void ResolveMissionHooks(Type missions, Type acceptPatch)
        {
            var args = new[] { typeof(Mission) };
            _acceptCrewMission = missions == null ? null : AccessTools.Method(missions, "Accepted", args);
            _checkCrewMission = acceptPatch == null ? null : AccessTools.Method(acceptPatch, "Prefix", args);
        }

        // A separate crew accepts without running PlayerMissions.AcceptMission: the bubble
        // leader will spawn the goods. Respect EO's own reputation limit regardless of Harmony
        // prefix order, before reserving a local slot or touching the native mission office.
        internal static bool CanAcceptCrewMission(Mission mission)
        {
            if (_checkCrewMission == null || _checkCrewMission.ReturnType != typeof(bool)) return true;
            try { return (bool)_checkCrewMission.Invoke(null, new object[] { mission }); }
            catch (Exception e) { Fault("check crew mission", e); return false; }
        }

        // EO 1.2.4's postfix calls Missions.Accepted only when __runOriginal is true.
        // For a cross-crew accept, run that bookkeeping once, on the owning client only,
        // after installing the slot and BEFORE the first journal snapshot. Never replay it
        // on a mirror/late join: it consumes board offers and daily modifier picks.
        internal static void CompleteCrewMissionAccept(Mission mission)
        {
            if (_acceptCrewMission == null || mission == null || PlayerMissions.missions == null ||
                mission.missionIndex < 0 || mission.missionIndex >= PlayerMissions.missions.Length ||
                !ReferenceEquals(PlayerMissions.missions[mission.missionIndex], mission)) return;
            try { _acceptCrewMission.Invoke(null, new object[] { mission }); }
            catch (Exception e) { Fault("record crew mission", e); }
        }

        private static IList Records()
        {
            var state = _state?.GetValue(null);
            return state != null ? AccessTools.Field(state.GetType(), "missions")?.GetValue(state) as IList : null;
        }

        // Match EO's Missions.Record identity, not just the reusable slot. EO may retain
        // the prior record when a new offer is a letter or outside its managed ports.
        internal static bool ReadRecord(ref MissionEntry entry)
        {
            if (_missionStateType == null) return false;
            try
            {
                var records = Records();
                if (records == null) return false;
                foreach (var record in records)
                {
                    if (record == null || (int)Get(record, "slot") != entry.MissionIndex ||
                        (int)Get(record, "origin") != entry.OriginPort || (int)Get(record, "destination") != entry.DestinationPort ||
                        (int)Get(record, "prefab") != entry.GoodPrefabIndex || (int)Get(record, "dueDay") != entry.DueDay ||
                        (int)Get(record, "totalPrice") != entry.TotalPrice) continue;
                    int modifiers = (int)Get(record, "modifiers");
                    bool world = (bool)Get(record, "world");
                    bool awarded = AccessTools.Field(record.GetType(), "awarded")?.GetValue(record) is true;
                    int category = AccessTools.Field(record.GetType(), "category")?.GetValue(record) is int c && c >= 0 && c <= 4 ? c + 1 : 0;
                    int offered = AccessTools.Field(record.GetType(), "offered")?.GetValue(record) is int count ? count : 0;
                    entry.ModModifiers = modifiers;
                    entry.ModFlags = (byte)(1 | (world ? 2 : 0) | (awarded ? 4 : 0) | (category << 3));
                    entry.ModOffered = offered;
                    return true;
                }
            }
            catch (Exception e) { Fault("read record", e); }
            return false;
        }

        // The journal can later become authoritative (new bubble leader or resumed
        // crew). Restore EO's capacity-award latch as well as display modifiers.
        internal static void MirrorRecords(MissionEntry[] entries)
        {
            if (_missionStateType == null || entries == null) return;
            try
            {
                var records = Records();
                if (records == null) return;
                var staged = new List<object>(entries.Length);
                foreach (var e in entries)
                {
                    if ((e.ModFlags & 1) == 0 || PlayerMissions.missions == null || e.MissionIndex >= PlayerMissions.missions.Length) continue;
                    var mission = PlayerMissions.missions[e.MissionIndex];
                    if (mission == null) continue;
                    var record = Activator.CreateInstance(_missionStateType);
                    Set(record, "slot", (int)e.MissionIndex);
                    Set(record, "origin", e.OriginPort);
                    Set(record, "destination", e.DestinationPort);
                    Set(record, "prefab", e.GoodPrefabIndex);
                    Set(record, "dueDay", e.DueDay);
                    Set(record, "totalPrice", e.TotalPrice);
                    Set(record, "world", (e.ModFlags & 2) != 0);
                    Set(record, "awarded", (e.ModFlags & 4) != 0);
                    Set(record, "creditedDeliveries", e.DeliveredGoods);
                    Set(record, "modifiers", e.ModModifiers);
                    Set(record, "offered", e.ModOffered);
                    int category = ((e.ModFlags >> 3) & 7) - 1;
                    if (category >= 0 && category <= 4) Set(record, "category", category);
                    else if (_category != null) Set(record, "category", Convert.ToInt32(_category.Invoke(null, new object[] { mission })));
                    staged.Add(record);
                }
                records.Clear();
                foreach (var record in staged) records.Add(record);
            }
            catch (Exception e) { Fault("mirror records", e); }
        }

        private static object Get(object target, string field) => AccessTools.Field(target.GetType(), field).GetValue(target);
        private static void Set(object target, string field, object value) => AccessTools.Field(target.GetType(), field)?.SetValue(target, value);
    }
}
