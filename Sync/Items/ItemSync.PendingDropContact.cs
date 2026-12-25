using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class PendingDropContact
    {
        internal const float Skin = 0.02f;

        // Native piers, pickup/hand helpers, and free solid cargo proxies all use Ignore Raycast.
        // Accept non-item physical supports and free solid cargo proxies, only when a real item
        // on this layer can physically collide with layer 2.
        internal static bool SupportsIgnoreRaycastHit(bool pairIgnored, bool itemBody, bool heldVisual,
            bool solidCargoSupport = false)
            => !pairIgnored && !heldVisual && (!itemBody || solidCargoSupport);

        internal enum ItemSupportState : byte
        {
            None = 0,
            Solid = 1,
            PendingCheck = 2,
        }

        // Stacked cargo resting on another free, non-floating, settled item on a low pier
        // is supported above water and must not enter local Crest wave-bobbing. If the
        // supporting item has not finished its own Crest check yet, defer until it does.
        internal static ItemSupportState ClassifyItemSupport(
            uint holderNetId, int inventorySlot, bool clientFloatingOnCrest, bool clientFloatChecked, bool onBoat)
        {
            if (holderNetId != 0 || inventorySlot >= 0 || clientFloatingOnCrest)
                return ItemSupportState.None;
            return (clientFloatChecked || onBoat) ? ItemSupportState.Solid : ItemSupportState.PendingCheck;
        }

        internal static bool IsSettledItemSupport(
            uint holderNetId, int inventorySlot, bool clientFloatingOnCrest, bool clientFloatChecked, bool onBoat)
            => ClassifyItemSupport(holderNetId, inventorySlot, clientFloatingOnCrest, clientFloatChecked, onBoat) == ItemSupportState.Solid;

        internal static float Clearance(float centerOnNormal, float axisX, float axisY, float axisZ)
            => Math.Max(Skin, Math.Abs(axisX) + Math.Abs(axisY) + Math.Abs(axisZ) - centerOnNormal + Skin);

        internal static bool TryContact(float above, float approach, float clearance, out float fraction)
        {
            fraction = 0f;
            if (approach <= 0f || above - approach > clearance) return false;
            fraction = Math.Max(0f, Math.Min(1f, (above - clearance) / approach));
            return true;
        }

        // Orders valid sweep hits by clamped contact fraction first, then by physical ray distance
        // along the motion vector when both hits clamp to fraction == 0f (avoids dividing by cosTheta
        // on grazing side faces while still preferring higher stacked cargo over a deck below).
        internal static bool IsCloserContact(float fraction, float hitDistance, float bestFraction, float bestHitDistance)
            => fraction < bestFraction || (fraction == bestFraction && hitDistance < bestHitDistance);

        // Selects the earliest sweep contact between a hull-world ray (1) and a boat walkCol
        // ray (2), breaking exact ties in favor of walkCol (2) and returning 0 if neither hit.
        internal static int SelectNearestContact(
            bool hasPrimary, float primaryFraction, float primaryHitDistance,
            bool hasSecondary, float secondaryFraction, float secondaryHitDistance)
        {
            if (hasPrimary && (!hasSecondary || IsCloserContact(primaryFraction, primaryHitDistance, secondaryFraction, secondaryHitDistance)))
                return 1;
            if (hasSecondary) return 2;
            return 0;
        }
    }

    public sealed partial class ItemSync
    {
        // Only a local member release allocates this snapshot. Native proxy colliders are often
        // disabled while held (and need three physics frames to be created), so bounds is not
        // reliable. Match ItemRigidbody.AddCollider and the game's tagged compound children.
        private sealed class DropProxyFootprint
        {
            private struct Part
            {
                internal Vector3 Center, X, Y, Z;
                internal float Radius;

                internal float Extent(Vector3 n) => PendingDropContact.Clearance(
                    Vector3.Dot(Center, n) - Radius, Vector3.Dot(X, n), Vector3.Dot(Y, n), Vector3.Dot(Z, n));
            }

            private readonly Part[] _parts;
            internal readonly int Layer;
            internal readonly float SearchDistance;
            private static readonly List<Part> Scratch = new List<Part>(4);
            private static readonly List<Collider> Shapes = new List<Collider>(4);

            private DropProxyFootprint(int layer)
            {
                Layer = layer;
                _parts = Scratch.ToArray();
                float reach = 0f;
                foreach (var p in _parts)
                    reach = Mathf.Max(reach, p.Center.magnitude + p.X.magnitude + p.Y.magnitude + p.Z.magnitude + p.Radius);
                SearchDistance = reach + PendingDropContact.Skin;
            }

            internal float SurfaceClearance(Vector3 normal, Quaternion rotation)
            {
                var n = Quaternion.Inverse(rotation) * normal;
                float clearance = PendingDropContact.Skin;
                foreach (var part in _parts) clearance = Mathf.Max(clearance, part.Extent(n));
                return clearance;
            }

            internal static DropProxyFootprint Capture(ShipItem item)
            {
                if (item == null) return null;
                try
                {
                    var proxy = item.itemRigidbodyC; // never create a native proxy during prediction
                    if (proxy != null) AddShapes(proxy.transform, proxy.transform);
                    if (Scratch.Count == 0) AddShapes(item.transform, item.transform);
                    var t = item.transform;
                    for (int i = 0; i < t.childCount; i++)
                    {
                        var child = t.GetChild(i);
                        if (child.gameObject.activeInHierarchy && child.CompareTag("ItemSubcollider"))
                            AddShapes(t, child);
                    }
                    return new DropProxyFootprint(proxy != null ? proxy.gameObject.layer : 2);
                }
                // The reliable Drop has already been sent. A modded/disappearing collider must
                // not abort its remaining native hand and puppet transitions.
                catch (Exception ex)
                {
                    Plugin.Logger?.LogDebug("[ItemSync] Drop shape unavailable; using point contact: " + ex.Message);
                    return null;
                }
                finally { Shapes.Clear(); Scratch.Clear(); }
            }

            private static void AddShapes(Transform pivot, Transform source)
            {
                source.GetComponents(Shapes);
                var undo = Quaternion.Inverse(pivot.rotation);
                foreach (var col in Shapes)
                {
                    // The native proxy clones root box/mesh/capsule dimensions as solid, and forces
                    // each ItemSubcollider solid. The current held trigger/enabled flags are not its
                    // future physical state; arbitrary triggers on other visual children are ignored.
                    var p = new Part();
                    Vector3 center;
                    var size = Vector3.zero;
                    if (col is BoxCollider box) { center = box.center; size = box.size * 0.5f; }
                    else if (col is MeshCollider mesh && mesh.sharedMesh != null)
                    { var b = mesh.sharedMesh.bounds; center = b.center; size = b.extents; }
                    else if (col is CapsuleCollider cap)
                    {
                        center = cap.center;
                        int d = cap.direction;
                        var scale = source.lossyScale;
                        p.Radius = cap.radius * Mathf.Max(Mathf.Abs(scale[(d + 1) % 3]), Mathf.Abs(scale[(d + 2) % 3]));
                        float halfLine = Mathf.Max(0f, cap.height * Mathf.Abs(scale[d]) * .5f - p.Radius);
                        var axis = Vector3.zero;
                        axis[d] = halfLine;
                        p.X = undo * (source.rotation * axis);
                    }
                    else if (col is SphereCollider sphere)
                    {
                        center = sphere.center;
                        var scale = source.lossyScale;
                        p.Radius = sphere.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
                    }
                    else continue;
                    p.Center = undo * (source.TransformPoint(center) - pivot.position);
                    if (size != Vector3.zero)
                    {
                        p.X = undo * source.TransformVector(new Vector3(size.x, 0, 0));
                        p.Y = undo * source.TransformVector(new Vector3(0, size.y, 0));
                        p.Z = undo * source.TransformVector(new Vector3(0, 0, size.z));
                    }
                    Scratch.Add(p);
                }
                Shapes.Clear();
            }
        }
    }
}
