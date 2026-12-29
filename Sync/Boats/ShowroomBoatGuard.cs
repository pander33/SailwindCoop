using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class ShowroomBoatGuard
    {
        // During bootstrap and refresh the scene is provisional, and the previous
        // manifest may still list a sold boat. Recheck once after publication,
        // including inactive hulls whose next DistanceCheck can be 20 seconds away.
        internal static void HoldAfterJoin(CoopBehaviour coop)
        {
            if (coop == null || !coop.IsDedicatedPlaying) return;
            var boats = BoatLocator.FindAllBoats();
            for (int i = 0; i < boats.Count; i++)
            {
                var body = BoatSync.ResolveSaveableBody(boats[i]);
                if (body != null) EnsureHeldIfShowroom(coop, body, body.GetComponent<Rigidbody>());
            }
        }

        internal static bool IsUnownedShowroomBody(CoopBehaviour coop, Transform body, Rigidbody rb, out ushort boatIndex)
        {
            boatIndex = 0;
            if (coop == null || !coop.IsDedicatedPlaying || coop.Dedicated == null || body == null || rb == null)
                return false;
            var so = body.GetComponent<SaveableObject>();
            if (so == null || so.extraSetting || so.sceneIndex <= 0 ||
                DynamicBoatCloneManager.IsClonedSceneIndex(so.sceneIndex) ||
                DynamicBoatCloneManager.IsExpectedClone(so.sceneIndex) ||
                DynamicBoatCloneManager.IsHiddenStoredVanillaBoat(so.sceneIndex))
                return false;
            var boat = body.GetComponent<PurchasableBoat>();
            if (boat == null || boat.isHouse || rb.transform != body ||
                body.GetComponent<NPCBoatController>() != null ||
                coop.Dedicated.Bubbles?.TryGetKnownVesselState((ushort)so.sceneIndex, out _) == true ||
                coop.Boats?.HasVesselAuthority((ushort)so.sceneIndex) == true ||
                coop.Boats?.DrivesBody(rb) == true || coop.Dedicated.FarBoats?.DrivesBody(body) == true)
                return false;
            var horizon = body.GetComponentInChildren<BoatHorizon>(true);
            if (horizon != null && horizon.NPCBoat) return false;
            boatIndex = (ushort)so.sceneIndex;
            return true;
        }

        internal static bool EnsureHeldIfShowroom(CoopBehaviour coop, Transform body, Rigidbody rb)
        {
            var holds = VesselBodyHoldTable.Instance;
            var owner = holds.GetOwner(rb);
            if (owner != BodyHoldOwner.None && owner != BodyHoldOwner.Showroom) return false;
            if (!IsUnownedShowroomBody(coop, body, rb, out ushort index))
            {
                if (owner == BodyHoldOwner.Showroom) ReleaseShowroomIfHeld(rb);
                return false;
            }
            if (owner == BodyHoldOwner.Showroom) return holds.ReassertShowroom(rb);
            return holds.AcquireOrTransfer(rb, body, index, BodyHoldOwner.Showroom);
        }

        internal static void ReleaseShowroomIfHeld(Rigidbody rb)
            => VesselBodyHoldTable.Instance.TryReleaseOwner(rb, BodyHoldOwner.Showroom, out _);
    }
}
