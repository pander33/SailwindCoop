using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal enum BodyHoldOwner : byte
    {
        None = 0,
        Slaved = 1,
        Staging = 2,
        HorizonIdle = 3,
        HorizonRemote = 4,
        Showroom = 5,
    }

    /// <summary>
    /// Single source of truth for kinematic physics ownership of vessel Rigidbodies.
    /// Captures native kinematic, interpolation and BoatPhysicsSwitcher flags exactly once and transfers
    /// ownership seamlessly across remote, staged and showroom holds without ever dropping
    /// back to vanilla dynamic physics in between.
    /// </summary>
    internal sealed class VesselBodyHoldTable
    {
        internal static readonly VesselBodyHoldTable Instance = new VesselBodyHoldTable();

        private sealed class HoldEntry
        {
            public Rigidbody Body;
            public ushort BoatIndex;
            public BodyHoldOwner Owner;
            public bool OriginalKinematic;
            public RigidbodyInterpolation OriginalInterp;
            public Component Switcher;
            public bool OriginalSwitcherEnabled;
            public bool OriginalPhysicsPaused;
            public bool HasPhysicsPaused;
        }

        private static Type _physSwitcherType;
        private static bool _physPausedLookedUp;
        private static FieldInfo _physPausedField;
        private static PropertyInfo _physPausedProp;

        private readonly Dictionary<Rigidbody, HoldEntry> _byBody = new Dictionary<Rigidbody, HoldEntry>();
        private readonly List<Rigidbody> _pruneScratch = new List<Rigidbody>();

        public bool IsHeld(Rigidbody body)
        {
            if (_byBody.Count == 0 || ReferenceEquals(body, null)) return false;
            return _byBody.TryGetValue(body, out var entry) && entry.Owner != BodyHoldOwner.None;
        }

        public BodyHoldOwner GetOwner(Rigidbody body)
        {
            if (_byBody.Count == 0 || ReferenceEquals(body, null)) return BodyHoldOwner.None;
            return _byBody.TryGetValue(body, out var entry) ? entry.Owner : BodyHoldOwner.None;
        }

        public bool IsHeldBy(Rigidbody body, BodyHoldOwner owner) => GetOwner(body) == owner;

        public bool IsPinnedForStaging(Rigidbody body, ushort boatIndex)
        {
            if (_byBody.Count == 0 || ReferenceEquals(body, null)) return false;
            if (!_byBody.TryGetValue(body, out var entry) || entry.Owner != BodyHoldOwner.Staging) return false;
            if (boatIndex != BoatLocator.NoBoat && entry.BoatIndex != boatIndex) return false;
            return body != null && body.isKinematic;
        }

        public bool IsPinnedForStaging(Rigidbody body)
        {
            if (_byBody.Count == 0 || ReferenceEquals(body, null)) return false;
            if (!_byBody.TryGetValue(body, out var entry) || entry.Owner != BodyHoldOwner.Staging) return false;
            return body != null && body.isKinematic;
        }

        internal static bool ResolveOriginalKinematic(bool currentKinematic, bool pierHeldByShipyard)
            => currentKinematic && !pierHeldByShipyard;

        public void ClearTemporaryPierHoldKinematic(Rigidbody body)
        {
            if (_byBody.Count == 0 || ReferenceEquals(body, null)) return;
            if (_byBody.TryGetValue(body, out var entry))
                entry.OriginalKinematic = false;
        }

        public bool AcquireOrTransfer(Rigidbody body, Transform hull, ushort boatIndex, BodyHoldOwner owner)
        {
            if (body == null || owner == BodyHoldOwner.None) return false;
            if (!_byBody.TryGetValue(body, out var entry))
            {
                bool temporaryHold = ShipyardSync.HoldsPierBody(body) || MooringSync.HoldsDockBody(body);
                entry = new HoldEntry
                {
                    Body = body,
                    BoatIndex = boatIndex,
                    Owner = owner,
                    OriginalKinematic = ResolveOriginalKinematic(body.isKinematic, temporaryHold),
                    OriginalInterp = body.interpolation,
                    Switcher = FindSwitcher(body, hull),
                };
                CaptureAndPauseSwitcher(entry);
                _byBody[body] = entry;
            }
            else
            {
                entry.BoatIndex = boatIndex;
                entry.Owner = owner;
                if (entry.Switcher == null && hull != null)
                {
                    entry.Switcher = FindSwitcher(body, hull);
                    CaptureAndPauseSwitcher(entry);
                }
            }

            EnforceHold(entry);
            return true;
        }

        public void TransferIfOwnedBy(Rigidbody body, BodyHoldOwner expectedOwner, ushort boatIndex, BodyHoldOwner nextOwner)
        {
            if (body == null || nextOwner == BodyHoldOwner.None) return;
            if (!_byBody.TryGetValue(body, out var entry) || entry.Owner != expectedOwner) return;
            entry.BoatIndex = boatIndex;
            entry.Owner = nextOwner;
            EnforceHold(entry);
        }

        internal bool ReassertShowroom(Rigidbody body)
        {
            if (body == null || !_byBody.TryGetValue(body, out var entry) || entry.Owner != BodyHoldOwner.Showroom)
                return false;
            EnforceHold(entry);
            return true;
        }

        private static void EnforceHold(HoldEntry entry)
        {
            Rigidbody body = entry.Body;
            if (!body.isKinematic)
            {
                body.velocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
                body.isKinematic = true;
            }
            if (body.interpolation != RigidbodyInterpolation.None) body.interpolation = RigidbodyInterpolation.None;
            if (entry.Switcher is Behaviour beh && beh != null && beh.enabled) beh.enabled = false;
        }

        internal bool TryGetOriginalKinematic(Rigidbody body, out bool originalKinematic)
        {
            originalKinematic = false;
            if (body == null || !_byBody.TryGetValue(body, out var entry)) return false;
            originalKinematic = entry.OriginalKinematic;
            return true;
        }

        internal bool TryReleaseOwner(Rigidbody body, BodyHoldOwner expectedOwner, out bool originalKinematic)
        {
            originalKinematic = false;
            if (body == null || !_byBody.TryGetValue(body, out var entry) || entry.Owner != expectedOwner)
                return false;
            originalKinematic = entry.OriginalKinematic;
            ReleaseToNative(body);
            return true;
        }

        public void ReleaseToNative(Rigidbody body, bool applyVelocity = false, Vector3 velocity = default, Vector3 angularVelocity = default)
        {
            if (body == null || !_byBody.TryGetValue(body, out var entry)) return;
            _byBody.Remove(body);
            RestoreEntry(entry, applyVelocity, velocity, angularVelocity);
            MooringSpringRebinder.RebindForBody(body);
        }

        public void ReleaseForPromotion(Rigidbody body)
        {
            if (body == null) return;
            _byBody.Remove(body);
            MooringSpringRebinder.RebindForBody(body);
        }

        // After a split there may be no near or far renderer entry left to
        // release a horizon hold when the server sells or stores the vessel.
        internal void ReleaseRemovedVessel(ushort boatIndex)
        {
            if (_byBody.Count == 0) return;
            PruneDestroyed();
            List<HoldEntry> removed = null;
            foreach (var entry in _byBody.Values)
                if (entry.BoatIndex == boatIndex &&
                    (entry.Owner == BodyHoldOwner.HorizonIdle || entry.Owner == BodyHoldOwner.HorizonRemote))
                    (removed ??= new List<HoldEntry>()).Add(entry);
            if (removed == null) return;
            foreach (var entry in removed)
                ReleaseToNative(entry.Body);
        }

        public void Clear()
        {
            if (_byBody.Count == 0) return;
            var entries = new List<HoldEntry>(_byBody.Values);
            _byBody.Clear();
            for (int i = 0; i < entries.Count; i++)
            {
                RestoreEntry(entries[i], applyVelocity: false, default, default);
                MooringSpringRebinder.RebindForBody(entries[i].Body);
            }
        }

        public void PruneDestroyed()
        {
            if (_byBody.Count == 0) return;
            _pruneScratch.Clear();
            foreach (var kv in _byBody)
            {
                if (kv.Key == null) _pruneScratch.Add(kv.Key);
            }
            for (int i = 0; i < _pruneScratch.Count; i++) _byBody.Remove(_pruneScratch[i]);
            _pruneScratch.Clear();
        }

        private static void RestoreEntry(HoldEntry entry, bool applyVelocity, Vector3 velocity, Vector3 angularVelocity)
        {
            if (entry == null || entry.Body == null) return;
            try
            {
                entry.Body.isKinematic = entry.OriginalKinematic;
                entry.Body.interpolation = entry.OriginalInterp;
                if (applyVelocity && !entry.Body.isKinematic)
                {
                    entry.Body.velocity = velocity;
                    entry.Body.angularVelocity = angularVelocity;
                }
                if (entry.Switcher != null)
                {
                    // An enabled switcher's paused flag replays an absolute position
                    // and velocity from before takeover, possibly across an origin shift.
                    if (entry.HasPhysicsPaused)
                        SetPhysicsPaused(entry.Switcher, entry.OriginalPhysicsPaused && !entry.OriginalSwitcherEnabled);
                    if (entry.Switcher is Behaviour beh)
                        beh.enabled = entry.OriginalSwitcherEnabled;
                }
                // DistanceCheck may have deferred the next native decision for 10–20 s.
                // Recheck actual distance, cargo and shipyard gates on the next native update.
                if (entry.Owner == BodyHoldOwner.Showroom || entry.OriginalKinematic)
                    NpcBoatPatches.ClearCooldown(entry.Body.GetComponentInChildren<BoatHorizon>(true));
            }
            catch { }
        }

        private static void CaptureAndPauseSwitcher(HoldEntry entry)
        {
            if (entry.Switcher == null) return;
            try
            {
                if (entry.Switcher is Behaviour beh)
                {
                    entry.OriginalSwitcherEnabled = beh.enabled;
                    beh.enabled = false;
                }
                EnsurePhysicsPausedMember();
                if (_physPausedField != null)
                {
                    entry.OriginalPhysicsPaused = (bool)_physPausedField.GetValue(entry.Switcher);
                    entry.HasPhysicsPaused = true;
                    _physPausedField.SetValue(entry.Switcher, true);
                }
                else if (_physPausedProp != null && _physPausedProp.CanRead && _physPausedProp.CanWrite)
                {
                    entry.OriginalPhysicsPaused = (bool)_physPausedProp.GetValue(entry.Switcher, null);
                    entry.HasPhysicsPaused = true;
                    _physPausedProp.SetValue(entry.Switcher, true, null);
                }
            }
            catch { }
        }

        private static Component FindSwitcher(Rigidbody rb, Transform hull)
        {
            if (_physSwitcherType == null)
                _physSwitcherType = Type.GetType("BoatPhysicsSwitcher, Assembly-CSharp");
            if (_physSwitcherType == null) return null;
            Component sw = rb != null ? rb.GetComponent(_physSwitcherType) : null;
            if (sw == null && hull != null) sw = hull.GetComponentInChildren(_physSwitcherType, true);
            return sw;
        }

        private static void EnsurePhysicsPausedMember()
        {
            if (_physPausedLookedUp) return;
            _physPausedLookedUp = true;
            if (_physSwitcherType == null)
                _physSwitcherType = Type.GetType("BoatPhysicsSwitcher, Assembly-CSharp");
            if (_physSwitcherType == null) return;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (string name in new[] { "physicsPaused", "paused", "isPaused", "PhysicsPaused" })
            {
                var f = _physSwitcherType.GetField(name, flags);
                if (f != null && f.FieldType == typeof(bool)) { _physPausedField = f; return; }
                var p = _physSwitcherType.GetProperty(name, flags);
                if (p != null && p.PropertyType == typeof(bool) && p.CanWrite) { _physPausedProp = p; return; }
            }
        }

        private static void SetPhysicsPaused(Component sw, bool value)
        {
            EnsurePhysicsPausedMember();
            if (_physPausedField != null) _physPausedField.SetValue(sw, value);
            else if (_physPausedProp != null && _physPausedProp.CanWrite) _physPausedProp.SetValue(sw, value, null);
        }
    }
}
