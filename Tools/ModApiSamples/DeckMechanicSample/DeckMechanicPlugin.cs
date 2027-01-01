using System;
using System.Collections.Generic;
using BepInEx;
using SailwindCoop.ModBridge;
using UnityEngine;

namespace DeckMechanicSample
{
    /// <summary>
    /// Zero-dependency Tier 1 sample (CoopModBridge.cs, C# 5.0, ABI 1) demonstrating:
    /// - Deterministic ConfigFingerprint;
    /// - Bubble authority gating (SimulatesBoat, BubbleAuthorityChanged, VesselSimulationAcquired);
    /// - Persistent ScopeVessel state replication;
    /// - Correlated RPC to the bubble leader (SendRpcToBubbleLeader / RegisterRpcHandler);
    /// - Boat-local snapshot interpolation via CreateInterpolator + TryGetNetworkTimeMs.
    /// </summary>
    [BepInPlugin(ModGuid, "Deck Mechanic Sample", "2.0.0")]
    [BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class DeckMechanicPlugin : BaseUnityPlugin
    {
        public const string ModGuid = "examples.sailwind.deckmechanic";
        private const ushort StateKeyDeckCounter = 1;
        private const ushort RpcToggleWinch = 101;

        private CoopModBridge _bridge;
        private IDisposable _bodyWatch;
        private readonly Dictionary<ushort, Guid> _loaded = new Dictionary<ushort, Guid>();
        // Only bridge the gap between a local increment and its echo in the state mirror.
        private readonly Dictionary<Guid, int> _pendingCounters = new Dictionary<Guid, int>();
        private sealed class BoatVisual
        {
            public Guid VesselId;
            public uint Handle;
        }

        private readonly Dictionary<ushort, BoatVisual> _visuals = new Dictionary<ushort, BoatVisual>();

        private void Awake()
        {
            uint cfgFp = CoopModBridge.ComputeConfigFingerprint("mode=standard", "maxRate=10");
            CoopModBridge.SessionCapabilities caps;
            if (!CoopModBridge.TryCreate(
                ModGuid,
                "Deck Mechanic Sample",
                "2.0.0",
                out _bridge,
                out caps,
                schemaVersion: 2,
                requirementPolicy: CoopModBridge.PolicySessionSymmetric,
                configFingerprint: cfgFp))
            {
                Logger.LogWarning("DeckMechanicSample disabled: " + caps.Status + "/" + caps.Reason);
                enabled = false;
                return;
            }

            _bridge.SessionStarted += OnSessionStarted;
            _bridge.SessionEnded += OnSessionEnded;
            _bridge.BubbleAuthorityChanged += OnBubbleAuthorityChanged;
            _bridge.VesselSimulationAcquired += OnVesselAcquired;
            _bridge.VesselSimulationReleased += OnVesselReleased;
            _bridge.StateChanged += OnStateChanged;
            _bridge.RegisterRpcHandler(RpcToggleWinch, HandleToggleWinchRpc);
            _bodyWatch = _bridge.WatchVesselBodies(AttachBody, DetachBody);
        }

        private void OnDestroy()
        {
            if (_bodyWatch != null) _bodyWatch.Dispose();
            ClearSession();
            if (_bridge != null)
            {
                _bridge.RegisterRpcHandler(RpcToggleWinch, null);
                _bridge.SessionStarted -= OnSessionStarted;
                _bridge.SessionEnded -= OnSessionEnded;
                _bridge.BubbleAuthorityChanged -= OnBubbleAuthorityChanged;
                _bridge.VesselSimulationAcquired -= OnVesselAcquired;
                _bridge.VesselSimulationReleased -= OnVesselReleased;
                _bridge.StateChanged -= OnStateChanged;
                _bridge.Dispose();
            }
        }

        private void OnSessionStarted(byte topology, uint localNetId, Guid localPlayerId, bool isBubbleLeader, bool isWorldAuthority)
        {
            ClearSession();
            Logger.LogInfo("Session started (topo=" + topology + ", leader=" + isBubbleLeader + ").");
        }

        private void OnSessionEnded(string reason)
        {
            ClearSession();
        }

        private void OnBubbleAuthorityChanged(uint bubbleId, uint bubbleEpoch, uint leaderNetId, bool isLeader, bool wasLeader, string reason)
        {
            if (isLeader != wasLeader)
                Logger.LogInfo("Bubble authority changed: bubble=" + bubbleId + " leader=" + isLeader + " (" + reason + ")");
        }

        private void AttachBody(ushort slot, Guid vesselId, int template, bool clone, Transform body)
        {
            // Install ship-specific visuals under body here. Never search by a global object name.
            _loaded[slot] = vesselId;
        }

        private void DetachBody(ushort slot, Guid vesselId)
        {
            _loaded.Remove(slot);
            DropVisual(slot, vesselId);
        }

        private void DropVisual(ushort slot, Guid vesselId)
        {
            BoatVisual visual;
            if (!_visuals.TryGetValue(slot, out visual) || visual.VesselId != vesselId) return;
            _visuals.Remove(slot);
            CoopModBridge.DisposeInterpolator(visual.Handle);
        }

        private void ClearSession()
        {
            _loaded.Clear();
            _pendingCounters.Clear();
            foreach (BoatVisual visual in _visuals.Values)
                CoopModBridge.DisposeInterpolator(visual.Handle);
            _visuals.Clear();
        }

        private bool TryResolve(ushort slot, out Guid id)
        {
            id = Guid.Empty;
            var caps = _bridge.GetSessionCapabilities();
            if (slot == 0 || slot == ushort.MaxValue || (!caps.IsReady && !caps.CanRunSolo)) return false;
            if (caps.IsReady && CoopModBridge.HasVesselDiscovery)
            {
                int template;
                bool clone;
                return _bridge.TryGetVesselInfo(slot, out id, out template, out clone);
            }
            if (_bridge.TryGetVesselId(slot, out id) && id != Guid.Empty) return true;
            id = Guid.Empty;
            return caps.CanRunSolo;
        }

        private bool Matches(ushort slot, Guid expected)
        {
            Guid current;
            return TryResolve(slot, out current) && current == expected;
        }

        private static Guid ReadId(byte[] bytes, int offset)
        {
            byte[] id = new byte[16];
            Buffer.BlockCopy(bytes, offset, id, 0, id.Length);
            return new Guid(id);
        }

        private int ReadCounter(ushort slot, Guid id)
        {
            int cached;
            if (id != Guid.Empty && _pendingCounters.TryGetValue(id, out cached)) return cached;
            byte[] raw;
            uint revision;
            if (!_bridge.TryGetState(CoopModBridge.ScopeVessel, StateKeyDeckCounter, out raw, out revision, boatIndex: slot) ||
                raw == null || raw.Length != 20 || ReadId(raw, 0) != id) return 0;
            return BitConverter.ToInt32(raw, 16);
        }

        private bool TryIncrement(ushort slot, Guid id, int amount, out int next)
        {
            next = 0;
            if (!Matches(slot, id) || !_bridge.SimulatesBoat(slot)) return false;
            next = ReadCounter(slot, id) + amount;
            byte[] value = new byte[20];
            id.ToByteArray().CopyTo(value, 0);
            BitConverter.GetBytes(next).CopyTo(value, 16);
            if (!Matches(slot, id) || !_bridge.SimulatesBoat(slot) ||
                !_bridge.SetState(CoopModBridge.ScopeVessel, StateKeyDeckCounter, value, boatIndex: slot))
                return false;
            if (id != Guid.Empty && !_bridge.GetSessionCapabilities().CanRunSolo) _pendingCounters[id] = next;
            return true;
        }

        private void OnVesselReleased(ushort boatIndex, Guid vesselId, string reason)
        {
            _pendingCounters.Remove(vesselId);
        }

        private void OnVesselAcquired(ushort boatIndex, Guid vesselId, byte reason, double elapsedGameHours, double elapsedRealSec)
        {
            DropVisual(boatIndex, vesselId);
            if (!Matches(boatIndex, vesselId) || !_bridge.SimulatesBoat(boatIndex)) return;
            // A different leader may have advanced the counter while this hull was away.
            // Read the new baseline before applying elapsed time or the next command.
            _pendingCounters.Remove(vesselId);
            int next;
            if (elapsedGameHours >= 1.0)
                TryIncrement(boatIndex, vesselId, (int)Math.Floor(elapsedGameHours), out next);
        }

        private void OnStateChanged(
            byte scope, ushort keyId, ushort boatIndex, Guid vesselId, uint itemId, Guid playerId,
            string sceneKey, uint revision, bool deleted, bool fromServerPlugin, bool isBaseline, byte[] value)
        {
            if (scope != CoopModBridge.ScopeVessel || keyId != StateKeyDeckCounter) return;
            Guid current;
            if (!TryResolve(boatIndex, out current) || current == Guid.Empty ||
                (vesselId != Guid.Empty && vesselId != current)) return;
            if (deleted)
            {
                // An anonymous tombstone cannot identify the former occupant of a reused slot.
                if (vesselId == current) _pendingCounters.Remove(current);
                return;
            }
            // Two commands can arrive before the first echo. Echo 1 must not undo command 2.
            int pending;
            if (_pendingCounters.TryGetValue(current, out pending) && value != null && value.Length == 20 &&
                ReadId(value, 0) == current && BitConverter.ToInt32(value, 16) == pending)
                _pendingCounters.Remove(current);
        }

        private byte[] HandleToggleWinchRpc(uint senderNetId, ushort messageId, byte[] request)
        {
            if (messageId != RpcToggleWinch || request == null || request.Length != 18)
                return new byte[] { 0 };
            ushort slot = BitConverter.ToUInt16(request, 0);
            Guid id = ReadId(request, 2);
            int next;
            if (id == Guid.Empty || !_bridge.GetSessionCapabilities().IsReady ||
                !TryIncrement(slot, id, 1, out next)) return new byte[] { 0 };
            return BitConverter.GetBytes(next);
        }

        public void RequestDeckIncrement(ushort boatIndex)
        {
            Guid id;
            if (!TryResolve(boatIndex, out id)) return;
            if (_bridge.GetSessionCapabilities().CanRunSolo)
            {
                int next;
                TryIncrement(boatIndex, id, 1, out next);
                return;
            }
            byte[] request = new byte[18];
            BitConverter.GetBytes(boatIndex).CopyTo(request, 0);
            id.ToByteArray().CopyTo(request, 2);
            _bridge.SendRpcToBubbleLeader(RpcToggleWinch, request, delegate(byte[] resp)
            {
                if (resp != null && resp.Length == 4 && Matches(boatIndex, id))
                    Logger.LogInfo("Leader queued deck counter = " + BitConverter.ToInt32(resp, 0));
            }, 4000L);
        }

        // Call on the simulator. Send all four outputs alongside the slot in your pose packet.
        public bool TryCaptureVisualPose(ushort boatIndex, Transform part, out Guid id, out long tickMs,
            out Vector3 localPos, out Quaternion localRot)
        {
            id = Guid.Empty;
            tickMs = 0;
            localPos = Vector3.zero;
            localRot = Quaternion.identity;
            return part != null && TryResolve(boatIndex, out id) && id != Guid.Empty &&
                _bridge.SimulatesBoat(boatIndex) && CoopModBridge.TryGetNetworkTimeMs(out tickMs) &&
                _bridge.TryToBoatLocal(boatIndex, part.position, part.rotation, out localPos, out localRot);
        }

        // Call once per received snapshot. Preserve the sender's sample time across network jitter.
        public void PushVisualPose(ushort boatIndex, Guid id, long tickMs, Vector3 latestLocalPos, Quaternion latestLocalRot)
        {
            if (id == Guid.Empty || !Matches(boatIndex, id) || _bridge.SimulatesBoat(boatIndex)) return;
            Guid loadedId;
            if (_bodyWatch != null && (!_loaded.TryGetValue(boatIndex, out loadedId) || loadedId != id)) return;
            BoatVisual visual;
            if (!_visuals.TryGetValue(boatIndex, out visual) || visual.VesselId != id)
            {
                if (visual != null)
                {
                    CoopModBridge.DisposeInterpolator(visual.Handle);
                    _visuals.Remove(boatIndex);
                }
                uint handle = CoopModBridge.CreateInterpolator(1 /* BoatLocal */, 0.10f);
                if (handle == 0u) return;
                CoopModBridge.BindInterpolatorBoat(handle, boatIndex);
                visual = new BoatVisual { VesselId = id, Handle = handle };
                _visuals[boatIndex] = visual;
            }
            CoopModBridge.PushInterpolatorSnapshot(visual.Handle, tickMs, latestLocalPos, latestLocalRot);
        }

        // Call each render tick for the intended vessel, independently of packet arrival.
        public bool TrySampleVisualPose(ushort boatIndex, Guid id, out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero;
            rot = Quaternion.identity;
            BoatVisual visual;
            return _visuals.TryGetValue(boatIndex, out visual) && visual.VesselId == id &&
                Matches(boatIndex, id) && !_bridge.SimulatesBoat(boatIndex) &&
                CoopModBridge.SampleInterpolator(visual.Handle, out pos, out rot);
        }
    }
}
