using UnityEngine;

namespace SailwindCoop.Sync
{
    // A read-only adapter for 1.0.3 held geometry. No graphical duplicate, reparenting,
    // physics changes or restoration are necessary, even on drop or authority transfer.
    internal sealed class NativePropContact
    {
        private static readonly System.Type AxeType = typeof(ShipItem).Assembly.GetType("ShipItemAxe");
        private ShipItem _item;
        private AvatarActionOverlays.HeldPropRole _role;
        private BoxCollider _box;
        private BoxCollider _mouth;

        internal static AvatarActionOverlays.HeldPropRole Classify(ShipItem held)
        {
            if (held == null || held.held != null) return AvatarActionOverlays.HeldPropRole.Other;
            return RoleOf(held);
        }

        internal static AvatarActionOverlays.HeldPropRole RoleOf(ShipItem item)
        {
            if (item is ShipItemKnife) return AvatarActionOverlays.HeldPropRole.Knife;
            if (item is ShipItemHammer) return AvatarActionOverlays.HeldPropRole.Hammer;
            if (item is ShipItemOakum) return AvatarActionOverlays.HeldPropRole.Oakum;
            if (item is ShipItemOar) return AvatarActionOverlays.HeldPropRole.Oar;
            if (item is ShipItemFishingRod) return AvatarActionOverlays.HeldPropRole.Rod;
            if (item is ShipItemBroom) return AvatarActionOverlays.HeldPropRole.Broom;
            if (AxeType != null && AxeType.IsInstanceOfType(item)) return AvatarActionOverlays.HeldPropRole.Axe;
            if (item is ShipItemPipe) return AvatarActionOverlays.HeldPropRole.Pipe;
            if (item is ShipItemElixir || item is ShipItemRandomElixir) return AvatarActionOverlays.HeldPropRole.Elixir;
            if (item is ShipItemSoup) return AvatarActionOverlays.HeldPropRole.Soup;
            if (item is ShipItemBottle) return AvatarActionOverlays.HeldPropRole.Bottle;
            if (item is ShipItemFood) return AvatarActionOverlays.HeldPropRole.Food;
            return AvatarActionOverlays.HeldPropRole.Other;
        }

        public bool TryGrip(uint netId, byte kind, Vector3 sampled, out Vector3 grip)
        {
            grip = sampled;
            var held = netId == 0 ? ItemSync.Instance?.LocalHeldItem : ItemSync.Instance?.HeldItemOf(netId);
            if (held == null || held.big || (netId != 0 && held.held != null)) return false;
            if (!ReferenceEquals(_item, held))
            {
                _item = held;
                _role = RoleOf(held);
                _box = held.GetComponent<BoxCollider>();
                var trigger = held is ShipItemPipe ? held.GetComponentInChildren<PipeSmokingTrigger>() : null;
                _mouth = trigger != null && trigger.transform.parent == held.transform ? trigger.GetComponent<BoxCollider>() : null;
            }
            if (!AvatarActionOverlays.MatchesHeldAction(kind, _role) &&
                !(kind == AvatarActionOverlays.KindDrink && _role == AvatarActionOverlays.HeldPropRole.Elixir)) return false;
            if (_role == AvatarActionOverlays.HeldPropRole.Pipe)
            {
                if (_mouth == null || !_mouth.isTrigger || _mouth.transform.parent != held.transform) return false;
                Vector3 mouth = _mouth.transform.TransformPoint(_mouth.center);
                // Bowl at native root, mouthpiece at the pipe-specific trigger (not a universal -Z offset).
                grip = Vector3.Lerp(held.transform.position, mouth, 0.34f);
                return true;
            }
            if (_box == null || _box.isTrigger) return false; // no inferred mesh/handedness on modded props
            Vector3 local = _box.transform.InverseTransformPoint(sampled);
            grip = _box.transform.TransformPoint(new Bounds(_box.center, _box.size).ClosestPoint(local));
            return true;
        }
    }

    internal sealed class CargoGrip
    {
        private PickupableItem _last;
        private BoxCollider _box;

        public void Clear() { _last = null; _box = null; }

        public bool TryGet(PickupableItem item, Vector3 body, Vector3 right, out Vector3 gripR, out Vector3 gripL)
        {
            gripR = gripL = default;
            if (!ReferenceEquals(item, _last))
            {
                _last = item;
                // Stock cargo registers a single solid box on its root: never mistake the contents,
                // attachment, interaction trigger or an outline mesh for the crate's carrying faces.
                _box = item is ShipItemCrate || item.GetComponent<Good>() != null ? item.GetComponent<BoxCollider>() : null;
            }
            if (_box == null || _box.isTrigger) return false;
            Transform t = _box.transform;
            Vector3 center = _box.center, half = _box.size * 0.5f;
            Vector3 lx = t.TransformVector(Vector3.right), lz = t.TransformVector(Vector3.forward);
            float sx = lx.magnitude, sz = lz.magnitude;
            if (!(sx > 0.0001f && sz > 0.0001f && half.x > 0f && half.y > 0f && half.z > 0f)) return false;
            bool widthIsX = Mathf.Abs(Vector3.Dot(lx / sx, right)) >= Mathf.Abs(Vector3.Dot(lz / sz, right));
            float scale = widthIsX ? sx : sz, width = widthIsX ? half.x : half.z;
            float span = AvatarPoseMath.CargoHalfGrip(width * scale);
            if (span <= 0f) return false;
            Vector3 viewer = t.InverseTransformPoint(body) - center;
            // Keep the hands on the near face and in the lower third rather than inside the box.
            Vector3 local = center;
            local.y -= half.y * 0.55f;
            if (widthIsX) local.z += Mathf.Sign(viewer.z) * half.z;
            else local.x += Mathf.Sign(viewer.x) * half.x;
            Vector3 side = widthIsX ? Vector3.right : Vector3.forward;
            side *= Mathf.Sign(Vector3.Dot(widthIsX ? lx : lz, right)) * (span / scale);
            gripR = t.TransformPoint(local + side);
            gripL = t.TransformPoint(local - side);
            return true;
        }
    }
}
