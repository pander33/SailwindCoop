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
        private const float GateSlewDegPerSec = 90f;
        private static FieldInfo _dryDock;
        private static bool? _clientSentInDock;
        private static bool? _remoteClosed;
        private static bool _targetClosed;
        private static bool _hasTargetClosed;
        private static float _nextCheck;
        private static GameObject _slewedDock;
        private static CoopLog.Repeat _faults;

        internal static bool Ready => _dryDock != null && ModApi.ModSyncOwnership.AdapterMayRun(WorldContentCompat.BetterPortsGuid);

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
            _clientSentInDock = null;
            _remoteClosed = null;
            _targetClosed = false;
            _hasTargetClosed = false;
            _slewedDock = null;
            _nextCheck = 0f;
            _faults = default;
        }

        internal static void Tick()
        {
            if (!Ready || !SessionGateway.IsDedicatedPlaying || CoopBehaviour.Instance?.PlayingCoop != true) return;
            try
            {
                if (!TryDock(out var dock, out var mask, out var left, out var right)) return;

                if (Time.unscaledTime >= _nextCheck)
                {
                    _nextCheck = Time.unscaledTime + 0.25f;
                    bool localInDock = IsLocalInFortDock(dock);
                    if (SessionGateway.HasRemoteModFeature(ModFeatures.BetterPorts) && _clientSentInDock != localInDock)
                    {
                        _clientSentInDock = localInDock;
                        SessionGateway.SendMod(new BetterPortsDockMsg { Closed = localInDock }, ModFeatures.BetterPorts,
                            DeliveryMethod.ReliableOrdered);
                    }
                    if (localInDock || _remoteClosed.HasValue)
                        Apply(localInDock || (_remoteClosed ?? false), mask, left, right, dock);
                }

                if (_hasTargetClosed && _slewedDock == dock)
                    SlewGates(left, right);
            }
            catch (Exception error) { Warn(error); }
        }

        // Occupancy is global. Leaving this client's bubble does not mean leaving the dock.
        internal static void OnRemote(BetterPortsDockMsg state)
        {
            if (!Ready || !(SessionGateway.IsDedicatedPlaying || SessionGateway.IsDedicatedCatchingUp) ||
                !SessionGateway.HasRemoteModFeature(ModFeatures.BetterPorts)) return;
            _remoteClosed = state.Closed;
            _nextCheck = 0f;
        }

        private static bool IsLocalInFortDock(GameObject dock)
        {
            var shipyard = GameState.currentShipyard;
            if (shipyard == null || dock == null) return false;
            if (dock.transform.parent != null && shipyard.transform.IsChildOf(dock.transform.parent)) return true;
            return (shipyard.transform.position - dock.transform.position).sqrMagnitude < 1500f * 1500f;
        }

        private static bool TryDock(out GameObject dock, out Transform mask, out Transform left, out Transform right)
        {
            dock = _dryDock.GetValue(null) as GameObject;
            mask = dock != null ? dock.transform.Find("water mask") : null;
            left = dock != null ? dock.transform.Find("drydock left") : null;
            right = dock != null ? dock.transform.Find("drydock right") : null;
            return mask != null && left != null && right != null;
        }

        private static void Apply(bool closed, Transform mask, Transform left, Transform right, GameObject dock)
        {
            if (mask.gameObject.activeSelf != closed) mask.gameObject.SetActive(closed);
            bool snap = !_hasTargetClosed || _slewedDock != dock || GameState.currentlyLoading;
            _targetClosed = closed;
            _hasTargetClosed = true;
            _slewedDock = dock;
            if (!snap) return;
            var leftRotation = closed ? Quaternion.identity : Quaternion.Euler(0f, 0f, 135f);
            var rightRotation = closed ? Quaternion.identity : Quaternion.Euler(0f, 0f, -135f);
            if (left.localRotation != leftRotation) left.localRotation = leftRotation;
            if (right.localRotation != rightRotation) right.localRotation = rightRotation;
        }

        private static void SlewGates(Transform left, Transform right)
        {
            float maxDeg = GateSlewDegPerSec * Time.unscaledDeltaTime;
            if (maxDeg <= 0f) return;
            var leftTarget = _targetClosed ? Quaternion.identity : Quaternion.Euler(0f, 0f, 135f);
            var rightTarget = _targetClosed ? Quaternion.identity : Quaternion.Euler(0f, 0f, -135f);
            if (left.localRotation != leftTarget)
                left.localRotation = Quaternion.RotateTowards(left.localRotation, leftTarget, maxDeg);
            if (right.localRotation != rightTarget)
                right.localRotation = Quaternion.RotateTowards(right.localRotation, rightTarget, maxDeg);
        }

        private static void Warn(Exception error)
            => Plugin.Logger.ReportError("[Better Ports] Dry dock sync failed", error, ref _faults);
    }
}
