using System;
using System.Collections.Generic;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // A dock can outlive the native PhysX actor of its connected hull. Reconnect
    // the joint in place without touching rope length, ownership or network hooks.
    internal static class MooringSpringRebinder
    {
        private static CoopLog.Repeat _errors;
        // Unity main thread only. Multiple rope slots (or sibling hulls) may
        // point at one spring. Clear references after each synchronous scan.
        private static readonly HashSet<SpringJoint> Seen = new HashSet<SpringJoint>();
        private static bool _scanning;

        internal readonly struct SpringJointSnapshot
        {
            internal readonly bool AutoConfigure;
            internal readonly Vector3 Anchor, ConnectedAnchor;
            internal readonly float MinDistance, MaxDistance, Spring, Damper, BreakForce, BreakTorque, Tolerance;

            internal SpringJointSnapshot(SpringJoint joint)
            {
                AutoConfigure = joint.autoConfigureConnectedAnchor;
                Anchor = joint.anchor;
                ConnectedAnchor = joint.connectedAnchor;
                MinDistance = joint.minDistance;
                MaxDistance = joint.maxDistance;
                Spring = joint.spring;
                Damper = joint.damper;
                BreakForce = joint.breakForce;
                BreakTorque = joint.breakTorque;
                Tolerance = joint.tolerance;
            }

            internal void Rebind(SpringJoint joint, Rigidbody target)
            {
                joint.autoConfigureConnectedAnchor = false;
                try
                {
                    joint.connectedBody = null;
                    joint.connectedBody = target;
                    joint.anchor = Anchor;
                    joint.connectedAnchor = ConnectedAnchor;
                    joint.minDistance = MinDistance;
                    joint.maxDistance = MaxDistance;
                    joint.spring = Spring;
                    joint.damper = Damper;
                    joint.breakForce = BreakForce;
                    joint.breakTorque = BreakTorque;
                    joint.tolerance = Tolerance;
                }
                finally
                {
                    if (joint != null)
                    {
                        joint.autoConfigureConnectedAnchor = AutoConfigure;
                        // Enabling automatic configuration can recompute the endpoint
                        // from the current (possibly stretched) world-space pose.
                        if (AutoConfigure && !joint.connectedAnchor.Equals(ConnectedAnchor))
                            joint.connectedAnchor = ConnectedAnchor;
                    }
                }
            }
        }

        internal static bool RebindSpringJoint(SpringJoint spring, Rigidbody targetBody)
        {
            try
            {
                if (spring == null || targetBody == null || !spring.gameObject.activeInHierarchy ||
                    !targetBody.gameObject.activeInHierarchy || spring.connectedBody != targetBody)
                    return false;

                new SpringJointSnapshot(spring).Rebind(spring, targetBody);
                if (!targetBody.isKinematic && targetBody.IsSleeping()) targetBody.WakeUp();
                return true;
            }
            catch (Exception e)
            {
                // One broken native joint must not skip the remaining lines.
                try { Plugin.Logger?.ReportError("[Mooring] RebindSpringJoint failed", e, ref _errors); } catch { }
                return false;
            }
        }

        internal static int RebindForBody(Rigidbody body)
        {
            int count = 0;
            bool nested = _scanning;
            _scanning = true;
            try
            {
                if (body == null || !body.gameObject.activeInHierarchy) return 0;
                Transform root = body.transform;
                count = RebindRopes(root, body, outgoing: true);
                var boats = BoatLocator.FindAllBoats();
                // BoatLocator lists sibling embark frames consecutively for each saveable.
                Transform previous = null;
                for (int i = 0; i < boats.Count; i++)
                {
                    Transform other = BoatSync.ResolveSaveableBody(boats[i]);
                    if (other == null || other == root || other == previous) continue;
                    previous = other;
                    count += RebindRopes(other, body, outgoing: false);
                }
            }
            catch (Exception e)
            {
                // A stale modded rope must not abort promotion or session teardown.
                try { Plugin.Logger?.ReportError("[Mooring] RebindForBody failed", e, ref _errors); } catch { }
            }
            finally
            {
                if (!nested)
                {
                    Seen.Clear();
                    _scanning = false;
                }
            }
            return count;
        }

        private static int RebindRopes(Transform root, Rigidbody body, bool outgoing)
        {
            var moorings = root.GetComponentInChildren<BoatMooringRopes>(true);
            if (moorings == null || moorings.ropes == null) return 0;
            MooringSync.PopulateRopesFromMooringSet(moorings);
            int count = 0;
            foreach (var rope in moorings.ropes)
            {
                if (rope == null) continue;
                try
                {
                    var spring = MooringSync.GetMooredSpring(rope);
                    if (spring == null) continue;
                    var target = spring.connectedBody;
                    if (target == null) continue;
                    // Another boat may be tied to a bollard on this hull.
                    if (target != body && (outgoing || !spring.transform.IsChildOf(body.transform))) continue;
                    if (Seen.Add(spring) && RebindSpringJoint(spring, target)) count++;
                }
                catch (Exception e)
                {
                    // Native reads can fail before the guarded rebind even starts.
                    try { Plugin.Logger?.ReportError("[Mooring] Cannot resolve spring", e, ref _errors); } catch { }
                }
            }
            return count;
        }
    }
}
