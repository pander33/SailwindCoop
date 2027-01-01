using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class DedicatedBoatAccess
    {
        private static float _nextNoticeAt;
        private static float _nextRefitNoticeAt;

        internal static bool IsBoatDoor(GoPointerButton button) =>
            button is GPButtonTrapdoor || (button is GPButtonHouseDoor door && HouseDoorSync.IsCabin(door));

        internal static bool BlocksLocalHatch(GoPointerButton button) =>
            InteractionContext.HasInput && !InteractionContext.Suppressed && IsBoatDoor(button) &&
            !CanUseBoat(button, allowUnowned: true);

        public static bool CanUseBoat(Transform target, bool notify = true, bool allowUnowned = false)
        {
            if (target == null) return true;
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || !coop.IsDedicatedActive || coop.Dedicated == null)
                return true;

            return CanUseBoatIndex(FindVessel(target), notify, allowUnowned);
        }

        public static bool CanRefitBoat(Transform target, bool notify = true)
        {
            if (target == null) return true;
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || !coop.IsDedicatedActive || coop.Dedicated == null)
                return true;

            return CanRefitBoatIndex(FindVessel(target), notify);
        }

        private static ushort FindVessel(Transform target)
        {
            for (Transform t = target; t != null; t = t.parent)
            {
                ushort candidate = BoatLocator.IndexOf(t);
                if (candidate != BoatLocator.NoBoat) return candidate;
            }
            for (Transform t = target; t != null; t = t.parent)
            {
                var saveable = t.GetComponent<SaveableObject>();
                if (saveable != null && (saveable.customization != null || t.GetComponent<SaveableBoatCustomization>() != null) &&
                    saveable.sceneIndex > 0 && saveable.sceneIndex < BoatLocator.NoBoat)
                    return (ushort)saveable.sceneIndex;
            }
            return BoatLocator.NoBoat;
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

        public static bool CanUseBoat(Component target, bool notify = true, bool allowUnowned = false)
        {
            if (target == null) return true;
            if (target is MooringRopeLengthAdjuster adjuster)
                return CanUsePickup(adjuster, notify);
            if (target is GPButtonSteeringWheel wheel && wheel.attachedRudder != null &&
                wheel.attachedRudder.connectedBody != null && SessionGateway.IsDedicatedActive)
            {
                ushort boatIndex = FindVessel(wheel.attachedRudder.connectedBody.transform);
                if (boatIndex != BoatLocator.NoBoat)
                    return CanUseBoatIndex(boatIndex, notify, allowUnowned);
            }
            return CanUseBoat(target.transform, notify, allowUnowned);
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
            if (item is MooringRopeLengthAdjuster adjuster)
                return adjuster.mooringRope != null ? CanUseRope(adjuster.mooringRope, notify) :
                    CanUseBoat(adjuster.boatAttachment != null ? adjuster.boatAttachment : adjuster.transform, notify);
            return true;
        }

        public static bool CanUseBoatIndex(ushort boatIndex, bool notify = true, bool allowUnowned = false)
        {
            if (boatIndex == BoatLocator.NoBoat || boatIndex == 0) return true;
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || !coop.IsDedicatedActive || coop.Dedicated == null)
                return true;
            if (!allowUnowned && BoatLocator.FindByIndex(boatIndex, out bool unowned) != null && unowned)
            {
                if (notify && Time.unscaledTime >= _nextNoticeAt)
                {
                    _nextNoticeAt = Time.unscaledTime + 2f;
                    CoopBehaviour.Notice("Purchase this boat before using its controls.");
                }
                return false;
            }
            if (coop.Dedicated.CanInteractWithBoat(boatIndex))
                return true;

            if (notify && Time.unscaledTime >= _nextNoticeAt)
            {
                _nextNoticeAt = Time.unscaledTime + 2f;
                if (coop.Dedicated.TryGetBoatOwner(boatIndex, out var owner))
                    CoopBehaviour.Notice(owner.PrivateControls ? "Controls are locked to the vessel owner." :
                        "This vessel is locked to another crew.");
                else
                    CoopBehaviour.Notice("Waiting for vessel ownership.");
            }
            return false;
        }

        public static bool CanRefitBoatIndex(ushort boatIndex, bool notify = true)
        {
            if (boatIndex == BoatLocator.NoBoat || boatIndex == 0) return true;
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || !coop.IsDedicatedActive || coop.Dedicated == null)
                return true;
            if (BoatLocator.FindByIndex(boatIndex, out bool unowned) != null && unowned)
            {
                ShowRefitNotice(notify, "Purchase this boat before refitting it.");
                return false;
            }
            if (coop.Dedicated.CanRefitBoat(boatIndex, out bool lockedToPersonalOwner, out bool waitingForOwnership))
                return true;

            string reason = waitingForOwnership
                ? "Waiting for vessel ownership."
                : lockedToPersonalOwner
                    ? "Refitting is locked to the vessel owner."
                    : "Only the vessel's crew can refit this boat.";
            ShowRefitNotice(notify, reason);
            return false;
        }

        internal static void ShowRefitNotice(bool notify, string text)
        {
            if (!notify || string.IsNullOrEmpty(text)) return;
            CoopBehaviour.Notice(text);
            if (Time.unscaledTime < _nextRefitNoticeAt) return;
            _nextRefitNoticeAt = Time.unscaledTime + 0.5f;
            try
            {
                if (NotificationUi.instance != null)
                    NotificationUi.instance.ShowNotification(text);
            }
            catch { }
        }
    }
}
