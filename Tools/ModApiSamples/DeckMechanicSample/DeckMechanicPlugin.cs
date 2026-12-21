using System;
using System.Collections.Generic;
using BepInEx;
using SailwindCoop.ModBridge;
using UnityEngine;

namespace DeckMechanicSample
{
    /// <summary>
    /// Zero-dependency Tier 1 sample (CoopModBridge.cs, C# 5.0, ABI v4) demonstrating:
    /// - Deterministic ConfigFingerprint;
    /// - Bubble authority gating (SimulatesBoat, BubbleAuthorityChanged, VesselSimulationAcquired);
    /// - Persistent ScopeVessel state replication;
    /// - Correlated RPC to the bubble leader (SendRpcToBubbleLeader / RegisterRpcHandler);
    /// - Boat-local snapshot interpolation via CreateInterpolator + TryGetNetworkTimeMs.
    /// </summary>
    [BepInPlugin(ModGuid, "Deck Mechanic Sample", "1.0.0")]
    [BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class DeckMechanicPlugin : BaseUnityPlugin
    {
        public const string ModGuid = "examples.sailwind.deckmechanic";
        private const ushort StateKeyDeckCounter = 1;
        private const ushort RpcToggleWinch = 100;

        private CoopModBridge _bridge;
        private readonly Dictionary<ushort, int> _vesselCounters = new Dictionary<ushort, int>();
        private uint _interpolatorId;

        private void Awake()
        {
            uint cfgFp = CoopModBridge.ComputeConfigFingerprint("mode=standard", "maxRate=10");
            CoopModBridge.SessionCapabilities caps;
            if (!CoopModBridge.TryCreate(
                ModGuid,
                "Deck Mechanic Sample",
                "1.0.0",
                out _bridge,
                out caps,
                schemaVersion: 1,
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
            _bridge.StateChanged += OnStateChanged;
            _bridge.RegisterRpcHandler(RpcToggleWinch, HandleToggleWinchRpc);
        }

        private void OnDestroy()
        {
            if (_interpolatorId != 0u)
            {
                CoopModBridge.DisposeInterpolator(_interpolatorId);
                _interpolatorId = 0u;
            }
            if (_bridge != null)
            {
                _bridge.SessionStarted -= OnSessionStarted;
                _bridge.SessionEnded -= OnSessionEnded;
                _bridge.BubbleAuthorityChanged -= OnBubbleAuthorityChanged;
                _bridge.VesselSimulationAcquired -= OnVesselAcquired;
                _bridge.StateChanged -= OnStateChanged;
            }
        }

        private void OnSessionStarted(byte topology, uint localNetId, Guid localPlayerId, bool isBubbleLeader, bool isWorldAuthority)
        {
            _interpolatorId = CoopModBridge.CreateInterpolator(1 /* BoatLocal */, 0.10f);
            Logger.LogInfo("Session started (topo=" + topology + ", leader=" + isBubbleLeader + ").");
        }

        private void OnSessionEnded(string reason)
        {
            _vesselCounters.Clear();
            if (_interpolatorId != 0u)
            {
                CoopModBridge.DisposeInterpolator(_interpolatorId);
                _interpolatorId = 0u;
            }
        }

        private void OnBubbleAuthorityChanged(uint bubbleId, uint bubbleEpoch, uint leaderNetId, bool isLeader, bool wasLeader, string reason)
        {
            if (isLeader != wasLeader)
                Logger.LogInfo("Bubble authority changed: bubble=" + bubbleId + " leader=" + isLeader + " (" + reason + ")");
        }

        private void OnVesselAcquired(ushort boatIndex, Guid vesselId, byte reason, double elapsedGameHours, double elapsedRealSec)
        {
            byte[] raw;
            uint rev;
            int current = 0;
            if (_bridge.TryGetState(CoopModBridge.ScopeVessel, StateKeyDeckCounter, out raw, out rev, boatIndex: boatIndex) &&
                raw != null && raw.Length >= 4)
            {
                current = BitConverter.ToInt32(raw, 0);
            }
            if (elapsedGameHours > 0.0 && _bridge.SimulatesBoat(boatIndex))
            {
                current += (int)Math.Floor(elapsedGameHours);
                _bridge.SetState(CoopModBridge.ScopeVessel, StateKeyDeckCounter, BitConverter.GetBytes(current), boatIndex: boatIndex);
            }
            _vesselCounters[boatIndex] = current;
        }

        private void OnStateChanged(
            byte scope,
            ushort keyId,
            ushort boatIndex,
            Guid vesselId,
            uint itemId,
            Guid playerId,
            string sceneKey,
            uint revision,
            bool deleted,
            bool fromServerPlugin,
            bool isBaseline,
            byte[] value)
        {
            if (scope == CoopModBridge.ScopeVessel && keyId == StateKeyDeckCounter)
            {
                if (deleted || value == null || value.Length < 4)
                    _vesselCounters.Remove(boatIndex);
                else
                    _vesselCounters[boatIndex] = BitConverter.ToInt32(value, 0);
            }
        }

        private byte[] HandleToggleWinchRpc(uint senderNetId, ushort messageId, byte[] request)
        {
            if (request == null || request.Length < 2) return new byte[] { 0 };
            ushort boatIndex = BitConverter.ToUInt16(request, 0);
            if (!_bridge.SimulatesBoat(boatIndex)) return new byte[] { 0 };

            int next = (_vesselCounters.ContainsKey(boatIndex) ? _vesselCounters[boatIndex] : 0) + 1;
            _vesselCounters[boatIndex] = next;
            _bridge.SetState(CoopModBridge.ScopeVessel, StateKeyDeckCounter, BitConverter.GetBytes(next), boatIndex: boatIndex);
            return BitConverter.GetBytes(next);
        }

        public void RequestDeckIncrement(ushort boatIndex)
        {
            CoopModBridge.SessionCapabilities caps = _bridge.GetSessionCapabilities();
            if (!caps.IsReady && !caps.CanRunSolo)
            {
                _bridge.ShowToast("Deck mechanic unavailable: " + caps.Reason);
                return;
            }
            if (caps.CanRunSolo)
            {
                HandleToggleWinchRpc(0u, RpcToggleWinch, BitConverter.GetBytes(boatIndex));
                return;
            }
            _bridge.SendRpcToBubbleLeader(RpcToggleWinch, BitConverter.GetBytes(boatIndex), delegate(byte[] resp)
            {
                if (resp != null && resp.Length >= 4)
                    Logger.LogInfo("Leader confirmed deck counter = " + BitConverter.ToInt32(resp, 0));
            }, 4000L);
        }

        public void SampleVisualPose(ushort boatIndex, Vector3 latestLocalPos, Quaternion latestLocalRot)
        {
            long tickMs;
            if (_interpolatorId != 0u && CoopModBridge.TryGetNetworkTimeMs(out tickMs))
            {
                CoopModBridge.BindInterpolatorBoat(_interpolatorId, boatIndex);
                CoopModBridge.PushInterpolatorSnapshot(_interpolatorId, tickMs, latestLocalPos, latestLocalRot);
                Vector3 pos;
                Quaternion rot;
                CoopModBridge.SampleInterpolator(_interpolatorId, out pos, out rot);
            }
        }
    }
}
