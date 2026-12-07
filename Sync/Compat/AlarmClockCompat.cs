using System;
using System.Collections;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Shares the native Alarm Clock records and lets a ringing clock end co-op sleep.</summary>
    internal static class AlarmClockCompat
    {
        public const string Guid = "com.skeptic043.sailwind.alarmclock";
        public static bool Ready { get; private set; }

        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static bool Active => Ready && SessionGateway.CanReceiveModState(Net) &&
            (SessionGateway.IsHostOrBubbleLeader(Net) || SessionGateway.HasRemoteModFeature(Net, ModFeatures.AlarmClock));

        private static Type _alarmType;
        private static PropertyInfo _store, _records, _ringer, _isRinging;
        private static FieldInfo _instanceId, _prefabIndex, _minute, _enabled, _nextDue;
        private static MethodInfo _tryGet, _getOrCreate, _tryNow, _nextOccurrence, _stopRinging;
        private static CoopLog.Repeat _faults;

        public static void Install(Harmony harmony)
        {
            Ready = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            var pluginType = info.Instance.GetType();
            var assembly = pluginType.Assembly;
            _alarmType = assembly.GetType("AlarmClock.ChronometerAlarm", true);
            var ringerType = assembly.GetType("AlarmClock.AlarmRinger", true);
            var recordType = assembly.GetType("AlarmClock.AlarmRecord", true);
            var storeType = assembly.GetType("AlarmClock.AlarmStore", true);
            var schedulerType = assembly.GetType("AlarmClock.AlarmScheduler", true);
            var timeType = assembly.GetType("AlarmClock.AlarmTime", true);
            _store = AccessTools.Property(pluginType, "Store");
            _records = AccessTools.Property(storeType, "Records");
            _ringer = AccessTools.Property(_alarmType, "Ringer");
            _isRinging = AccessTools.Property(ringerType, "IsRinging");
            _instanceId = AccessTools.Field(recordType, "InstanceId");
            _prefabIndex = AccessTools.Field(recordType, "PrefabIndex");
            _minute = AccessTools.Field(recordType, "Minute");
            _enabled = AccessTools.Field(recordType, "Enabled");
            _nextDue = AccessTools.Field(recordType, "NextDue");
            _tryGet = AccessTools.Method(storeType, "TryGet", new[] { typeof(int), typeof(int), recordType.MakeByRefType() });
            _getOrCreate = AccessTools.Method(storeType, "GetOrCreate", new[] { typeof(int), typeof(int) });
            _tryNow = AccessTools.Method(schedulerType, "TryNow", new[] { typeof(double).MakeByRefType() });
            _nextOccurrence = AccessTools.Method(timeType, "NextOccurrenceAfter", new[] { typeof(int), typeof(double) });
            _stopRinging = AccessTools.Method(ringerType, "StopRinging", Type.EmptyTypes);
            var scroll = AccessTools.Method(_alarmType, "HandleScroll", Type.EmptyTypes);
            var activate = AccessTools.Method(_alarmType, "OnAltActivate", Type.EmptyTypes);
            var startRinging = AccessTools.Method(ringerType, "StartRinging", Type.EmptyTypes);
            if (_store == null || _records == null || _ringer == null || _isRinging == null ||
                _instanceId == null || _prefabIndex == null || _minute == null || _enabled == null || _nextDue == null ||
                _tryGet == null || _getOrCreate == null || _tryNow == null || _nextOccurrence == null ||
                _stopRinging == null || scroll == null || activate == null || startRinging == null)
                throw new MissingMemberException("Alarm Clock's chronometer, ringer, or saved record contract changed.");

            var type = typeof(AlarmClockCompat);
            harmony.Patch(scroll, prefix: new HarmonyMethod(type, nameof(BeforeEdit)),
                postfix: new HarmonyMethod(type, nameof(AfterScroll)));
            harmony.Patch(activate, prefix: new HarmonyMethod(type, nameof(BeforeEdit)),
                postfix: new HarmonyMethod(type, nameof(AfterActivate)));
            harmony.Patch(startRinging, postfix: new HarmonyMethod(type, nameof(AfterRing)));
            Ready = true;
        }

        private struct Edit
        {
            public SaveablePrefab Saveable;
            public AlarmClockStateMsg Previous;
            public bool Ringing;
        }

        private static bool BeforeEdit(Component __instance, out Edit __state)
        {
            __state = default;
            try
            {
                if (!Active) return true;
                var clock = __instance.GetComponent<ShipItemClock>();
                if (clock == null) return true;
                var items = ItemSync.Instance;
                if (InteractionContext.Suppressed ||
                    (items?.IsRemoteHeld(clock) == true && items.LocalHeldItem != clock)) return false;
                var saveable = clock.GetComponent<SaveablePrefab>();
                if (saveable == null || saveable.instanceId <= 0 ||
                    items?.FindByInstanceId(saveable.instanceId) != clock) return true;
                __state.Saveable = saveable;
                __state.Previous = Read(saveable.instanceId, saveable.prefabIndex);
                var ringer = _ringer.GetValue(__instance, null);
                __state.Ringing = ringer != null && (bool)_isRinging.GetValue(ringer, null);
            }
            catch (Exception e) { Warn("capture edit", e); }
            return true;
        }

        private static void AfterScroll(Edit __state)
        {
            try { PublishSetting(__state); }
            catch (Exception e) { Warn("share scroll", e); }
        }

        private static void AfterActivate(Component __instance, bool __result, Edit __state)
        {
            try
            {
                var saveable = __state.Saveable;
                if (!__result || !Active || saveable == null) return;
                var ringer = _ringer.GetValue(__instance, null);
                if (__state.Ringing && ringer != null && !(bool)_isRinging.GetValue(ringer, null))
                {
                    Send(new AlarmClockStateMsg
                    {
                        Action = AlarmClockAction.Dismiss, InstanceId = saveable.instanceId, PrefabIndex = saveable.prefabIndex
                    });
                    return;
                }
                PublishSetting(__state);
            }
            catch (Exception e) { Warn("share alt action", e); }
        }

        private static void PublishSetting(Edit edit)
        {
            if (!Active || edit.Saveable == null) return;
            var current = Read(edit.Saveable.instanceId, edit.Saveable.prefabIndex);
            if (current != null && (edit.Previous == null || current.Minute != edit.Previous.Minute ||
                current.Enabled != edit.Previous.Enabled || !current.NextDue.Equals(edit.Previous.NextDue)))
                Send(current);
        }

        private static void AfterRing(Component __instance)
        {
            try
            {
                if (!Ready || CoopBehaviour.Instance?.PlayingCoop != true) return;
                var sleep = SleepSync.Instance;
                uint cycle = sleep?.SharedSleepCycle ?? 0;
                sleep?.WakeFromClockAlarm(Active ? cycle : 0, remote: false);
                if (!Active || SessionGateway.IsP2PHost(Net) || (cycle == 0 && !SessionGateway.IsDedicatedPlaying)) return;
                var saveable = __instance.GetComponent<SaveablePrefab>();
                if (saveable == null || saveable.instanceId <= 0 ||
                    !(ItemSync.Instance?.FindByInstanceId(saveable.instanceId) is ShipItemClock)) return;
                Send(new AlarmClockStateMsg
                {
                    Action = AlarmClockAction.Wake, InstanceId = saveable.instanceId,
                    PrefabIndex = saveable.prefabIndex, Cycle = cycle
                });
            }
            catch (Exception e) { Warn("wake from alarm", e); }
        }

        public static void OnRemote(AlarmClockStateMsg message, NetPeer peer)
        {
            try
            {
                if (!Active || message == null || message.InstanceId <= 0 ||
                    message.Minute < 0 || message.Minute >= 1440 ||
                    double.IsNaN(message.NextDue) || double.IsInfinity(message.NextDue))
                    return;
                bool serverPush = SessionGateway.IsDedicatedCatchingUp || SessionGateway.IsServerPushInDedicated(Net, peer);
                bool leader = SessionGateway.IsHostOrBubbleLeader(Net) && !serverPush;
                var clock = ItemSync.Instance?.FindByInstanceId(message.InstanceId) as ShipItemClock;
                if (leader)
                {
                    if (!SessionGateway.HasPeerModFeature(Net, peer, ModFeatures.AlarmClock) ||
                        clock == null || clock.GetComponent<SaveablePrefab>()?.prefabIndex != message.PrefabIndex) return;
                }

                switch (message.Action)
                {
                    case AlarmClockAction.Setting:
                        ApplySetting(message, leader);
                        if (leader) Send(message);
                        break;
                    case AlarmClockAction.Dismiss:
                        if (clock != null)
                        {
                            var alarm = clock.GetComponent(_alarmType);
                            var ringer = alarm == null ? null : _ringer.GetValue(alarm, null);
                            if (ringer != null && (bool)_isRinging.GetValue(ringer, null))
                                _stopRinging.Invoke(ringer, null);
                        }
                        if (leader) Send(message);
                        break;
                    case AlarmClockAction.Wake:
                        if (leader)
                        {
                            SleepSync.Instance?.WakeFromClockAlarm(message.Cycle, remote: true);
                            if (SessionGateway.IsDedicatedPlaying) Send(message);
                        }
                        else if (SessionGateway.IsDedicatedPlaying)
                        {
                            SleepSync.Instance?.WakeFromClockAlarm(message.Cycle, remote: true);
                        }
                        break;
                }
            }
            catch (Exception e) { Warn("apply alarm state", e); }
        }

        public static void ResyncTo(NetPeer peer)
        {
            try
            {
                if (!Active || !SessionGateway.IsP2PHost(Net) || !SessionGateway.HasPeerModFeature(Net, peer, ModFeatures.AlarmClock)) return;
                var store = _store.GetValue(null, null);
                if (store == null) return;
                if (_records.GetValue(store, null) is IEnumerable records)
                    foreach (var record in records)
                        if (record != null)
                            peer.Send(StateOf(record), DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Warn("send alarm baseline", e); }
        }

        private static void ApplySetting(AlarmClockStateMsg setting, bool host)
        {
            var store = _store.GetValue(null, null);
            if (store == null) return;
            var record = _getOrCreate.Invoke(store, new object[] { setting.InstanceId, setting.PrefabIndex });
            if (record == null) return;
            if (host)
            {
                var now = new object[] { 0d };
                setting.NextDue = (bool)_tryNow.Invoke(null, now)
                    ? (double)_nextOccurrence.Invoke(null, new[] { (object)setting.Minute, now[0] })
                    : (double)_nextDue.GetValue(record);
            }
            _minute.SetValue(record, setting.Minute);
            _enabled.SetValue(record, setting.Enabled);
            _nextDue.SetValue(record, setting.NextDue);
        }

        private static AlarmClockStateMsg Read(int id, int prefab)
        {
            var store = _store.GetValue(null, null);
            if (store == null) return null;
            var args = new object[] { id, prefab, null };
            return (bool)_tryGet.Invoke(store, args) && args[2] != null ? StateOf(args[2]) : null;
        }

        private static AlarmClockStateMsg StateOf(object record) => new AlarmClockStateMsg
        {
            Action = AlarmClockAction.Setting,
            InstanceId = (int)_instanceId.GetValue(record),
            PrefabIndex = (int)_prefabIndex.GetValue(record),
            Minute = (int)_minute.GetValue(record),
            Enabled = (bool)_enabled.GetValue(record),
            NextDue = (double)_nextDue.GetValue(record),
        };

        private static void Send(AlarmClockStateMsg message)
            => SessionGateway.SendMod(Net, message, ModFeatures.AlarmClock, DeliveryMethod.ReliableOrdered);

        private static void Warn(string action, Exception e)
            => Plugin.Logger.ReportError("[AlarmClockCompat] Could not " + action, e.InnerException ?? e, ref _faults);
    }
}
