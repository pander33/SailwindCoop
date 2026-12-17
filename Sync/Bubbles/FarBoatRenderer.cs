using System.Collections.Generic;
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
            public bool PrevKinematic;
            public RigidbodyInterpolation PrevInterp;
            public Behaviour PhysSwitcher;
            public bool PrevSwitcherEnabled;
            public bool Snapped;
            public byte[] SailCompact;
            public RopeController[] Ropes;
            public Transform RopesHull;
        }

        private static System.Type _physSwitcherType;
        private readonly IAuthorityContext _authority;
        private readonly HorizonVisualProxy _visual;
        private readonly Dictionary<ushort, FarEntry> _entries = new Dictionary<ushort, FarEntry>();
        private readonly Dictionary<ushort, float> _nextCloneInstantiateRetry = new Dictionary<ushort, float>();
        private readonly List<ushort> _stale = new List<ushort>();

        public FarBoatRenderer(IAuthorityContext authority)
        {
            _authority = authority;
            if (Plugin.Cfg != null && Plugin.Cfg.RenderOnlyHorizon.Value) _visual = new HorizonVisualProxy(authority);
        }

        public int ActiveCount => _visual != null ? _visual.Count : _entries.Count;

        internal void OnAssignment() => _visual?.OnAssignment();

        internal void OnHorizonVisual(FarBoatVisualMsg msg) => _visual?.ReceiveLamps(msg);

        public bool DrivesBody(Transform body)
        {
            if (body == null || _entries.Count == 0) return false;
            foreach (var entry in _entries.Values)
            {
                if (entry.TargetTransform == body || (entry.Rb != null && entry.Rb.transform == body))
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
                entry.Ropes = null;
                entry.SailCompact = null;
                entry.Generation = msg.Generation;
            }
            entry.LastTick = msg.Tick;
            entry.RealPos = msg.RealPos;
            entry.Rot = msg.Rot;
            entry.RealVel = msg.RealVel;
            entry.RecvUnscaledTime = Time.unscaledTime;
            if (msg.SailUnrollCompact != null && msg.SailUnrollCompact.Length > 0)
            {
                entry.SailCompact = msg.SailUnrollCompact;
            }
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

                Transform boat = BoatLocator.FindByIndex(entry.BoatIndex);
                if (boat == null &&
                    entry.BoatIndex >= DynamicBoatCloneManager.FirstClonedSceneIndex &&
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
                if (entry.TookPhysics && entry.Rb != rb)
                    RestorePhysics(entry);
                if (!entry.TookPhysics && rb != null)
                {
                    entry.Rb = rb;
                    entry.PrevKinematic = rb.isKinematic;
                    entry.PrevInterp = rb.interpolation;
                    entry.PhysSwitcher = FindSwitcher(rb, boat);
                    if (entry.PhysSwitcher != null)
                    {
                        entry.PrevSwitcherEnabled = entry.PhysSwitcher.enabled;
                        entry.PhysSwitcher.enabled = false;
                    }
                    rb.isKinematic = true;
                    rb.interpolation = RigidbodyInterpolation.None;
                    entry.TookPhysics = true;
                }

                float age = Mathf.Clamp(now - entry.RecvUnscaledTime, 0f, 1.5f);
                Vector3 localPos = CoordSpace.RealToLocal(entry.RealPos + entry.RealVel * age);
                Transform target = rb != null ? rb.transform : boat;
                entry.TargetTransform = target;
                entry.Hull = boat;
                bool firstPlace = !entry.Snapped;
                if (firstPlace)
                {
                    target.SetPositionAndRotation(localPos, entry.Rot);
                    entry.Snapped = true;
                }
                else if (dt > 0f)
                {
                    float blend = 1f - Mathf.Exp(-6f * dt);
                    target.SetPositionAndRotation(
                        Vector3.Lerp(target.position, localPos, blend),
                        Quaternion.Slerp(target.rotation, entry.Rot, blend));
                }
                ApplyCompactSails(entry, boat, dt, firstPlace);
                BoatSync.SnapDetachedAnchorIfStretched(boat, target);
            }

            for (int i = 0; i < _stale.Count; i++)
                Remove(_stale[i]);
            _stale.Clear();
        }

        private static bool HoldStaleGhost(FarEntry entry)
        {
            if (!entry.TookPhysics || entry.Rb == null) return false;
            if (entry.PhysSwitcher != null && entry.PhysSwitcher.enabled)
                entry.PhysSwitcher.enabled = false;
            if (!entry.Rb.isKinematic) entry.Rb.isKinematic = true;
            entry.Snapped = false;
            return true;
        }

        internal void ReleasePhysicsForScopedNear(ushort boatIndex)
        {
            // The horizon replica restores its saved native physics flags on
            // removal. Do it before a near owner captures those flags. The
            // optional visual-only proxy never held physics; leave it to its
            // existing visual handoff.
            if (_visual == null) Remove(boatIndex);
        }

        public void Remove(ushort boatIndex)
        {
            if (_visual != null) { _visual.Remove(boatIndex); return; }
            _nextCloneInstantiateRetry.Remove(boatIndex);
            if (_entries.TryGetValue(boatIndex, out FarEntry existing))
            {
                RestorePhysics(existing);
                _entries.Remove(boatIndex);
            }
        }

        public void Clear()
        {
            if (_visual != null) { _visual.Clear(); return; }
            foreach (var entry in _entries.Values)
                RestorePhysics(entry);
            _entries.Clear();
            _nextCloneInstantiateRetry.Clear();
            _stale.Clear();
        }

        private static void RestorePhysics(FarEntry entry)
        {
            if (entry == null || !entry.TookPhysics) return;
            entry.TookPhysics = false;
            entry.Snapped = false;
            entry.Ropes = null;
            entry.RopesHull = null;
            if (entry.Rb != null)
            {
                BoatSync.SnapDetachedAnchorIfStretched(entry.Hull, entry.TargetTransform);
                entry.Rb.isKinematic = entry.PrevKinematic;
                entry.Rb.interpolation = entry.PrevInterp;
            }
            if (entry.PhysSwitcher != null)
                entry.PhysSwitcher.enabled = entry.PrevSwitcherEnabled;
            entry.Rb = null;
            entry.PhysSwitcher = null;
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
                entry.Ropes = boat.GetComponentsInChildren<RopeController>(true);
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

        private static Behaviour FindSwitcher(Rigidbody rb, Transform boat)
        {
            if (_physSwitcherType == null)
                _physSwitcherType = System.Type.GetType("BoatPhysicsSwitcher, Assembly-CSharp");
            if (_physSwitcherType == null) return null;
            Component found = rb != null ? rb.GetComponent(_physSwitcherType) : null;
            if (found == null && boat != null) found = boat.GetComponentInChildren(_physSwitcherType, true);
            return found as Behaviour;
        }
    }
}
