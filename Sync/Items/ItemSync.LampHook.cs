using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private readonly Dictionary<ShipItem, ShipItemLampHook> _pendingLegacyLampHooks =
            new Dictionary<ShipItem, ShipItemLampHook>();
        private readonly List<ShipItem> _pendingLegacyLampScratch = new List<ShipItem>();

        private bool LegacyLampBond(ShipItem lamp, ShipItemLampHook hook)
            => IsVanillaLampSocket(hook) && lamp != null &&
                !BlocksNativeLampLegacyItem(InstanceIdOf(lamp)) &&
                !BlocksNativeLampLegacyItem(InstanceIdOf(hook)) &&
                !HooksHangMoreCompat.IsAttached(lamp) && HasVerifiedNativeLampHook(lamp, hook);

        private bool LegacyHookFrame(ShipItemLampHook hook, out CoordFrame frame, out ushort index)
        {
            frame = CoordFrame.World;
            index = BoatLocator.NoBoat;
            var hull = ParentBoat(hook.transform) ?? hook.currentActualBoat;
            if (hull == null) return true;
            index = BoatLocator.IndexOf(hull);
            if (index == BoatLocator.NoBoat || !SessionGateway.IsDedicatedBubbleBoat(index) ||
                DeckAuthorityHeld(index)) return false;
            frame = CoordFrame.Boat;
            return true;
        }

        private void EncodeLegacyHookPose(ShipItem lamp, CoordFrame frame, ushort index,
            out Vector3 pos, out Quaternion rotation)
        {
            var hull = frame == CoordFrame.Boat ? BoatLocator.FindByIndex(index) : null;
            if (hull != null)
            {
                pos = hull.InverseTransformPoint(lamp.transform.position);
                rotation = Quaternion.Inverse(hull.rotation) * lamp.transform.rotation;
            }
            else
            {
                pos = CoordSpace.Ready ? CoordSpace.LocalToReal(lamp.transform.position) : lamp.transform.position;
                rotation = lamp.transform.rotation;
            }
        }

        private bool PublishLegacyHookAttachment(ItemEntry e, ShipItemLampHook hook)
        {
            var lamp = e.Item;
            if (!LegacyLampBond(lamp, hook) || !LegacyHookFrame(hook, out var frame, out ushort index)) return false;
            // The native joint sets attachment flags but the visual snaps in LateUpdate.
            // Publish neither the previous hand coordinates nor the pointer's boat.
            SnapHangableToHook(lamp, hook);
            if (frame == CoordFrame.Boat)
            {
                EnsureBoatParentState(lamp, index);
                if (lamp.currentActualBoat != BoatLocator.FindByIndex(index) || lamp.currentWalkCol == null) return false;
            }
            else if (lamp.currentActualBoat != null)
                EnsureWorldParentState(lamp);
            if (!LegacyLampBond(lamp, hook)) return false;
            RestoreHiddenVisualsOnly(lamp);
            RestoreInteractableLayer(lamp);
            SetRootCollider(lamp, true);
            var proxy = lamp.GetItemRigidbody();
            ComputeProxyPoseForItem(lamp, out var proxyPos, out var proxyRot);
            proxy.transform.SetPositionAndRotation(proxyPos, proxyRot);
            // Preserve native hanging flags, proxy kinematics and the established joint;
            // unlike a generic wall placement it is not a loose body.
            ClearClientHeldPose(e);
            e.WasActive = false;
            var state = BuildState(e, _clock.ServerTick);
            state.HolderNetId = 0;
            state.Attached = true;
            state.Frame = frame;
            state.BoatIndex = index;
            EncodeLegacyHookPose(lamp, frame, index, out state.Pos, out state.Rot);
            state.Vel = Vector3.zero;
            RecordHostSentPose(e, state, clearDeferredFar: true);
            SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
            _pendingLegacyLampHooks.Remove(lamp);
            return true;
        }

        private void TickLegacyHooks()
        {
            if (_pendingLegacyLampHooks.Count == 0) return;
            foreach (var lamp in _pendingLegacyLampHooks.Keys) _pendingLegacyLampScratch.Add(lamp);
            try
            {
                foreach (var lamp in _pendingLegacyLampScratch)
                {
                    if (!_pendingLegacyLampHooks.TryGetValue(lamp, out var hook)) continue;
                    if (!LegacyLampBond(lamp, hook) || !_byItem.TryGetValue(lamp, out var entry))
                        _pendingLegacyLampHooks.Remove(lamp);
                    else PublishLegacyHookAttachment(entry, hook);
                }
            }
            finally { _pendingLegacyLampScratch.Clear(); }
        }

        internal ShipItem LegacyHookOccupant(ShipItemLampHook hook)
        {
            if (!IsHostSession || !IsVanillaLampSocket(hook) ||
                BlocksNativeLampLegacyItem(InstanceIdOf(hook))) return null;
            var proxy = hook.GetItemRigidbody();
            var joint = proxy != null ? proxy.GetComponent<ConfigurableJoint>() : null;
            var attached = joint != null && joint.connectedBody != null
                ? joint.connectedBody.GetComponent<ItemRigidbody>()?.GetShipItem() : null;
            return LegacyLampBond(attached, hook) ? attached : null;
        }

        internal void ReleaseLegacyHookOccupant(ShipItemLampHook hook)
        {
            var lamp = LegacyHookOccupant(hook);
            if (lamp == null) return;
            DisconnectHangable(lamp);
            PublishReleasedLegacyHookOccupant(lamp);
        }

        internal void PublishReleasedLegacyHookOccupant(ShipItem lamp)
        {
            if (lamp == null || LocalHand(lamp) || BlocksNativeLampLegacyItem(InstanceIdOf(lamp)) ||
                ReadVanillaLampSocketClaim(lamp) != null || !_byItem.TryGetValue(lamp, out var entry)) return;
            _pendingLegacyLampHooks.Remove(lamp);
            ResetItemPose(entry);
            var frame = lamp.currentActualBoat != null ? CoordFrame.Boat : CoordFrame.World;
            EnterFreeDynamic(lamp, frame, Vector3.zero, "legacy hook removed");
            var state = BuildState(entry, _clock.ServerTick);
            RecordHostSentPose(entry, state, clearDeferredFar: true);
            SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        private static bool IsVanillaLampSocket(ShipItemLampHook hook)
            => hook != null && hook.GetType() == typeof(ShipItemLampHook);

        private static Vector3 NativeHangPosition(ShipItemLampHook hook)
            => hook.transform.position - hook.transform.forward * 0.128f;

        private static ShipItemLampHook ReadVanillaLampSocketClaim(ShipItem item)
        {
            var hangable = item != null ? item.GetComponent<HangableItem>() : null;
            if (hangable == null) return null;
            var collider = ItemComponents.Read<Collider>(hangable, "currentHook");
            var hook = collider != null ? collider.GetComponent<ShipItemLampHook>() : null;
            return IsVanillaLampSocket(hook) ? hook : null;
        }

        // Vanilla IsHanging checks only the collider pointer. ConnectJoint can
        // set it before discovering the socket is occupied. Inspect the actual
        // joint on the exact hook's proxy and the exact attached item's body.
        private static bool HasVerifiedNativeLampHook(ShipItem item, ShipItemLampHook hook)
        {
            if (!IsVanillaLampSocket(hook) || ReadVanillaLampSocketClaim(item) != hook) return false;
            // GetItemRigidbody dereferences a transform that can still be absent during cold load.
            var hookProxy = hook.itemRigidbodyC;
            var itemProxy = item.itemRigidbodyC;
            var body = itemProxy != null ? itemProxy.GetBody() : null;
            if (hookProxy == null || body == null) return false;
            var joints = hookProxy.GetComponents<ConfigurableJoint>();
            return joints.Length == 1 && joints[0] != null && joints[0].connectedBody == body;
        }

        // An unbacked pointer must not call native DisconnectJoint: that would
        // remove the hook's real joint, potentially belonging to another item.
        private static bool ClearUnbackedNativeLampClaim(ShipItem item)
        {
            var hook = ReadVanillaLampSocketClaim(item);
            if (hook == null || HasVerifiedNativeLampHook(item, hook)) return false;
            var hangable = item.GetComponent<HangableItem>();
            ItemComponents.Set(hangable, "currentHook", null);
            return true;
        }

        private static bool TryReplayVanillaLampSocket(ShipItem item, ShipItemLampHook hook)
        {
            if (HasVerifiedNativeLampHook(item, hook)) return true;
            var hookProxy = hook.GetItemRigidbody();
            var itemProxy = item.GetItemRigidbody();
            if (hookProxy == null || hookProxy.GetBody() == null || itemProxy == null || itemProxy.GetBody() == null ||
                hookProxy.GetComponent<ConfigurableJoint>() != null) return false;
            ClearUnbackedNativeLampClaim(item);
            try
            {
                // A patched click can return true without ever making a native joint.
                hook.OnItemClick(item);
                return HasVerifiedNativeLampHook(item, hook);
            }
            finally
            {
                RestoreFailedNativeLampAttempt(item, hook, hookProxy);
            }
        }

        private static void RestoreFailedNativeLampAttempt(ShipItem item, ShipItemLampHook hook, ItemRigidbody hookProxy)
        {
            // The preflight required no joint. Roll back only an empty new
            // joint with this item's claim; never touch a connected joint.
            if (hookProxy != null && ReadVanillaLampSocketClaim(item) == hook)
            {
                var halfBorn = hookProxy.GetComponents<ConfigurableJoint>();
                if (halfBorn.Length == 1 && halfBorn[0] != null && halfBorn[0].connectedBody == null)
                    hook.RemoveJoint();
            }
            ClearUnbackedNativeLampClaim(item);
        }
    }
}
