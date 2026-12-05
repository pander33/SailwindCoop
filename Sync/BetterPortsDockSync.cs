using System;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class BetterPortsDockSync
    {
        private static FieldInfo _dryDock;
        private static bool? _closed;
        private static float _nextCheck;
        private static GameObject _lastDock;
        private static CoopLog.Repeat _faults;

        internal static bool Ready => _dryDock != null;
        private static CoopNet Net => CoopBehaviour.Instance?.Net;

        internal static void Init()
        {
            _dryDock = null;
            if (!Chainloader.PluginInfos.TryGetValue(WorldContentCompat.BetterPortsGuid, out var mod) ||
                mod?.Instance == null) return;
            var patches = mod.Instance.GetType().Assembly.GetType("BetterPorts.Patches");
            var field = patches != null ? AccessTools.Field(patches, "drydock") : null;
            if (field == null || !field.IsStatic || field.FieldType != typeof(GameObject))
                throw new MissingFieldException("BetterPorts.Patches", "drydock");
            _dryDock = field;
        }

        internal static void Reset()
        {
            _closed = null;
            _lastDock = null;
            _nextCheck = 0f;
            _faults = default;
        }

        internal static void Tick()
        {
            if (!Ready || CoopBehaviour.Instance?.PlayingCoop != true || Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 0.25f;
            try
            {
                if (Net.Role == Role.Client && !_closed.HasValue) return;
                if (!TryDock(out var dock, out var mask, out var left, out var right)) return;
                if (Net.Role == Role.Host)
                {
                    bool closed = mask.gameObject.activeSelf;
                    if (_lastDock == dock && _closed == closed) return;
                    _lastDock = dock;
                    _closed = closed;
                    Net.SendMod(new BetterPortsDockMsg { Closed = closed }, ModFeatures.BetterPorts,
                        DeliveryMethod.ReliableOrdered);
                    return;
                }
                Apply(_closed.Value, mask, left, right);
            }
            catch (Exception error) { Warn(error); }
        }

        internal static void OnRemote(BetterPortsDockMsg state)
        {
            if (!Ready || Net?.Role != Role.Client || (Net.HostModFeatures & ModFeatures.BetterPorts) == 0) return;
            _closed = state.Closed;
            _nextCheck = 0f;
        }

        internal static void ResyncTo(NetPeer peer)
        {
            if (!Ready || Net?.Role != Role.Host || (Net.FeaturesOf(peer) & ModFeatures.BetterPorts) == 0) return;
            try
            {
                if (TryDock(out _, out var mask, out _, out _))
                    peer.Send(new BetterPortsDockMsg { Closed = mask.gameObject.activeSelf }, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception error) { Warn(error); }
        }

        private static bool TryDock(out GameObject dock, out Transform mask, out Transform left, out Transform right)
        {
            dock = _dryDock.GetValue(null) as GameObject;
            mask = dock != null ? dock.transform.Find("water mask") : null;
            left = dock != null ? dock.transform.Find("drydock left") : null;
            right = dock != null ? dock.transform.Find("drydock right") : null;
            return mask != null && left != null && right != null;
        }

        private static void Apply(bool closed, Transform mask, Transform left, Transform right)
        {
            if (mask.gameObject.activeSelf != closed) mask.gameObject.SetActive(closed);
            var leftRotation = closed ? Quaternion.identity : Quaternion.Euler(0f, 0f, 135f);
            var rightRotation = closed ? Quaternion.identity : Quaternion.Euler(0f, 0f, -135f);
            if (left.localRotation != leftRotation) left.localRotation = leftRotation;
            if (right.localRotation != rightRotation) right.localRotation = rightRotation;
        }

        private static void Warn(Exception error)
            => Plugin.Logger.ReportError("[Better Ports] Dry dock sync failed", error, ref _faults);
    }
}
