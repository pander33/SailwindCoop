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
            if (_type == null || !SessionGateway.IsBubbleMember(net) || InteractionContext.Suppressed)
                return true;
            try
            {
                var stove = _stove.GetValue(__instance) as ShipItemStove;
                if (stove == null || ItemSync.Instance?.IsRemoteSimulationItem(stove) != true) return true;
                if (BetterStovesCompat.Feature == ModFeatures.None || !SessionGateway.HasRemoteModFeature(net, BetterStovesCompat.Feature)) return true;
                var save = stove.GetComponent<SaveablePrefab>();
                if (save == null || save.instanceId == 0) return false;
                SessionGateway.SendMod(net, new OvenDoorRequestMsg { Stove = save.instanceId, Open = !(bool)_open.GetValue(__instance) },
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
            if (_type == null || world?.PlayingCoop != true || !SessionGateway.IsHostOrBubbleLeader(net) ||
                feature == ModFeatures.None || !SessionGateway.HasPeerModFeature(net, peer, feature)) return;
            try
            {
                var item = ItemSync.Instance?.ResolveHostItem(msg.Stove);
                var door = Door(item);
                if (!(door is MonoBehaviour behaviour) || behaviour == null || (bool)_moving.GetValue(door) ||
                    (bool)_open.GetValue(door) == msg.Open || !(_leaf.GetValue(door) is Transform leaf) || leaf == null) return;
                var swing = (IEnumerator)_swing.Invoke(door, new object[] { msg.Open });
                behaviour.StartCoroutine(swing);
            }
            catch (Exception error) { Warn(error); }
        }

        internal static byte Capture(ShipItem item)
        {
            var door = Door(item);
            return door == null ? (byte)0 : (bool)_open.GetValue(door) ? (byte)2 : (byte)1;
        }

        internal static void Apply(ShipItem item, byte state)
        {
            if (state == 0 || !SessionGateway.IsBubbleMember(CoopBehaviour.Instance?.Net)) return;
            var door = Door(item);
            if (door == null) return;
            bool open = state == 2;
            _open.SetValue(door, open);
            if (_leaf.GetValue(door) is Transform leaf && leaf != null)
                leaf.localRotation = (Quaternion)(open ? _openRot : _shutRot).GetValue(door);
        }

        private static Component Door(ShipItem item) =>
            _type != null && item is ShipItemStove ? item.GetComponentInChildren(_type, true) : null;

        private static void Warn(Exception error)
            => Plugin.Logger.ReportError("[Better Stoves] oven door sync failed", error.InnerException ?? error, ref _faults);
    }
}
