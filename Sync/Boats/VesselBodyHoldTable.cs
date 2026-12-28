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
    }

    /// <summary>
    /// Single source of truth for kinematic physics ownership of remote/staged vessel Rigidbodies.
    /// Captures native kinematic, interpolation and BoatPhysicsSwitcher flags exactly once and transfers
    /// ownership seamlessly across Slaved, Staging, HorizonIdle and HorizonRemote without ever dropping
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
                bool pierHeld = ShipyardSync.HoldsPierBody(body);
                entry = new HoldEntry
                {
                    Body = body,
                    BoatIndex = boatIndex,
                    Owner = owner,
                    OriginalKinematic = ResolveOriginalKinematic(body.isKinematic, pierHeld),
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

            if (!body.isKinematic) body.isKinematic = true;
            if (body.interpolation != RigidbodyInterpolation.None) body.interpolation = RigidbodyInterpolation.None;
            if (entry.Switcher is Behaviour beh && beh != null && beh.enabled) beh.enabled = false;
            return true;
        }

        public void TransferIfOwnedBy(Rigidbody body, BodyHoldOwner expectedOwner, ushort boatIndex, BodyHoldOwner nextOwner)
        {
            if (body == null || nextOwner == BodyHoldOwner.None) return;
            if (!_byBody.TryGetValue(body, out var entry) || entry.Owner != expectedOwner) return;
            entry.BoatIndex = boatIndex;
            entry.Owner = nextOwner;
            if (!body.isKinematic) body.isKinematic = true;
            if (body.interpolation != RigidbodyInterpolation.None) body.interpolation = RigidbodyInterpolation.None;
            if (entry.Switcher is Behaviour beh && beh != null && beh.enabled) beh.enabled = false;
        }

        public void ReleaseToNative(Rigidbody body, bool applyVelocity = false, Vector3 velocity = default, Vector3 angularVelocity = default)
        {
            if (body == null || !_byBody.TryGetValue(body, out var entry)) return;
            _byBody.Remove(body);
            RestoreEntry(entry, applyVelocity, velocity, angularVelocity);
        }

        public void ReleaseForPromotion(Rigidbody body)
        {
            if (body == null) return;
            _byBody.Remove(body);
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
                if (_byBody.Remove(entry.Body)) RestoreEntry(entry, false, default, default);
        }

        public void Clear()
        {
            if (_byBody.Count == 0) return;
            var entries = new List<HoldEntry>(_byBody.Values);
            _byBody.Clear();
            for (int i = 0; i < entries.Count; i++)
                RestoreEntry(entries[i], applyVelocity: false, default, default);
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
                    if (entry.HasPhysicsPaused)
                        SetPhysicsPaused(entry.Switcher, entry.OriginalPhysicsPaused);
                    if (entry.Switcher is Behaviour beh)
                        beh.enabled = entry.OriginalSwitcherEnabled;
                }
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
