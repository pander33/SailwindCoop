// Link the actual rebinder, guard and hold table against these small managed
// doubles. No Unity internal calls or native physics scene are available here.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityEngine
{
    internal readonly struct Vector3
    {
        internal static Vector3 zero => default;
        internal readonly float x, y, z;
        internal Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    }

    internal class Component
    {
        internal Transform transform;
        internal Component gameObject => this;
        internal bool activeInHierarchy = true;
        internal Component GetComponent(Type type) =>
            transform.Components.TryGetValue(type, out var c) ? c as Component : null;
        internal Component GetComponentInChildren(Type type, bool inactive) => null;
        internal T GetComponentInChildren<T>(bool inactive) where T : class
        {
            var found = GetComponentsInChildren<T>(inactive);
            return found.Length > 0 ? found[0] : null;
        }
        internal T[] GetComponentsInChildren<T>(bool inactive) where T : class
        {
            var found = new List<T>();
            (this as Transform ?? transform).Collect(found);
            return found.ToArray();
        }
    }

    internal class Behaviour : Component { internal bool enabled = true; }

    internal sealed class Transform : Component
    {
        internal Transform parent;
        internal readonly List<Transform> Children = new List<Transform>();
        internal readonly Dictionary<Type, object> Components = new Dictionary<Type, object>();
        internal T GetComponent<T>() where T : class => Components.TryGetValue(typeof(T), out var c) ? (T)c : null;
        internal bool IsChildOf(Transform root) => root == this || parent?.IsChildOf(root) == true;
        internal Transform AddChild()
        {
            var child = new Transform { parent = this };
            Children.Add(child);
            return child;
        }
        internal void Collect<T>(List<T> found) where T : class
        {
            if (GetComponent<T>() is T own) found.Add(own);
            foreach (var child in Children) child.Collect(found);
        }
    }

    internal enum RigidbodyInterpolation { None, Interpolate }
    internal sealed class Rigidbody : Component
    {
        internal Rigidbody()
        {
            transform = new Transform();
            transform.Components.Add(typeof(Rigidbody), this);
        }
        internal RigidbodyInterpolation interpolation = RigidbodyInterpolation.Interpolate;
        private Vector3 _velocity, _angularVelocity;
        internal Vector3 velocity
        {
            get => _velocity;
            set { if (_kinematic) throw new Exception("Kinematic velocity write"); _velocity = value; }
        }
        internal Vector3 angularVelocity
        {
            get => _angularVelocity;
            set { if (_kinematic) throw new Exception("Kinematic angular velocity write"); _angularVelocity = value; }
        }
        internal bool Sleeping;
        internal int Wakes;
        internal bool IsSleeping() => !isKinematic ? Sleeping : throw new Exception("Kinematic sleep query");
        internal void WakeUp() { Sleeping = false; Wakes++; }
        private bool _kinematic;
        internal bool isKinematic
        {
            get => _kinematic;
            set
            {
                if (value && (!velocity.Equals(Vector3.zero) || !angularVelocity.Equals(Vector3.zero)))
                    throw new Exception("Hold set kinematic before stopping motion");
                _kinematic = value;
            }
        }
    }

    internal sealed class SpringJoint : Component
    {
        internal readonly List<string> Writes = new List<string>();
        internal Action OnAttach;
        internal bool FailBeforeDetach, FailOnRead;
        internal Vector3 anchor, connectedAnchor;
        internal float minDistance, maxDistance, spring, damper, breakForce, breakTorque, tolerance;
        private Rigidbody _target;
        private bool _auto;
        internal SpringJoint(Rigidbody body, bool auto = false)
        {
            transform = new Transform();
            _target = body;
            _auto = auto;
        }
        internal bool autoConfigureConnectedAnchor
        {
            get => _auto;
            set
            {
                Writes.Add(value ? "auto" : "manual");
                _auto = value;
                if (value) connectedAnchor = default;
            }
        }
        internal Rigidbody connectedBody
        {
            get => FailOnRead ? throw new InvalidOperationException("Broken native getter") : _target;
            set
            {
                if (value == null && FailBeforeDetach) throw new InvalidOperationException("Broken native joint");
                Writes.Add(value == null ? "detach" : "attach");
                _target = value;
                // Deliberately lose every setting to expose incomplete restoration.
                anchor = connectedAnchor = default;
                minDistance = maxDistance = spring = damper = breakForce = breakTorque = tolerance = 0;
                if (value != null) OnAttach?.Invoke();
            }
        }
    }
}

namespace SailwindCoop.Runtime
{
    internal sealed class CoopBehaviour
    {
        internal bool IsDedicatedPlaying = true;
        internal CoopBehaviour Dedicated => this;
        internal CoopBehaviour Bubbles => this;
        internal CoopBehaviour Boats => this;
        internal CoopBehaviour FarBoats => this;
        internal bool Known, Near, Far, Assigned;
        internal bool HasVesselAuthority(ushort index) => Assigned;
        internal bool TryGetKnownVesselState(ushort index, out object vessel) { vessel = null; return Known; }
        internal bool DrivesBody(Rigidbody body) => Near;
        internal bool DrivesBody(Transform body) => Far;
    }

    internal static class MooringLogFixture
    {
        internal static void ReportError(this BepInEx.Logging.ManualLogSource log, string text, Exception ex,
            ref CoopLog.Repeat repeat) { }
    }
}

namespace SailwindCoop.Sync
{
    internal sealed class SaveableObject { internal int sceneIndex; internal bool extraSetting; }
    internal sealed class PurchasableBoat { internal bool isHouse; }
    internal sealed class NPCBoatController { }
    internal sealed class BoatHorizon : Component
    {
        internal bool NPCBoat;
        internal float Cooldown;
        internal BoatHorizon() { transform = new Transform(); }
    }
    internal sealed class BoatEmbarkCollider : Component { }
    internal sealed class BoatPhysicsSwitcher : Behaviour { public bool paused; }
    internal static class NpcBoatPatches
    {
        internal static void ClearCooldown(BoatHorizon horizon) { if (horizon != null) horizon.Cooldown = 0; }
    }
    internal sealed class BoatMooringRopes { internal SpringJoint[] ropes, pending; }
    internal static class MooringSync
    {
        internal static Rigidbody WaitingBody;
        internal static bool HoldsDockBody(Rigidbody body) => body != null && body == WaitingBody;
        internal static void PopulateRopesFromMooringSet(BoatMooringRopes set)
        {
            if (set.pending != null) set.ropes = set.pending;
        }
        internal static SpringJoint GetMooredSpring(SpringJoint joint) => joint;
    }
    internal static class BoatSync { internal static Transform ResolveSaveableBody(Transform hull) => hull; }
    internal static class BoatLocator
    {
        internal const ushort NoBoat = ushort.MaxValue;
        internal static readonly List<Transform> Hulls = new List<Transform>();
        internal static List<Transform> FindAllBoats() => Hulls;
    }
    internal static class ShipyardSync { internal static bool HoldsPierBody(Rigidbody body) => false; }
    internal static class DynamicBoatCloneManager
    {
        internal static bool Hidden, Expected;
        internal static bool IsClonedSceneIndex(int slot) => BoatClonePolicy.IsClonedSceneIndex(slot);
        internal static bool IsExpectedClone(int slot) => Expected;
        internal static bool IsHiddenStoredVanillaBoat(int slot) => Hidden;
    }
}
