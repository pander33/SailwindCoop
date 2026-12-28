using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Renders distant HorizonGhost vessels (2400..7500 m ring) from FarBoatState packets
    /// without simulating local PhysX or spawning deck items.
    /// </summary>
    public sealed class FarBoatRenderer
    {
        private const float StaleTimeoutSec = 8f;

        private sealed class FarEntry
        {
            public ushort BoatIndex;
            public Vector3 RealPos;
            public Quaternion Rot;
            public Vector3 RealVel;
            public uint Generation;
            public long LastTick;
            public float RecvUnscaledTime;
            public Transform TargetTransform;
            public Transform Hull;
            public Rigidbody Rb;
            public bool TookPhysics;
            public bool Snapped;
            public bool FrozenExtrapolation;
            public float SimWaveY;
            public float LogicalY;
            public float VisualYOffset;
            public byte[] SailCompact;
            public RopeController[] Ropes;
            public Transform RopesHull;
        }

        private readonly IAuthorityContext _authority;
        private readonly VesselLifecycleCoordinator _lifecycle;
        private readonly HorizonVisualProxy _visual;
        private readonly Dictionary<ushort, FarEntry> _entries = new Dictionary<ushort, FarEntry>();
        private readonly Dictionary<ushort, float> _nextCloneInstantiateRetry = new Dictionary<ushort, float>();
        private readonly List<ushort> _stale = new List<ushort>();
        private bool _releasingForScopedNear;

        public FarBoatRenderer(IAuthorityContext authority, VesselLifecycleCoordinator lifecycle = null)
        {
            _authority = authority;
            _lifecycle = lifecycle;
            if (Plugin.Cfg != null && Plugin.Cfg.RenderOnlyHorizon.Value) _visual = new HorizonVisualProxy(authority);
        }

        public int ActiveCount => _visual != null ? _visual.Count : _entries.Count;

        internal void OnAssignment() => _visual?.OnAssignment();

        internal void OnHorizonVisual(FarBoatVisualMsg msg) => _visual?.ReceiveLamps(msg);

        public bool DrivesBody(Transform body)
        {
            if (_entries.Count == 0 || ReferenceEquals(body, null)) return false;
            return DrivesLiveBody(body);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool DrivesLiveBody(Transform body)
        {
            if (body == null) return false;
            foreach (var entry in _entries.Values)
            {
                if (entry.TargetTransform == body || (entry.Rb != null && entry.Rb.transform == body))
                    return true;
            }
            return false;
        }

        public bool DrivesHull(Transform hull)
        {
            if (_visual != null || _entries.Count == 0 || ReferenceEquals(hull, null)) return false;
            return DrivesLiveHull(hull);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool DrivesLiveHull(Transform hull)
        {
            if (hull == null) return false;
            foreach (var entry in _entries.Values)
            {
                if (entry.Hull == hull || (entry.TargetTransform != null && hull.IsChildOf(entry.TargetTransform)))
                    return true;
            }
            return false;
        }

        public void OnFarBoatState(FarBoatStateMsg msg)
        {
            if (_visual != null) { _visual.Receive(msg); return; }
            if (msg == null) return;
            if (_authority != null && (_authority.SimulatesBoat(msg.BoatIndex) || _authority.DrivesRemoteBoat(msg.BoatIndex)))
            {
                Remove(msg.BoatIndex);
                return;
            }

            if (msg.Generation != 0u &&
                BoatGenerationBook.Session.Compare(msg.BoatIndex, msg.Generation) == GenerationOrder.Past)
                return;
            if (!_entries.TryGetValue(msg.BoatIndex, out FarEntry entry))
            {
                entry = new FarEntry { BoatIndex = msg.BoatIndex };
                _entries[msg.BoatIndex] = entry;
            }
            if (entry.Generation == msg.Generation && msg.Tick > 0 && msg.Tick < entry.LastTick)
                return;
            if (entry.Generation != msg.Generation)
            {
                // A far stream can advance before the local generation book sees a refit.
                if (entry.Generation != 0 && !HorizonVisualPolicy.IsNewer(msg.Generation, msg.Tick, entry.Generation, entry.LastTick))
                    return;
                entry.Ropes = null;
                entry.SailCompact = null;
                entry.Generation = msg.Generation;
            }
            entry.LastTick = msg.Tick;
            entry.RealPos = msg.RealPos;
            entry.Rot = msg.Rot;
            entry.RealVel = msg.RealVel * (Runtime.CoopBehaviour.Instance?.Env?.SeaSleepRate ?? 1f);
            entry.SimWaveY = BoatStateMsg.DecodeSimWaveY(msg.SimWaveYmm);
            entry.RecvUnscaledTime = Time.unscaledTime;
            entry.FrozenExtrapolation = false;
            if (msg.SailUnrollCompact != null && msg.SailUnrollCompact.Length > 0)
            {
                entry.SailCompact = msg.SailUnrollCompact;
            }
            _lifecycle?.NotifyFarStreamActive(msg.BoatIndex);
        }

        public void Tick(float dt)
        {
            if (_visual != null) { _visual.Tick(dt); return; }
            if (_entries.Count == 0 || !CoordSpace.Ready) return;
            float now = Time.unscaledTime;
            _stale.Clear();

            foreach (var kv in _entries)
            {
                FarEntry entry = kv.Value;
                if (_authority != null && (_authority.SimulatesBoat(entry.BoatIndex) || _authority.DrivesRemoteBoat(entry.BoatIndex)))
                {
                    _stale.Add(kv.Key);
                    continue;
                }

                if (now - entry.RecvUnscaledTime > StaleTimeoutSec)
                {
                    // A missing horizon stream does not transfer simulation authority.
                    // Keep the original physics settings until reassignment or teardown.
                    if (!HoldStaleGhost(entry)) _stale.Add(kv.Key);
                    continue;
                }

                Transform boat = BoatLocator.FindByIndex(entry.BoatIndex, out bool unowned);
                if (unowned)
                {
                    // A late datagram must not take over a hull returned to the shop.
                    _stale.Add(kv.Key);
                    continue;
                }
                if (boat == null &&
                    entry.BoatIndex >= Net.BoatSlots.LegacyStart &&
                    GameState.playing &&
                    !GameState.currentlyLoading)
                {
                    if (!_nextCloneInstantiateRetry.TryGetValue(entry.BoatIndex, out float retryAt) || now >= retryAt)
                    {
                        _nextCloneInstantiateRetry[entry.BoatIndex] = now + 2f;
                        var coop = Runtime.CoopBehaviour.Instance;
                        var ded = coop != null ? coop.Dedicated : null;
                        var bubbles = ded != null ? ded.Bubbles : null;
                        if (bubbles != null &&
                            bubbles.TryGetKnownVesselState(entry.BoatIndex, out VesselManifestDto manifest) &&
                            manifest != null &&
                            DynamicBoatCloneManager.EnsureVesselFromManifest(manifest))
                        {
                            boat = BoatLocator.FindByIndex(entry.BoatIndex);
                        }
                    }
                }
                if (boat == null) continue;

                Rigidbody rb = FindBody(boat);
                Transform target = rb != null ? rb.transform : boat;
                if ((entry.TookPhysics && entry.Rb != rb) || (entry.Snapped && entry.TargetTransform != target))
                    ReleaseToIdle(entry);
                if (!entry.TookPhysics && rb != null)
                {
                    entry.Rb = rb;
                    VesselBodyHoldTable.Instance.AcquireOrTransfer(rb, boat, entry.BoatIndex, BodyHoldOwner.HorizonRemote);
                    entry.TookPhysics = true;
                }
                else if (entry.TookPhysics && rb != null)
                {
                    VesselBodyHoldTable.Instance.AcquireOrTransfer(rb, boat, entry.BoatIndex, BodyHoldOwner.HorizonRemote);
                }

                float age = entry.FrozenExtrapolation ? 0f : Mathf.Clamp(now - entry.RecvUnscaledTime, 0f, 1.5f);
                Vector3 localPos = CoordSpace.RealToLocal(entry.RealPos + (entry.FrozenExtrapolation ? Vector3.zero : entry.RealVel * age));
                entry.TargetTransform = target;
                entry.Hull = boat;
                bool firstPlace = !entry.Snapped;
                if (firstPlace || dt > 0f)
                {
                    // Interpolate the unshifted pose. The rendered Y never feeds the next sample.
                    Vector3 previous = target.position;
                    previous.y = entry.LogicalY;
                    float blend = firstPlace ? 1f : 1f - Mathf.Exp(-6f * dt);
                    Vector3 logical = firstPlace ? localPos : Vector3.Lerp(previous, localPos, blend);
                    entry.LogicalY = logical.y;
                    float offset = OceanSurfaceEvaluator.ComputeVisualYOffset(logical, entry.SimWaveY, isLocalBoat: false);
                    entry.VisualYOffset = firstPlace ? offset :
                        Mathf.Lerp(entry.VisualYOffset, offset, 1f - Mathf.Exp(-8f * dt));
                    logical.y += entry.VisualYOffset;
                    target.SetPositionAndRotation(logical, firstPlace ? entry.Rot : Quaternion.Slerp(target.rotation, entry.Rot, blend));
                    entry.Snapped = true;
                }
                ApplyCompactSails(entry, boat, dt, firstPlace);
                BoatSync.SnapDetachedAnchorIfStretched(boat, target);
            }

            for (int i = 0; i < _stale.Count; i++)
                Remove(_stale[i]);
            _stale.Clear();
        }

        private bool HoldStaleGhost(FarEntry entry)
        {
            if (!entry.TookPhysics || entry.Rb == null) return false;
            RestoreLogicalY(entry);
            VesselBodyHoldTable.Instance.TransferIfOwnedBy(entry.Rb, BodyHoldOwner.HorizonRemote, entry.BoatIndex, BodyHoldOwner.HorizonIdle);
            entry.FrozenExtrapolation = true;
            entry.Snapped = false;
            _lifecycle?.NotifyFarStreamIdle(entry.BoatIndex);
            return true;
        }

        internal void ReleasePhysicsForScopedNear(ushort boatIndex)
        {
            // Keep the underlying Rigidbody pinned in HorizonIdle rather than dropping back
            // to vanilla dynamic physics before the near owner claims it.
            if (_visual != null) return;
            _releasingForScopedNear = true;
            try { Remove(boatIndex); }
            finally { _releasingForScopedNear = false; }
        }

        public void Remove(ushort boatIndex)
        {
            if (_visual != null) { _visual.Remove(boatIndex); return; }
            _nextCloneInstantiateRetry.Remove(boatIndex);
            if (_entries.TryGetValue(boatIndex, out FarEntry existing))
            {
                bool handedToNear = _releasingForScopedNear || (_authority != null &&
                    (_authority.SimulatesBoat(boatIndex) || _authority.DrivesRemoteBoat(boatIndex)));
                RestorePhysics(existing, keepKinematicHold: handedToNear);
                _entries.Remove(boatIndex);
                if (!handedToNear) _lifecycle?.NotifyFarStreamIdle(boatIndex);
            }
        }

        public void Clear()
        {
            if (_visual != null) { _visual.Clear(); return; }
            foreach (var entry in _entries.Values)
                RestorePhysics(entry, keepKinematicHold: false);
            _entries.Clear();
            _nextCloneInstantiateRetry.Clear();
            _stale.Clear();
        }

        private static void ReleaseToIdle(FarEntry entry) => RestorePhysics(entry, keepKinematicHold: true);

        private static void RestoreLogicalY(FarEntry entry)
        {
            if (entry.VisualYOffset == 0f) return;
            if (entry.TargetTransform != null)
            {
                var pos = entry.TargetTransform.position;
                pos.y = entry.LogicalY;
                entry.TargetTransform.position = pos;
            }
            entry.VisualYOffset = 0f;
        }

        private static void RestorePhysics(FarEntry entry, bool keepKinematicHold = false)
        {
            if (entry == null) return;
            RestoreLogicalY(entry);
            entry.TookPhysics = false;
            entry.Snapped = false;
            entry.Ropes = null;
            entry.RopesHull = null;
            if (entry.Rb != null)
            {
                BoatSync.SnapDetachedAnchorIfStretched(entry.Hull, entry.TargetTransform);
                if (keepKinematicHold)
                {
                    VesselBodyHoldTable.Instance.TransferIfOwnedBy(entry.Rb, BodyHoldOwner.HorizonRemote, entry.BoatIndex, BodyHoldOwner.HorizonIdle);
                }
                else if (VesselBodyHoldTable.Instance.IsHeldBy(entry.Rb, BodyHoldOwner.HorizonRemote) ||
                         VesselBodyHoldTable.Instance.IsHeldBy(entry.Rb, BodyHoldOwner.HorizonIdle))
                {
                    VesselBodyHoldTable.Instance.ReleaseToNative(entry.Rb);
                }
            }
            entry.Rb = null;
            entry.TargetTransform = null;
            entry.Hull = null;
        }

        private static void ApplyCompactSails(FarEntry entry, Transform boat, float dt, bool immediate)
        {
            byte[] compact = entry.SailCompact;
            if (compact == null || compact.Length == 0) return;
            if (entry.Generation != 0u && entry.Generation != BoatGenerationBook.Session.Get(entry.BoatIndex))
                return;
            if (entry.Ropes == null || entry.RopesHull != boat)
            {
                entry.Ropes = BoatLocator.RigComponents<RopeController>(boat);
                entry.RopesHull = boat;
            }
            RopeController[] ropes = entry.Ropes;
            if (ropes == null || ropes.Length == 0) return;
            float sailBlend = dt > 0f ? 1f - Mathf.Exp(-8f * dt) : 0f;
            int idx = 0;
            for (int i = 0; i < ropes.Length && idx < compact.Length; i++)
            {
                RopeController rc = ropes[i];
                if (rc == null || rc is RopeControllerAnchor || rc is RopeControllerSteeringWheel) continue;
                float targetLen = compact[idx++] / 255f;
                float diff = Mathf.Abs(rc.currentLength - targetLen);
                if (immediate || diff <= 0.002f)
                {
                    ControlsSync.ApplyReplicatedRopeLength(rc, targetLen);
                }
                else if (sailBlend > 0f)
                {
                    ControlsSync.ApplyReplicatedRopeLength(rc, Mathf.Lerp(rc.currentLength, targetLen, sailBlend));
                }
            }
            // Mast.Start can install the remaining ropes after the hull receives its first sample.
            if (idx < compact.Length)
                entry.Ropes = null;
        }

        private static Rigidbody FindBody(Transform hull)
        {
            for (Transform t = hull; t != null; t = t.parent)
            {
                Rigidbody rb = t.GetComponent<Rigidbody>();
                if (rb != null) return rb;
            }
            return null;
        }
    }
}
