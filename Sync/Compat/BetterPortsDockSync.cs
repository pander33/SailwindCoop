using System;
using System.Collections.Generic;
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
        private static readonly HashSet<uint> _remoteInDock = new HashSet<uint>();
        private static FieldInfo _dryDock;
        private static bool? _clientSentInDock;
        private static bool? _remoteClosed;
        private static bool? _appliedClosed;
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
            _remoteInDock.Clear();
            _clientSentInDock = null;
            _remoteClosed = null;
            _appliedClosed = null;
            _lastDock = null;
            _nextCheck = 0f;
            _faults = default;
        }

        internal static void ClearRemoteActor(uint actor)
        {
            if (actor != 0 && _remoteInDock.Remove(actor)) _nextCheck = 0f;
        }

        internal static void Tick()
        {
            if (!Ready || CoopBehaviour.Instance?.PlayingCoop != true || Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 0.25f;
            try
            {
                if (!TryDock(out var dock, out var mask, out var left, out var right)) return;
                bool localInDock = IsLocalInFortDock(dock);
                if (SessionGateway.IsP2PHost(Net))
                {
                    bool closed = localInDock || _remoteInDock.Count > 0;
                    Apply(closed, mask, left, right);
                    if (_lastDock == dock && _appliedClosed == closed) return;
                    _lastDock = dock;
                    _appliedClosed = closed;
                    SessionGateway.SendMod(Net, new BetterPortsDockMsg { Closed = closed }, ModFeatures.BetterPorts,
                        DeliveryMethod.ReliableOrdered);
                    return;
                }
                if (SessionGateway.IsP2PClientOrDedicated(Net))
                {
                    if (SessionGateway.HasRemoteModFeature(Net, ModFeatures.BetterPorts) && _clientSentInDock != localInDock)
                    {
                        _clientSentInDock = localInDock;
                        SessionGateway.SendMod(Net, new BetterPortsDockMsg { Closed = localInDock }, ModFeatures.BetterPorts,
                            DeliveryMethod.ReliableOrdered);
                    }
                    if (localInDock || _remoteClosed.HasValue)
                        Apply(localInDock || (_remoteClosed ?? false), mask, left, right);
                }
            }
            catch (Exception error) { Warn(error); }
        }

        internal static void OnRemote(BetterPortsDockMsg state, NetPeer fromPeer)
        {
            if (!Ready || Net == null) return;
            if (SessionGateway.CanReceiveClientModState(Net))
            {
                if (!SessionGateway.HasRemoteModFeature(Net, ModFeatures.BetterPorts)) return;
                _remoteClosed = state.Closed;
                _nextCheck = 0f;
                return;
            }
            if (SessionGateway.IsP2PHost(Net))
            {
                if (fromPeer == null || !SessionGateway.HasPeerModFeature(Net, fromPeer, ModFeatures.BetterPorts)) return;
                uint actor = SessionGateway.SenderNetId(Net, fromPeer);
                if (actor == 0) return;
                bool changed = state.Closed ? _remoteInDock.Add(actor) : _remoteInDock.Remove(actor);
                if (changed) _nextCheck = 0f;
            }
        }

        internal static void ResyncTo(NetPeer peer)
        {
            if (!Ready || !SessionGateway.IsP2PHost(Net) || !SessionGateway.HasPeerModFeature(Net, peer, ModFeatures.BetterPorts)) return;
            try
            {
                bool closed = TryDock(out var dock, out _, out _, out _)
                    ? IsLocalInFortDock(dock) || _remoteInDock.Count > 0
                    : _appliedClosed ?? false;
                peer.Send(new BetterPortsDockMsg { Closed = closed }, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception error) { Warn(error); }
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
