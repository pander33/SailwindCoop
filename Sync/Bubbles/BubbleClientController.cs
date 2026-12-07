using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Coordinates client-side bubble membership (BubbleAssign), stamped leader request
    /// unwrapping (RelayStampedEnvelope), and 1.5s durable checkpoints (BubbleCheckpoint).
    /// </summary>
    public sealed class BubbleClientController
    {
        public const float CheckpointIntervalSec = 1.5f;

        private readonly CoopSessionContext _authority;
        private readonly BoatSync _boats;
        private readonly List<ushort> _simulatedBoats = new List<ushort>();
        private float _checkpointTimer;

        public uint CurrentEnvelopeSenderNetId { get; private set; }
        public long CheckpointsSent { get; private set; }
        public long EnvelopesAccepted { get; private set; }
        public long EnvelopesRejected { get; private set; }

        public BubbleClientController(CoopSessionContext authority, BoatSync boats)
        {
            _authority = authority ?? throw new ArgumentNullException(nameof(authority));
            _boats = boats;
        }

        public void OnBubbleAssign(BubbleAssignMsg msg, uint localNetId, bool isDedicatedClient)
        {
            if (msg == null) return;

            _authority.ApplyBubbleAssign(
                msg.BubbleId,
                msg.BubbleEpoch,
                msg.LeaderNetId,
                localNetId,
                msg.SimulatedBoatIndices,
                msg.SlavedBoatIndices,
                isDedicatedClient);

            _simulatedBoats.Clear();
            if (msg.SimulatedBoatIndices != null)
            {
                for (int i = 0; i < msg.SimulatedBoatIndices.Length; i++)
                {
                    ushort boatIdx = msg.SimulatedBoatIndices[i];
                    _simulatedBoats.Add(boatIdx);
                    _boats?.DisengageSlave(boatIdx);
                }
            }

            Plugin.Logger?.LogInfo("[Bubble] Assign BubbleId=" + msg.BubbleId +
                " Epoch=" + msg.BubbleEpoch +
                " Leader=" + msg.LeaderNetId +
                " Reason=" + msg.Reason +
                " Sim=" + _simulatedBoats.Count +
                " Slave=" + (msg.SlavedBoatIndices != null ? msg.SlavedBoatIndices.Length : 0));
        }

        public bool TryDispatchEnvelope(
            RelayStampedEnvelopeMsg env,
            Action<MsgType, INetMessage, uint> onInnerMessage)
        {
            if (env == null || onInnerMessage == null)
            {
                EnvelopesRejected++;
                return false;
            }
            if (!_authority.HasBubbleAssignment ||
                !_authority.IsBubbleLeader ||
                env.BubbleId != _authority.ActiveBubbleId ||
                env.BubbleEpoch != _authority.ActiveBubbleEpoch)
            {
                EnvelopesRejected++;
                return false;
            }

            byte[] payload = env.InnerPayload ?? Array.Empty<byte>();
            var reader = new NetDataReader(payload, 0, payload.Length);
            INetMessage inner = Protocol.ReadBody(env.InnerMsgType, reader);
            if (inner == null)
            {
                EnvelopesRejected++;
                return false;
            }

            EnvelopesAccepted++;
            uint prevSender = CurrentEnvelopeSenderNetId;
            CurrentEnvelopeSenderNetId = env.TrueSenderNetId;
            try
            {
                onInnerMessage(env.InnerMsgType, inner, env.TrueSenderNetId);
                return true;
            }
            finally
            {
                CurrentEnvelopeSenderNetId = prevSender;
            }
        }

        public void Tick(float dt, long serverTick, Action<INetMessage, DeliveryMethod> sendReliable)
        {
            if (sendReliable == null || !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader)
                return;

            _checkpointTimer += dt;
            if (_checkpointTimer < CheckpointIntervalSec) return;
            _checkpointTimer = 0f;

            SendCheckpointNow(serverTick, sendReliable);
        }

        public void SendCheckpointNow(long serverTick, Action<INetMessage, DeliveryMethod> sendReliable)
        {
            if (sendReliable == null || !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader || !CoordSpace.Ready)
                return;

            var vessels = new List<VesselCheckpointDto>(_simulatedBoats.Count);
            var settledItems = new List<SettledItemPoseDto>();

            for (int i = 0; i < _simulatedBoats.Count; i++)
            {
                ushort idx = _simulatedBoats[i];
                Transform boat = _boats != null ? _boats.GetBoatByIndex(idx) : BoatLocator.FindByIndex(idx);
                if (boat == null) continue;

                VesselCheckpointDto dto = CaptureVesselCheckpoint(idx, boat, _boats);
                vessels.Add(dto);
                CaptureSettledItems(boat, settledItems);
            }

            if (vessels.Count == 0 && settledItems.Count == 0) return;

            var cp = new BubbleCheckpointMsg
            {
                BubbleId = _authority.ActiveBubbleId,
                BubbleEpoch = _authority.ActiveBubbleEpoch,
                Tick = serverTick,
                Vessels = vessels.ToArray(),
                SettledItems = settledItems.Count > 0 ? settledItems.ToArray() : Array.Empty<SettledItemPoseDto>(),
            };
            sendReliable(cp, DeliveryMethod.ReliableOrdered);
            CheckpointsSent++;
        }

        internal static VesselCheckpointDto CaptureVesselCheckpoint(ushort boatIndex, Transform boat, BoatSync boatSync)
        {
            Vector3 realPos = CoordSpace.LocalToReal(boat.position);
            Quaternion rot = boat.rotation;
            Vector3 linVel = Vector3.zero;
            Vector3 angVel = Vector3.zero;
            if (boatSync != null)
                boatSync.TryGetSimulatedPose(boatIndex, out realPos, out rot, out linVel, out angVel);

            CaptureBoatSubsystems(
                boat,
                out float[] ropes,
                out float rudderInput,
                out bool wheelLocked,
                out AnchorSnapshotDto anchor,
                out BoatDamageDto damage);

            return new VesselCheckpointDto
            {
                VesselId = Guid.Empty,
                BoatIndex = boatIndex,
                Generation = BoatGenerationBook.Session.Get(boatIndex),
                RealPos = realPos,
                Rot = rot,
                LinearVel = linVel,
                AngularVel = angVel,
                RopeLengths = ropes,
                RudderInput = rudderInput,
                WheelLocked = wheelLocked,
                Anchor = anchor,
                Moorings = Array.Empty<MooringLinkDto>(),
                Damage = damage,
            };
        }

        internal static void CaptureBoatSubsystems(
            Transform boat,
            out float[] ropeLengths,
            out float rudderInput,
            out bool wheelLocked,
            out AnchorSnapshotDto anchor,
            out BoatDamageDto damage)
        {
            RopeController[] ropes = boat.GetComponentsInChildren<RopeController>(true);
            ropeLengths = ropes != null && ropes.Length > 0 ? new float[ropes.Length] : Array.Empty<float>();
            if (ropes != null)
            {
                for (int i = 0; i < ropes.Length; i++)
                    ropeLengths[i] = ropes[i] != null ? ropes[i].currentLength : 0f;
            }

            GPButtonSteeringWheel wheel = boat.GetComponentInChildren<GPButtonSteeringWheel>(true);
            rudderInput = wheel != null ? wheel.currentInput : 0f;
            wheelLocked = wheel != null && ControlsSync.Locked(wheel);

            RopeControllerAnchor anchorRope = boat.GetComponentInChildren<RopeControllerAnchor>(true);
            Anchor anc = anchorRope != null && anchorRope.joint != null
                ? anchorRope.joint.GetComponent<Anchor>()
                : boat.GetComponentInChildren<Anchor>(true);
            anchor = new AnchorSnapshotDto
            {
                Set = anc != null && anc.IsSet(),
                Held = false,
                CurrentLength = anchorRope != null ? anchorRope.currentLength : 0f,
            };

            BoatDamage dmg = boat.GetComponentInParent<BoatDamage>() ?? boat.GetComponentInChildren<BoatDamage>(true);
            damage = new BoatDamageDto
            {
                HullDamage = dmg != null ? dmg.hullDamage : 0f,
                WaterLevel = dmg != null ? dmg.waterLevel : 0f,
                Oakum = dmg != null ? dmg.oakum : 1f,
            };
        }

        internal static void ApplyBoatSubsystems(
            Transform boat,
            float[] ropeLengths,
            float rudderInput,
            bool wheelLocked,
            BoatDamageDto damage)
        {
            if (boat == null) return;
            if (ropeLengths != null && ropeLengths.Length > 0)
            {
                RopeController[] ropes = boat.GetComponentsInChildren<RopeController>(true);
                int count = ropes != null ? Math.Min(ropes.Length, ropeLengths.Length) : 0;
                for (int i = 0; i < count; i++)
                {
                    if (ropes[i] != null)
                    {
                        ropes[i].currentLength = ropeLengths[i];
                        ropes[i].changed = true;
                    }
                }
            }

            GPButtonSteeringWheel wheel = boat.GetComponentInChildren<GPButtonSteeringWheel>(true);
            if (wheel != null)
                ControlsSync.ApplyWheelDirect(wheel, rudderInput, wheelLocked);

            BoatDamage dmg = boat.GetComponentInParent<BoatDamage>() ?? boat.GetComponentInChildren<BoatDamage>(true);
            if (dmg != null && damage != null)
            {
                dmg.hullDamage = damage.HullDamage;
                dmg.waterLevel = damage.WaterLevel;
                dmg.oakum = damage.Oakum;
            }
        }

        private static void CaptureSettledItems(Transform boat, List<SettledItemPoseDto> dest)
        {
            SaveablePrefab[] prefabs = boat.GetComponentsInChildren<SaveablePrefab>(true);
            if (prefabs == null) return;
            for (int i = 0; i < prefabs.Length; i++)
            {
                SaveablePrefab sp = prefabs[i];
                if (sp == null) continue;
                SavePrefabData data = sp.PrepareSaveData();
                if (data == null || data.instanceId <= 0) continue;

                dest.Add(new SettledItemPoseDto
                {
                    ItemId = (uint)data.instanceId,
                    VesselId = Guid.Empty,
                    LocalPos = data.position,
                    LocalRot = data.rotation,
                    Nailed = data.isNailed,
                    ItemRevision = 1u,
                    Health = data.itemHealth,
                    Amount = data.itemAmount,
                });
            }
        }

        public void Clear()
        {
            _simulatedBoats.Clear();
            _checkpointTimer = 0f;
            CurrentEnvelopeSenderNetId = 0u;
        }
    }
}
