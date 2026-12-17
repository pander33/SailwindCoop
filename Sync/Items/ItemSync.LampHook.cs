using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private static bool IsVanillaLampSocket(ShipItemLampHook hook)
            => hook != null && hook.GetType() == typeof(ShipItemLampHook);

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
            var hookProxy = hook.GetItemRigidbody();
            var itemProxy = item.GetItemRigidbody();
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
