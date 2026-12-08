using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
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
        public const float FarBoatIntervalSec = 0.5f;

        private readonly CoopSessionContext _authority;
        private readonly BoatSync _boats;
        private readonly List<ushort> _simulatedBoats = new List<ushort>();
        private readonly HashSet<ushort> _slavedBoats = new HashSet<ushort>();
        private readonly Dictionary<ushort, float> _pendingHandoverReleaseAt = new Dictionary<ushort, float>();
        private readonly Dictionary<ushort, Guid> _vesselIdsByBoat = new Dictionary<ushort, Guid>();
        private readonly HashSet<uint> _currentMembers = new HashSet<uint>();
        private float _checkpointTimer;
        private float _farBoatTimer;
        private bool _hadLeaderState;
        private bool _lastIsLeader;
        private uint _lastLeaderNetId;
        private uint _lastBubbleId;

        public Action<uint> OnMemberDeparted;
        public Action<bool> OnLeaderChanged;
        public Action<uint> OnLeaderNetIdChanged;
        public uint CurrentEnvelopeSenderNetId { get; private set; }
        public long CheckpointsSent { get; private set; }
        public long FarBoatsSent { get; private set; }
        public long EnvelopesAccepted { get; private set; }
        public long EnvelopesRejected { get; private set; }
        internal int OtherMemberCount
        {
            get
            {
                int count = 0;
                uint localId = _authority.LocalNetId;
                foreach (uint id in _currentMembers)
                    if (id != 0u && id != localId) count++;
                return count;
            }
        }

        public bool HasMember(uint netId) => netId != 0u && _currentMembers.Contains(netId);

        public BubbleClientController(CoopSessionContext authority, BoatSync boats)
        {
            _authority = authority ?? throw new ArgumentNullException(nameof(authority));
            _boats = boats;
        }

        public void RegisterBootstrapVessels(JoinBootstrapData bootstrap)
        {
            if (bootstrap == null || bootstrap.Vessels == null) return;
            for (int i = 0; i < bootstrap.Vessels.Count; i++)
            {
                VesselRecord vr = bootstrap.Vessels[i];
                if (vr != null && vr.VesselId != Guid.Empty)
                    _vesselIdsByBoat[vr.BoatIndex] = vr.VesselId;
            }
        }

        public void RegisterPrewarmVessels(VesselManifestDto[] vessels)
        {
            if (vessels == null) return;
            for (int i = 0; i < vessels.Length; i++)
            {
                VesselManifestDto v = vessels[i];
                if (v != null && v.VesselId != Guid.Empty)
                    _vesselIdsByBoat[v.BoatIndex] = v.VesselId;
            }
        }

        public bool OnBubbleAssign(BubbleAssignMsg msg, uint localNetId, bool isDedicatedClient)
        {
            if (msg == null) return false;

            if (!_authority.ApplyBubbleAssign(
                msg.BubbleId,
                msg.BubbleEpoch,
                msg.LeaderNetId,
                localNetId,
                msg.SimulatedBoatIndices,
                msg.SlavedBoatIndices,
                isDedicatedClient))
            {
                return false;
            }

            var prevSimulated = _simulatedBoats.Count > 0 ? new List<ushort>(_simulatedBoats) : null;
            _simulatedBoats.Clear();
            var nextSimulated = new HashSet<ushort>();
            if (msg.SimulatedBoatIndices != null)
            {
                for (int i = 0; i < msg.SimulatedBoatIndices.Length; i++)
                {
                    ushort boatIdx = msg.SimulatedBoatIndices[i];
                    _simulatedBoats.Add(boatIdx);
                    nextSimulated.Add(boatIdx);
                    if (msg.Reason != BubbleAssignReason.Spawn && _slavedBoats.Contains(boatIdx))
                    {
                        // Wait for VesselHandoverSnapshot + BoatLocalItems unpack before dropping slave hold.
                        if (!_pendingHandoverReleaseAt.ContainsKey(boatIdx))
                            _pendingHandoverReleaseAt[boatIdx] = SafeUnscaledTime();
                    }
                    else
                    {
                        _pendingHandoverReleaseAt.Remove(boatIdx);
                        _boats?.DisengageSlave(boatIdx);
                    }
                }
            }

            var nextSlaved = new HashSet<ushort>();
            if (msg.SlavedBoatIndices != null)
            {
                for (int i = 0; i < msg.SlavedBoatIndices.Length; i++)
                {
                    nextSlaved.Add(msg.SlavedBoatIndices[i]);
                    _pendingHandoverReleaseAt.Remove(msg.SlavedBoatIndices[i]);
                }
            }
            foreach (ushort prevSlave in _slavedBoats)
            {
                if (!nextSimulated.Contains(prevSlave) && !nextSlaved.Contains(prevSlave))
                {
                    _pendingHandoverReleaseAt.Remove(prevSlave);
                    _boats?.DisengageSlave(prevSlave);
                }
            }
            if (prevSimulated != null)
            {
                for (int i = 0; i < prevSimulated.Count; i++)
                {
                    ushort prevSim = prevSimulated[i];
                    if (!nextSimulated.Contains(prevSim) && !nextSlaved.Contains(prevSim))
                    {
                        _pendingHandoverReleaseAt.Remove(prevSim);
                        _boats?.DisengageSlave(prevSim);
                    }
                }
            }
            _slavedBoats.Clear();
            foreach (ushort s in nextSlaved) _slavedBoats.Add(s);

            var nextMembers = new HashSet<uint>();
            if (msg.MemberNetIds != null)
            {
                for (int i = 0; i < msg.MemberNetIds.Length; i++)
                {
                    if (msg.MemberNetIds[i] != 0u)
                        nextMembers.Add(msg.MemberNetIds[i]);
                }
            }
            if (_currentMembers.Count > 0 && OnMemberDeparted != null)
            {
                foreach (uint prevId in _currentMembers)
                {
                    if (prevId != localNetId && !nextMembers.Contains(prevId))
                        OnMemberDeparted(prevId);
                }
            }
            _currentMembers.Clear();
            foreach (uint memberId in nextMembers)
                _currentMembers.Add(memberId);

            bool isLeader = _authority.IsBubbleLeader;
            bool roleChanged = !_hadLeaderState || _lastIsLeader != isLeader;
            bool leaderTargetChanged = !_hadLeaderState || _lastLeaderNetId != msg.LeaderNetId || _lastBubbleId != msg.BubbleId;
            _hadLeaderState = true;
            _lastIsLeader = isLeader;
            _lastLeaderNetId = msg.LeaderNetId;
            _lastBubbleId = msg.BubbleId;
            if (roleChanged)
                OnLeaderChanged?.Invoke(isLeader);
            if (leaderTargetChanged)
                OnLeaderNetIdChanged?.Invoke(msg.LeaderNetId);

            Plugin.Logger?.LogInfo("[Bubble] Assign BubbleId=" + msg.BubbleId +
                " Epoch=" + msg.BubbleEpoch +
                " Leader=" + msg.LeaderNetId +
                " Reason=" + msg.Reason +
                " Sim=" + _simulatedBoats.Count +
                " Slave=" + (msg.SlavedBoatIndices != null ? msg.SlavedBoatIndices.Length : 0));
            return true;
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

        internal void RunWithEnvelopeSender(uint senderNetId, Action callback)
        {
            if (callback == null) return;
            uint prevSender = CurrentEnvelopeSenderNetId;
            CurrentEnvelopeSenderNetId = senderNetId;
            try { callback(); }
            finally { CurrentEnvelopeSenderNetId = prevSender; }
        }

        public void Tick(float dt, long serverTick, Action<INetMessage, DeliveryMethod> sendReliable)
        {
            if (_pendingHandoverReleaseAt.Count > 0)
            {
                float now = SafeUnscaledTime();
                List<ushort> releaseNow = null;
                foreach (var kv in _pendingHandoverReleaseAt)
                {
                    if (now - kv.Value >= 3.5f)
                        (releaseNow ?? (releaseNow = new List<ushort>())).Add(kv.Key);
                }
                if (releaseNow != null)
                {
                    for (int i = 0; i < releaseNow.Count; i++)
                    {
                        _pendingHandoverReleaseAt.Remove(releaseNow[i]);
                        _boats?.DisengageSlave(releaseNow[i]);
                    }
                }
            }

            if (sendReliable == null || !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader)
                return;

            _farBoatTimer += dt;
            if (_farBoatTimer >= FarBoatIntervalSec)
            {
                _farBoatTimer = 0f;
                SendFarBoatStatesNow(serverTick, sendReliable);
            }

            _checkpointTimer += dt;
            if (_checkpointTimer < CheckpointIntervalSec) return;
            _checkpointTimer = 0f;

            SendCheckpointNow(serverTick, sendReliable);
        }

        internal void NotifyHandoverPromoted(ushort boatIndex) => _pendingHandoverReleaseAt.Remove(boatIndex);

        /// <summary>Broadcasts 2 Hz far-boat silhouette poses and compact sail lengths across bubbles.</summary>
        public void SendFarBoatStatesNow(long serverTick, Action<INetMessage, DeliveryMethod> send)
        {
            if (send == null || !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader || !CoordSpace.Ready)
                return;

            for (int i = 0; i < _simulatedBoats.Count; i++)
            {
                ushort idx = _simulatedBoats[i];
                Transform boat = _boats != null ? _boats.GetBoatByIndex(idx) : BoatLocator.FindByIndex(idx);
                if (boat == null) continue;

                FarBoatStateMsg msg = CaptureFarBoatState(idx, boat, _boats, serverTick);
                send(msg, DeliveryMethod.Unreliable);
                FarBoatsSent++;
            }
        }

        internal static FarBoatStateMsg CaptureFarBoatState(ushort boatIndex, Transform boat, BoatSync boatSync, long serverTick)
        {
            Transform body = BoatSync.ResolveSaveableBody(boat);
            Vector3 realPos = CoordSpace.LocalToReal(body != null ? body.position : boat.position);
            Quaternion rot = body != null ? body.rotation : boat.rotation;
            Vector3 linVel = Vector3.zero;
            if (boatSync != null)
                boatSync.TryGetSimulatedBodyPose(boatIndex, out realPos, out rot, out linVel, out _);

            byte[] sailCompact = Array.Empty<byte>();
            RopeController[] ropes = boat.GetComponentsInChildren<RopeController>(true);
            if (ropes != null && ropes.Length > 0)
            {
                var compact = new List<byte>(Math.Min(ropes.Length, FarBoatStateMsg.MaxSailBytes));
                for (int i = 0; i < ropes.Length && compact.Count < FarBoatStateMsg.MaxSailBytes; i++)
                {
                    RopeController rc = ropes[i];
                    if (rc == null || rc is RopeControllerAnchor || rc is RopeControllerSteeringWheel) continue;
                    compact.Add((byte)Mathf.RoundToInt(Mathf.Clamp01(rc.currentLength) * 255f));
                }
                if (compact.Count > 0) sailCompact = compact.ToArray();
            }

            return new FarBoatStateMsg
            {
                BoatIndex = boatIndex,
                Generation = BoatGenerationBook.Session.Get(boatIndex),
                Tick = serverTick,
                RealPos = realPos,
                Rot = rot,
                RealVel = linVel,
                SailUnrollCompact = sailCompact,
            };
        }

        private static float SafeUnscaledTime()
        {
            try { return Time.unscaledTime; }
            catch { return 0f; }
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

                _vesselIdsByBoat.TryGetValue(idx, out Guid vesselId);
                VesselCheckpointDto dto = CaptureVesselCheckpoint(idx, boat, _boats, vesselId);
                vessels.Add(dto);
                CaptureSettledItems(boat, vesselId, settledItems);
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

        internal static VesselCheckpointDto CaptureVesselCheckpoint(ushort boatIndex, Transform boat, BoatSync boatSync, Guid vesselId = default)
        {
            Transform body = BoatSync.ResolveSaveableBody(boat);
            Vector3 realPos = CoordSpace.LocalToReal(body != null ? body.position : boat.position);
            Quaternion rot = body != null ? body.rotation : boat.rotation;
            Vector3 linVel = Vector3.zero;
            Vector3 angVel = Vector3.zero;
            if (boatSync != null)
                boatSync.TryGetSimulatedBodyPose(boatIndex, out realPos, out rot, out linVel, out angVel);

            CaptureBoatSubsystems(
                boat,
                out float[] ropes,
                out float rudderInput,
                out bool wheelLocked,
                out AnchorSnapshotDto anchor,
                out BoatDamageDto damage);

            return new VesselCheckpointDto
            {
                VesselId = vesselId,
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
            AnchorSnapshotDto anchor,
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

            if (anchor != null)
            {
                RopeControllerAnchor anchorRope = boat.GetComponentInChildren<RopeControllerAnchor>(true);
                if (anchorRope != null)
                {
                    anchorRope.currentLength = anchor.CurrentLength;
                    anchorRope.changed = true;
                }
                Anchor anc = anchorRope != null && anchorRope.joint != null
                    ? anchorRope.joint.GetComponent<Anchor>()
                    : boat.GetComponentInChildren<Anchor>(true);
                if (anc != null)
                {
                    Rigidbody ancRb = anc.GetComponent<Rigidbody>();
                    if (ancRb != null) ancRb.isKinematic = anchor.Set;
                }
            }

            BoatDamage dmg = boat.GetComponentInParent<BoatDamage>() ?? boat.GetComponentInChildren<BoatDamage>(true);
            if (dmg != null && damage != null)
            {
                dmg.hullDamage = damage.HullDamage;
                dmg.waterLevel = damage.WaterLevel;
                dmg.oakum = damage.Oakum;
            }
        }

        private static void CaptureSettledItems(Transform boat, Guid vesselId, List<SettledItemPoseDto> dest)
        {
            SaveablePrefab[] prefabs = boat.GetComponentsInChildren<SaveablePrefab>(true);
            if (prefabs == null) return;
            for (int i = 0; i < prefabs.Length; i++)
            {
                SaveablePrefab sp = prefabs[i];
                if (sp == null) continue;
                ShipItem item = sp.GetComponent<ShipItem>();
                if (!ItemSync.IsSharedSaveableItem(item, sp)) continue;
                SavePrefabData data = sp.PrepareSaveData();
                if (data == null || data.instanceId <= 0) continue;

                dest.Add(new SettledItemPoseDto
                {
                    ItemId = (uint)data.instanceId,
                    VesselId = vesselId,
                    LocalPos = data.position,
                    LocalRot = data.rotation,
                    Nailed = data.isNailed,
                    ItemRevision = ItemSync.Instance != null ? ItemSync.Instance.GetTrackedRevision(data.instanceId) : 1u,
                    Health = data.itemHealth,
                    Amount = data.itemAmount,
                });
            }
        }

        public void Clear()
        {
            _simulatedBoats.Clear();
            _slavedBoats.Clear();
            _pendingHandoverReleaseAt.Clear();
            _vesselIdsByBoat.Clear();
            _currentMembers.Clear();
            _checkpointTimer = 0f;
            _farBoatTimer = 0f;
            _hadLeaderState = false;
            _lastIsLeader = false;
            _lastLeaderNetId = 0u;
            _lastBubbleId = 0u;
            CurrentEnvelopeSenderNetId = 0u;
        }
    }
}
