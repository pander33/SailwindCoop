using System;
using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // Sailwind 1.0.3 Steam build 27456040. This adapter does not install
        // hooks or write any item state. Activate it only together with a
        // verified native hit capture and authoritative placement/receipt lane.
        private static class NativeWallAbi
        {
            private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
            internal static readonly bool Matches = typeof(ShipItem).Module.ModuleVersionId ==
                new Guid("4faf6eb3-f8f7-4713-af9c-79463d20a494");
            internal static readonly FieldInfo AttachPosition = typeof(ShipItem).GetField("attachPos", Fields);
            internal static readonly FieldInfo AttachRotation = typeof(ShipItem).GetField("attachRot", Fields);
            internal static readonly FieldInfo InRange = typeof(ShipItem).GetField("inRangeOfWall", Fields);
            internal static readonly FieldInfo EmbarkCollider = typeof(ShipItem).GetField("currentBoatCollider", Fields);
        }

        // Only a committed, typed wall record can supply this to
        // pickup. Do not construct it from saved poses or Attached alone.
        internal readonly struct ConfirmedNativeWall
        {
            internal readonly NativeWallBasis Basis;
            internal readonly Vector3 LocalPosition;
            internal readonly Quaternion LocalRotation;
            internal ConfirmedNativeWall(NativeWallBasis basis, Vector3 localPosition, Quaternion localRotation)
            { Basis = basis; LocalPosition = localPosition; LocalRotation = localRotation; }
        }

        internal sealed class NativeWallObservation
        {
            internal readonly NativeWallWitnessGate Gate;
            internal readonly ShipItem Item;
            internal readonly GoPointer Actor;
            internal readonly Transform Hull, Walk;
            internal readonly ItemRigidbody Proxy;
            internal readonly Collider Contact; // mount only; not a persistent ID
            internal readonly Vector3 LocalPosition;
            internal readonly Quaternion LocalRotation;

            internal NativeWallObservation(NativeWallWitnessGate gate, ShipItem item, GoPointer actor, Transform hull,
                Transform walk, ItemRigidbody proxy, Collider contact, Vector3 localPosition, Quaternion localRotation)
            {
                Gate = gate; Item = item; Actor = actor; Hull = hull; Walk = walk; Proxy = proxy;
                Contact = contact; LocalPosition = localPosition; LocalRotation = localRotation;
            }
        }

        private NativeWallObservation _wallPreview;

        private bool TryGetHeldWallBasis(ShipItem item, out NativeWallBasis basis)
        {
            basis = default;
            return item != null && item.currentActualBoat != null &&
                TrySharedIdentity(item, out int id, out int prefab) && NativeWallPrefabs.Supports(prefab) &&
                NativeLampSession.TryWallHand(BoatLocator.IndexOf(item.currentActualBoat), id, prefab,
                    GetTrackedRevision(id), out basis);
        }

        internal void CaptureNativeWallPreview(ShipItem item, RaycastHit actualHit)
        {
            _wallPreview = null;
            if (NativeLampSession?.UsesNativeWalls != true || InteractionContext.Suppressed ||
                item == null || item.held == null || !item.sold || item.nailed || item.forceDisableRedOutline ||
                !WallSupportsContact(item.currentWalkCol, actualHit.collider) || !TryGetHeldWallBasis(item, out var basis))
                return;
            _wallPreview = ObserveNativeWallPreview(item, item.held, basis, actualHit);
        }

        internal bool TakeNativeWallRelease(GoPointer pointer)
        {
            var observed = _wallPreview;
            _wallPreview = null;
            var session = NativeLampSession;
            if (session?.UsesNativeWalls != true || InteractionContext.Suppressed || pointer == null ||
                !(pointer.GetHeldItem() is ShipItem item) || !item.wallAttachment || !item.sold ||
                !NativeWallPrefabs.Supports(PrefabIndexOf(item))) return false;
            if (session.WallActionPending)
            {
                Runtime.CoopBehaviour.Instance?.ShowToast("Waiting for the server to confirm the wall placement.", 2f);
                return true;
            }
            if (item.currentActualBoat == null || item.forceDisableRedOutline ||
                NativeWallAbi.InRange?.GetValue(item) is not bool hasPreview || !hasPreview) return false;
            // The preview asks for proof before F. If it is still outstanding,
            // request/refresh it here as well, but never replay this press later
            // against a different cursor, held item, collider, or scope.
            if (!TryGetHeldWallBasis(item, out var basis))
            {
                Runtime.CoopBehaviour.Instance?.ShowToast("Checking wall placement. Keep aiming and press F again.", 3f);
                return true;
            }
            if (observed == null || observed.Actor != pointer || observed.Item != item ||
                !ArmNativeWallRelease(observed, basis, true) ||
                !session.RequestNativeWall(new NativeWallChange(NativeWallAction.Place, NativeWallFrame.VesselWalkColV1,
                    basis, new NativeWallHullPose(observed.LocalPosition, observed.LocalRotation))))
                Runtime.CoopBehaviour.Instance?.ShowToast("Wall placement was not confirmed. Aim at the wall and press F again.", 3f);
            return true; // Do not fall back to the generic Attached bit.
        }

        private void RequestWallPickup(GoPointer pointer, ShipItem item, NativeFittingSeed seed)
        {
            var session = NativeLampSession;
            var authority = Runtime.CoopBehaviour.Instance?.Authority;
            if (session?.UsesNativeWalls != true || authority == null || seed.Nailed || pointer == null ||
                HeldItem() != null || _gp != pointer ||
                session.NeedsNativeEndpoint(seed.Item) || session.WallActionPending ||
                seed.Kind != NativeFittingKind.Wall) return;
            var basis = new NativeWallBasis(session.SessionId, session.WorldEpoch, seed.Vessel, seed.Boat,
                seed.Generation, authority.ActiveBubbleId, authority.ActiveBubbleEpoch, (int)seed.Item, seed.Prefab,
                seed.Revision, seed.Life);
            var confirmed = new ConfirmedNativeWall(basis, seed.Pose.Position, seed.Pose.Rotation);
            if (ArmNativeWallPickup(item, pointer, basis, confirmed) != null)
                session.RequestNativeWall(new NativeWallChange(NativeWallAction.Detach, NativeWallFrame.VesselWalkColV1,
                    basis, seed.Pose));
        }

        // Must receive the original RaycastHit from the successful
        // ShipItem.Update preview branch, not from a new raycast on old poses.
        internal NativeWallObservation ObserveNativeWallPreview(ShipItem item, GoPointer actor,
            NativeWallBasis basis, RaycastHit actualHit)
        {
            if (!TryResolveNativeWallBasis(item, actor, basis, out var hull, out var walk, out var proxy) ||
                !WallActorHolds(actor, item) || proxy.attached || item.forceDisableRedOutline ||
                !WallSupportsContact(walk, actualHit.collider) || !(actualHit.distance >= .1f && actualHit.distance <= 1.3f) ||
                NativeWallAbi.InRange?.GetValue(item) is not bool hasPreview || !hasPreview ||
                NativeWallAbi.AttachPosition?.GetValue(item) is not Vector3 pos ||
                NativeWallAbi.AttachRotation?.GetValue(item) is not Quaternion rot ||
                !WallNearPosition(pos, actualHit.point) ||
                !(Vector3.Dot(rot * Vector3.forward, -actualHit.normal) >= .999f))
                return null;

            // The real game renders hull-local corresponding to the walk
            // copy. Never capture the stale visual/held transform in its place.
            Vector3 local = walk.InverseTransformPoint(pos);
            Quaternion localRot = Quaternion.Inverse(walk.rotation) * rot;
            if (!WallValidLocalPose(local, localRot)) return null;
            return new NativeWallObservation(new NativeWallWitnessGate(basis, NativeWallAction.Place, Time.frameCount,
                initialEvidence: true), item, actor, hull, walk, proxy, actualHit.collider, local, localRot);
        }

        // Call before ShipItem.OnDrop, from a positively identified release
        // branch of the local GoPointer.LateUpdate, never the generic drop hook.
        internal bool ArmNativeWallRelease(NativeWallObservation observed, NativeWallBasis current, bool exactReleaseSite) =>
            observed != null && observed.Gate.ArmRelease(current, Time.frameCount,
                exactReleaseSite && InteractionContext.HasInput && SameNativeWallBasis(observed, current) &&
                WallActorHolds(observed.Actor, observed.Item) && !observed.Proxy.attached &&
                !observed.Item.forceDisableRedOutline && WallSupportsContact(observed.Walk, observed.Contact));

        // Enter before the pointer clears its hand and before the ordinary
        // NotifyDrop callback moves the visual/physics proxy for replication.
        internal bool ObserveNativeWallDropWrite(NativeWallObservation observed, NativeWallBasis current, bool ranOriginal) =>
            observed != null && observed.Gate.ObserveNativeAttach(current, Time.frameCount,
                ranOriginal && InteractionContext.HasInput && SameNativeWallBasis(observed, current) &&
                WallActorHolds(observed.Actor, observed.Item) && WallSupportsContact(observed.Walk, observed.Contact) &&
                WallProxyMatches(observed));

        // True yields a local candidate only. No sending, moving or committing.
        internal bool CompleteNativeWallDrop(NativeWallObservation observed, NativeWallBasis current, bool ranOriginal) =>
            observed != null && observed.Gate.CompleteDrop(current, Time.frameCount,
                ranOriginal && InteractionContext.HasInput && SameNativeWallBasis(observed, current) &&
                observed.Actor.GetHeldItem() == null && observed.Item.held == null &&
                WallSupportsContact(observed.Walk, observed.Contact) && WallProxyMatches(observed));

        internal NativeWallObservation ArmNativeWallPickup(ShipItem item, GoPointer actor, NativeWallBasis current,
            ConfirmedNativeWall confirmed)
        {
            if (!InteractionContext.HasInput || !confirmed.Basis.Matches(current) ||
                !WallValidLocalPose(confirmed.LocalPosition, confirmed.LocalRotation) ||
                !TryResolveNativeWallBasis(item, actor, current, out var hull, out var walk, out var proxy) ||
                actor.GetHeldItem() != null || item.held != null || !proxy.attached)
                return null;
            var observed = new NativeWallObservation(new NativeWallWitnessGate(current, NativeWallAction.Detach,
                Time.frameCount, initialEvidence: true), item, actor, hull, walk, proxy, null,
                confirmed.LocalPosition, confirmed.LocalRotation);
            return WallProxyMatches(observed) ? observed : null;
        }

        internal bool CompleteNativeWallPickup(NativeWallObservation observed, NativeWallBasis current, bool ranOriginal) =>
            observed != null && observed.Gate.CompletePickup(current, Time.frameCount,
                ranOriginal && InteractionContext.HasInput && SameNativeWallBasis(observed, current) &&
                WallActorHolds(observed.Actor, observed.Item) && !observed.Proxy.attached);

        private bool SameNativeWallBasis(NativeWallObservation observed, NativeWallBasis current) =>
            TryResolveNativeWallBasis(observed.Item, observed.Actor, current, out var hull, out var walk, out var proxy) &&
            hull == observed.Hull && walk == observed.Walk && proxy == observed.Proxy;

        private bool TryResolveNativeWallBasis(ShipItem item, GoPointer actor, NativeWallBasis basis,
            out Transform hull, out Transform walk, out ItemRigidbody proxy)
        {
            hull = walk = null; proxy = null;
            var coop = Runtime.CoopBehaviour.Instance;
            var dedicated = coop?.Dedicated;
            var authority = coop?.Authority;
            if (!NativeWallAbi.Matches || !basis.IsValid ||
                InteractionContext.Suppressed || !GameState.playing || GameState.currentlyLoading ||
                GameState.waitingForShift || CoordSpace.ShiftingThisFrame || actor == null ||
                coop?.IsDedicatedPlaying != true || coop.ClientAwaitingWorldSync ||
                dedicated == null || !dedicated.IsConnected || dedicated.SessionId != basis.Session ||
                dedicated.WorldEpoch != basis.World || authority == null || !authority.HasBubbleAssignment ||
                authority.ActiveBubbleId != basis.Bubble || authority.ActiveBubbleEpoch != basis.Epoch ||
                item == null || !item.wallAttachment || !item.sold || item.nailed ||
                !_byItem.TryGetValue(item, out var entry) || !IsCurrentItemEntry(entry) ||
                entry.InstanceId != basis.Item || entry.PrefabIndex != basis.Prefab ||
                InstanceIdOf(item) != basis.Item || PrefabIndexOf(item) != basis.Prefab ||
                !ItemDedicatedBridge.IsAuthoritativeLiveItem(basis.Item) || GetTrackedRevision(basis.Item) != basis.Revision ||
                !SessionGateway.IsDedicatedBubbleBoat(_net, basis.Boat) || DeckAuthorityHeld(entry) ||
                !dedicated.Bubbles.TryGetKnownVesselState(basis.Boat, out var known) || known == null ||
                known.VesselId != basis.Vessel || known.Generation != basis.Generation ||
                BoatGenerationBook.Session.Compare(basis.Boat, basis.Generation) != GenerationOrder.Current ||
                CargoPortOf(item) >= 0 || CrateIdOf(item) != 0 || ItemComponents.InStove(item) ||
                IsHanging(item) || HooksHangMoreCompat.IsAttached(item)) return false;

            hull = item.currentActualBoat;
            walk = item.currentWalkCol;
            proxy = item.itemRigidbodyC;
            var embark = NativeWallAbi.EmbarkCollider?.GetValue(item) as Collider;
            return hull != null && walk != null && proxy != null && proxy.GetBody() != null &&
                hull == BoatLocator.FindByIndex(basis.Boat) && LocalPlayerBoat() == hull &&
                item.transform.parent == hull && proxy.transform.parent == walk && !proxy.inStove &&
                proxy.GetCurrentInventorySlot() == null && proxy.GetCurrentBox() == null &&
                embark != null && embark.transform.parent == hull &&
                embark.GetComponent<BoatEmbarkCollider>()?.walkCollider == walk;
        }

        private static bool WallSupportsContact(Transform walk, Collider contact) =>
            walk != null && contact != null && contact.enabled && !contact.isTrigger &&
            (contact.transform == walk || contact.transform.IsChildOf(walk)) &&
            contact.GetComponentInParent<ItemRigidbody>() == null && contact.GetComponentInParent<ShipItem>() == null &&
            contact.GetComponentInParent<CharacterController>() == null;

        private static bool WallActorHolds(GoPointer actor, ShipItem item) =>
            actor.GetHeldItem() == item && item.held == actor;

        private static bool WallProxyMatches(NativeWallObservation observed)
        {
            var proxy = observed.Proxy.transform;
            var localPosition = observed.Walk.InverseTransformPoint(proxy.position);
            var localRotation = Quaternion.Inverse(observed.Walk.rotation) * proxy.rotation;
            return observed.Proxy.attached && WallValidLocalPose(localPosition, localRotation) &&
                WallNearPosition(localPosition, observed.LocalPosition) &&
                Mathf.Abs(Quaternion.Dot(localRotation, observed.LocalRotation)) >= .99999f;
        }

        private static bool WallNearPosition(Vector3 a, Vector3 b) => (a - b).sqrMagnitude <= .000004f;
        private static bool WallValidLocalPose(Vector3 pos, Quaternion rot)
        {
            float norm = Quaternion.Dot(rot, rot);
            return pos.sqrMagnitude < 1024f * 1024f && norm >= .999f && norm <= 1.001f;
        }
    }
}
