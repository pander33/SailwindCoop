using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class DedicatedBoatAccess
    {
        private static float _nextNoticeAt;

        public static bool CanUseBoat(Transform target, bool notify = true)
        {
            if (target == null) return true;
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || !coop.IsDedicatedActive || coop.Dedicated == null)
                return true;

            ushort boatIdx = BoatLocator.NoBoat;
            for (Transform t = target; t != null; t = t.parent)
            {
                ushort candidate = BoatLocator.IndexOf(t);
                if (candidate != BoatLocator.NoBoat)
                {
                    boatIdx = candidate;
                    break;
                }
            }
            if (boatIdx == BoatLocator.NoBoat)
            {
                for (Transform t = target; t != null; t = t.parent)
                {
                    SaveableObject so = t.GetComponent<SaveableObject>();
                    if (so == null || so.sceneIndex <= 0) continue;
                    if (so.sceneIndex >= DynamicBoatCloneManager.FirstClonedSceneIndex)
                    {
                        int offset = so.sceneIndex - DynamicBoatCloneManager.FirstClonedSceneIndex;
                        int baseIdx = DynamicBoatCloneManager.FirstClonedSceneIndex +
                                      (offset / DynamicBoatCloneManager.ClonedSceneStride) * DynamicBoatCloneManager.ClonedSceneStride;
                        boatIdx = (ushort)baseIdx;
                        break;
                    }
                    if (so.customization != null)
                    {
                        boatIdx = (ushort)so.sceneIndex;
                        break;
                    }
                }
            }
            if (boatIdx == BoatLocator.NoBoat || boatIdx == 0) return true;
            return CanUseBoatIndex(boatIdx, notify);
        }

        public static bool CanUseDockMooring(GPButtonDockMooring dock, PickupableItem item = null, bool notify = true)
        {
            if (item != null && !CanUsePickup(item, notify))
                return false;
            if (dock == null) return true;
            if (!CanUseBoat(dock.transform, notify))
                return false;
            if (dock.spring != null && dock.spring.connectedBody != null)
                return CanUseBoat(dock.spring.connectedBody.transform, notify);
            return true;
        }

        public static bool CanUseBoat(Component target, bool notify = true)
        {
            if (target == null) return true;
            return CanUseBoat(target.transform, notify);
        }

        public static bool CanUseAnchor(Anchor anchor, bool notify = true)
        {
            if (anchor == null) return true;
            ConfigurableJoint joint = anchor.GetComponent<ConfigurableJoint>();
            if (joint != null && joint.connectedBody != null)
                return CanUseBoat(joint.connectedBody.transform, notify);
            return CanUseBoat(anchor.transform, notify);
        }

        public static bool CanUseRope(PickupableBoatMooringRope rope, bool notify = true)
        {
            if (rope == null) return true;
            Rigidbody body = rope.GetBoatRigidbody();
            if (body != null)
                return CanUseBoat(body.transform, notify);
            return CanUseBoat(rope.transform, notify);
        }

        public static bool CanUsePickup(PickupableItem item, bool notify = true)
        {
            if (item == null) return true;
            if (item is Anchor anchor)
                return CanUseAnchor(anchor, notify);
            if (item is PickupableBoatMooringRope rope)
                return CanUseRope(rope, notify);
            if (item is MooringRopeLengthAdjuster)
                return CanUseBoat(item.transform, notify);
            return true;
        }

        public static bool CanUseBoatIndex(ushort boatIndex, bool notify = true)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || !coop.IsDedicatedActive || coop.Dedicated == null)
                return true;
            if (coop.Dedicated.CanInteractWithBoat(boatIndex))
                return true;

            if (notify && Time.unscaledTime >= _nextNoticeAt)
            {
                _nextNoticeAt = Time.unscaledTime + 2f;
                bool privateOwner = coop.Dedicated.TryGetBoatOwner(boatIndex, out var ownerDto) && ownerDto.PrivateControls;
                CoopBehaviour.Notice(privateOwner
                    ? "Controls are locked to the vessel owner."
                    : "This vessel is locked to another crew.");
            }
            return false;
        }
    }
}
