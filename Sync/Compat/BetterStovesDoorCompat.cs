using System;
using System.Reflection;
using System.Collections;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class BetterStovesDoorCompat
    {
        private static Type _type;
        private static FieldInfo _stove, _open, _leaf, _openRot, _shutRot, _moving;
        private static MethodInfo _swing;
        private static readonly System.Collections.Generic.Dictionary<int, bool> _swingTargets =
            new System.Collections.Generic.Dictionary<int, bool>();
        private static CoopLog.Repeat _faults;

        internal static void Install(Harmony harmony)
        {
            _type = null;
            if (!Chainloader.PluginInfos.TryGetValue(BetterStovesCompat.Guid, out var mod) || mod?.Instance == null) return;
            var type = mod.Instance.GetType().Assembly.GetType("BetterStoves.HearthDoorLeaf");
            if (type == null) return; // releases before ovens with movable doors
            _stove = Resolve(type, "stove");
            _open = Resolve(type, "open");
            _leaf = Resolve(type, "leaf");
            _openRot = Resolve(type, "openRot");
            _shutRot = Resolve(type, "shutRot");
            _moving = Resolve(type, "_moving");
            _swing = AccessTools.Method(type, "Swing", new[] { typeof(bool) }) ??
                throw new MissingMethodException(type.FullName, "Swing");
            var activate = AccessTools.Method(type, "OnActivate", new[] { typeof(GoPointer) }) ??
                throw new MissingMethodException(type.FullName, "OnActivate");
            harmony.Patch(activate, prefix: new HarmonyMethod(typeof(BetterStovesDoorCompat), nameof(BeforeActivate)));
            _type = type;
        }

        private static FieldInfo Resolve(Type type, string name) =>
            AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name);

        private static bool BeforeActivate(Component __instance)
        {
            var net = CoopBehaviour.Instance?.Net;
            if (_type == null || !ModApi.ModSyncOwnership.AdapterMayRun(BetterStovesCompat.Guid) || !SessionGateway.IsBubbleMember() || InteractionContext.Suppressed)
                return true;
            try
            {
                var stove = _stove.GetValue(__instance) as ShipItemStove;
                if (stove == null || ItemSync.Instance?.IsRemoteSimulationItem(stove) != true) return true;
                if (BetterStovesCompat.Feature == ModFeatures.None || !SessionGateway.HasRemoteModFeature(BetterStovesCompat.Feature)) return true;
                var save = stove.GetComponent<SaveablePrefab>();
                if (save == null || save.instanceId == 0) return false;
                SessionGateway.SendMod(new OvenDoorRequestMsg { Stove = save.instanceId, Open = !(bool)_open.GetValue(__instance) },
                    BetterStovesCompat.Feature, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception error) { Warn(error); }
            return false;
        }

        internal static void OnRequest(OvenDoorRequestMsg msg, NetPeer peer)
        {
            var world = CoopBehaviour.Instance;
            var net = world?.Net;
            var feature = BetterStovesCompat.Feature;
            if (_type == null || world?.PlayingCoop != true || !SessionGateway.IsHostOrBubbleLeader() ||
                feature == ModFeatures.None || !SessionGateway.HasPeerModFeature(feature)) return;
            try
            {
                var item = ItemSync.Instance?.ResolveHostItem(msg.Stove);
                var doors = Doors(item);
                if (doors == null) return;
                for (int i = 0; i < doors.Length; i++)
                {
                    var door = doors[i];
                    if (!(door is MonoBehaviour behaviour) || behaviour == null || (bool)_moving.GetValue(door) ||
                        (bool)_open.GetValue(door) == msg.Open || !(_leaf.GetValue(door) is Transform leaf) || leaf == null)
                        continue;
                    var swing = (IEnumerator)_swing.Invoke(door, new object[] { msg.Open });
                    behaviour.StartCoroutine(swing);
                }
            }
            catch (Exception error) { Warn(error); }
        }

        internal static byte Capture(ShipItem item)
        {
            var doors = Doors(item);
            if (doors == null || doors.Length == 0) return 0;
            for (int i = 0; i < doors.Length; i++)
            {
                if (doors[i] != null && (bool)_open.GetValue(doors[i]))
                    return 2;
            }
            return 1;
        }

        internal static void Reset() => _swingTargets.Clear();

        internal static void Apply(ShipItem item, byte state)
        {
            if (state == 0) return;
            if (!SessionGateway.IsBubbleMember() &&
                !SessionGateway.IsDedicatedCatchingUp &&
                !SessionGateway.IsServerPushInDedicated())
                return;
            var doors = Doors(item);
            if (doors == null || doors.Length == 0) return;
            bool open = state == 2;
            for (int i = 0; i < doors.Length; i++)
            {
                var door = doors[i];
                if (door == null) continue;
                int id = door.GetInstanceID();
                bool isMoving = (bool)_moving.GetValue(door);
                bool isOpen = (bool)_open.GetValue(door);
                if (!isMoving)
                {
                    _swingTargets.Remove(id);
                    if (isOpen == open)
                    {
                        if (_leaf.GetValue(door) is Transform idleLeaf && idleLeaf != null)
                            idleLeaf.localRotation = (Quaternion)(open ? _openRot : _shutRot).GetValue(door);
                        continue;
                    }
                }
                else if (_swingTargets.TryGetValue(id, out bool targetOpen) && targetOpen == open)
                {
                    continue;
                }

                if (!GameState.currentlyLoading &&
                    door is MonoBehaviour behaviour &&
                    behaviour.isActiveAndEnabled &&
                    behaviour.gameObject.activeInHierarchy &&
                    _leaf.GetValue(door) is Transform swingLeaf &&
                    swingLeaf != null)
                {
                    if (isMoving)
                        behaviour.StopAllCoroutines();
                    if (_swingTargets.Count > 128) _swingTargets.Clear();
                    _swingTargets[id] = open;
                    var swing = (IEnumerator)_swing.Invoke(door, new object[] { open });
                    behaviour.StartCoroutine(swing);
                }
                else
                {
                    _swingTargets.Remove(id);
                    _moving.SetValue(door, false);
                    _open.SetValue(door, open);
                    if (_leaf.GetValue(door) is Transform leaf && leaf != null)
                        leaf.localRotation = (Quaternion)(open ? _openRot : _shutRot).GetValue(door);
                }
            }
        }

        private static Component[] Doors(ShipItem item) =>
            _type != null && item is ShipItemStove && ModApi.ModSyncOwnership.AdapterMayRun(BetterStovesCompat.Guid) ? item.GetComponentsInChildren(_type, true) : null;

        private static void Warn(Exception error)
            => Plugin.Logger.ReportError("[Better Stoves] oven door sync failed", error.InnerException ?? error, ref _faults);
    }
}
