using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // A missing endpoint may be created only from the same authoritative
        // seed as the bond. No prefab matching, local ID remap, inventory pop,
        // new raycast to infer an old pose, or restoring from legacy Attached.
        internal NativeFittingResult ProjectNativeFitting(NativeFittingSeed seed)
        {
            var s = NativeLampSession;
            if (s?.UsesNativeWalls != true || !NativeWallAbi.Matches || !seed.IsValid)
                return NativeFittingResult.Conflict;
            int id = (int)seed.Item;
            if (!_baselineReady || !CoordSpace.Ready || !GameState.playing || GameState.currentlyLoading ||
                GameState.waitingForShift || CoordSpace.ShiftingThisFrame ||
                !s.Bubbles.TryGetKnownVesselState(seed.Boat, out var vessel) || vessel == null)
                return NativeFittingResult.Waiting;
            if (vessel.VesselId != seed.Vessel || vessel.PrefabIndex != seed.Hull || vessel.Generation != seed.Generation ||
                BoatGenerationBook.Session.Compare(seed.Boat, seed.Generation) == GenerationOrder.Past ||
                _tombstones.Contains(id) || _localClaimed.Contains(id) || _serverBeltIds.Contains(id) ||
                GetTrackedRevision(id) > seed.Revision ||
                s.ItemLedger.TryGet(seed.Item, out var known) && (known.IsTombstone || known.Revision > seed.Revision ||
                    known.Revision == seed.Revision && (known.BoatIndex != seed.Boat || known.ParentItemId != seed.Parent)))
                return NativeFittingResult.Conflict;
            var boat = BoatLocator.FindByIndex(seed.Boat);
            if (boat == null || BoatGenerationBook.Session.Get(seed.Boat) != seed.Generation)
                return NativeFittingResult.Waiting;
            try
            {
                using (InteractionContext.Begin(InteractionSource.Baseline))
                {
                    if (!_byInstanceId.TryGetValue(id, out var entry))
                    {
                        // Don't invent a local pickup from a stale grant. For an
                        // observer, however, the same exact detached item can
                        // load after the event and adopt the remote hand.
                        if (seed.Kind == NativeFittingKind.Hand && seed.Holder == SessionGateway.LocalNetId())
                            return NativeFittingResult.Conflict;
                        if (Camera.main == null ||
                            !WirePoseInReach(CoordFrame.Boat, seed.Boat, seed.Pose.Position, Camera.main.transform.position) ||
                            _projectionLosses.TryGet(id, out var loss) && (loss.PrefabIndex != seed.Prefab ||
                                loss.MinimumRevision > seed.Revision || Time.unscaledTime < loss.ReadyAt) ||
                            SaveablePrefab.existingInstanceIds?.Contains(id) == true || CachedLocalItemIds().Contains(id)) return NativeFittingResult.Waiting;
                        foreach (var other in ShipItemRegistry.Active())
                            if (other != null && InstanceIdOf(other) == id) return NativeFittingResult.Waiting;
                        var created = SpawnClientItem(id, seed.Prefab, CoordFrame.Boat, seed.Boat, seed.Pose.Position,
                            seed.Pose.Rotation, seed.Amount, seed.Health, true, seed.Nailed);
                        if (created == null) return NativeFittingResult.Waiting;
                        SetRemoteInventoryVisual(created, hidden: true);
                        SetPuppet(created, true);
                        RecordHostSharedId(id);
                        entry = BindClientSpawn(created, id, seed.Prefab);
                        if (entry == null || entry.Item != created)
                        {
                            _destroyingItems.Add(created);
                            UnityEngine.Object.Destroy(created.gameObject);
                            return NativeFittingResult.Conflict;
                        }
                        entry.Revision = seed.Revision;
                        _projectionLosses.Remove(id);
                        return NativeFittingResult.Waiting; // native Start must construct the proxy
                    }
                    if (!IsCurrentItemEntry(entry)) return NativeFittingResult.Waiting;
                    var item = entry.Item;
                    if (entry.PrefabIndex != seed.Prefab || InPersonalInventory(item) || !item.sold ||
                        ItemComponents.InStove(item) || HooksHangMoreCompat.IsAttached(item) ||
                        CrateIdOf(item) != 0 || CargoPortOf(item) >= 0 || IsOperationCreated(item) ||
                        _pendingClientItems.Contains(item)) return NativeFittingResult.Conflict;
                    var proxy = item.GetItemRigidbody();
                    if (proxy == null || proxy.GetBody() == null || !item.gameObject.activeInHierarchy)
                        return NativeFittingResult.Waiting;
                    if (proxy.GetCurrentInventorySlot() != null || proxy.GetCurrentBox() != null)
                        return NativeFittingResult.Conflict;
                    if (seed.Kind == NativeFittingKind.Wall || seed.Kind == NativeFittingKind.Hand)
                    {
                        if (!item.wallAttachment || IsHanging(item)) return NativeFittingResult.Conflict;
                        if (!ProjectNativeWallTransition(seed, entry, boat, proxy))
                            return NativeFittingResult.Conflict;
                    }
                    else if (seed.Kind == NativeFittingKind.DeckHook)
                    {
                        // Never reposition an existing unmarked hook. A new
                        // replica started at its verified world seed above.
                        if (!(item is ShipItemLampHook hook) || !hook.nailed || !IsVanillaLampSocket(hook) ||
                            NativeLampHookBoat(hook) != seed.Boat || HeldItem() == item || item.held != null)
                            return NativeFittingResult.Conflict;
                    }
                    else if (item.GetComponent<HangableItem>() == null) return NativeFittingResult.Conflict;

                    // An old interpolated pose must not overwrite this cut next frame.
                    if (seed.Kind == NativeFittingKind.Occupant)
                    {
                        // Actual hand/joint changes belong to the verified socket link.
                        CancelPendingDynamic(item);
                        ResetItemPose(entry);
                        ApplyScalarState(item, seed.Amount, seed.Health, true, seed.Nailed);
                        if (item is ShipItemLight light)
                            LightSync.ApplyState(light, seed.Amount >= 1f, seed.Health);
                    }
                    else
                    {
                        ClearNativeFittingPlayback(entry);
                        if (seed.Kind == NativeFittingKind.Hand)
                            PresentNativeFittingHand(entry, seed.Holder);
                        else
                        {
                            if (seed.Kind == NativeFittingKind.DeckHook)
                                ApplyScalarState(item, seed.Amount, seed.Health, true, seed.Nailed);
                            RestoreVerifiedFittingPointer(item);
                        }
                    }
                    ItemComponents.RestoreSavedValues(item, new ItemRecord
                    {
                        ItemId = seed.Item, PrefabIndex = seed.Prefab, Amount = seed.Amount,
                        Health = seed.Health, ExtraValues = seed.Extras,
                    });
                    if (!s.ItemLedger.TryAcceptSnapshot(seed.Item, seed.Revision, seed.Boat, seed.Parent, true))
                        return NativeFittingResult.Conflict;
                    _pendingDedicatedBootstrapSpawns.Remove(id);
                    _pendingBootstrapMemberships.Remove(id);
                    _pendingSpawns.Remove(id); _pendingStates.Remove(id);
                    _restoringItems.Remove(id);
                    _seededServerRevisions[id] = entry.Revision = seed.Revision;
                    entry.AppliedRemoteState = null;
                    s.NoteNativeWallProjected(seed);
                    return NativeFittingResult.Applied;
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[ItemSync] Native fitting not confirmed: " + ex.Message);
                return NativeFittingResult.Conflict;
            }
        }

        private bool ProjectNativeWallTransition(NativeFittingSeed seed, ItemEntry entry, Transform boat, ItemRigidbody proxy)
        {
            var item = entry.Item;
            var session = NativeLampSession;
            bool local = HeldItem() == item;
            if (seed.Kind == NativeFittingKind.Hand)
            {
                if (seed.Holder == SessionGateway.LocalNetId())
                {
                    if (!session.HasWallAction(seed) || HeldItem() != null || _gp == null ||
                        NativeLampClientQualification.PickUpItem == null) return false;
                    NativeLampClientQualification.PickUpItem.Invoke(_gp, new object[] { item });
                    if (_gp.GetHeldItem() != item || item.held != _gp) return false;
                }
                else if (local || item.held != null) return false;
                SetProxyAttached(item, false);
                SetHolder(entry, seed.Holder);
                WindicatorsCompat.SyncVisual(item,
                    remoteHeld: seed.Holder != 0 && seed.Holder != SessionGateway.LocalNetId(),
                    inInventory: false,
                    attached: false);
            }
            else
            {
                var embark = FindBoatEmbarkCollider(boat, item);
                if (embark == null || embark.transform.parent != boat || embark.walkCollider == null ||
                    item.held != null && !local) return false;
                if (local)
                {
                    if (!session.HasWallAction(seed) || item.held == null || item.held.GetHeldItem() != item) return false;
                    var hand = item.held;
                    // OnDrop would read the current cursor's unrelated preview.
                    // Clear only the exact hand; the grant supplies the pose.
                    hand.DropItem();
                    if (hand.GetHeldItem() == item || item.held != null) return false;
                }
                ApplyWirePose(item, CoordFrame.Boat, seed.Boat, seed.Pose.Position, seed.Pose.Rotation,
                    Vector3.zero, seed.Amount, seed.Health, true, seed.Nailed, held: true);
                SetProxyAttached(item, true);
                proxy.GetBody().detectCollisions = true;
                var walk = item.currentWalkCol;
                if (item.currentActualBoat != boat || walk == null || walk != embark.walkCollider ||
                    item.transform.parent != boat || proxy.transform.parent != walk || !proxy.attached ||
                    !WallNearPosition(walk.InverseTransformPoint(proxy.transform.position), seed.Pose.Position) ||
                    Mathf.Abs(Quaternion.Dot(Quaternion.Inverse(walk.rotation) * proxy.transform.rotation,
                        seed.Pose.Rotation)) < .99999f) return false;
                // A wall mark (unlike a lamp hanging from a joint) has a solid
                // native proxy. Cold seeding may have hidden its collider.
                proxy.disableCol = false;
                proxy.ToggleCollider(true);
                InvalidatePuppetState(item);
                SetHolder(entry, 0);
                WindicatorsCompat.SyncVisual(item, remoteHeld: false, inInventory: false, attached: true);
            }
            entry.InventorySlot = -1;
            return true;
        }

        // A simulator confirms existing geometry independently. In particular,
        // it cannot turn another player's proposed point in open air into a
        // wall; the authoritative proof never moves an item or creates a joint.
        internal bool WitnessNativeWall(NativeWallChange change, uint actor, Guid request)
        {
            var s = NativeLampSession;
            var b = change.Basis;
            if (s?.UsesNativeWalls != true || !NativeWallAbi.Matches || !NativeWallFacts.IsValid(change) ||
                !s.Bubbles.TryGetKnownVesselState(b.Boat, out var hull) || hull.VesselId != b.Vessel ||
                hull.Generation != b.Generation || BoatGenerationBook.Session.Get(b.Boat) != b.Generation ||
                !_byInstanceId.TryGetValue(b.Item, out var entry) || !IsCurrentItemEntry(entry) ||
                entry.PrefabIndex != b.Prefab || GetTrackedRevision(b.Item) != b.Revision ||
                !entry.Item.wallAttachment || entry.Item.nailed || !entry.Item.sold ||
                InPersonalInventory(entry.Item) || CrateIdOf(entry.Item) != 0 || CargoPortOf(entry.Item) >= 0)
                return false;
            var item = entry.Item;
            bool own = actor == SessionGateway.LocalNetId();
            if (own && !s.ConfirmsLocalWall(request, change)) return false;
            var boat = BoatLocator.FindByIndex(b.Boat);
            if (boat == null || item.currentActualBoat != boat || item.currentWalkCol == null ||
                item.itemRigidbodyC == null || item.itemRigidbodyC.transform.parent != item.currentWalkCol) return false;
            var walk = item.currentWalkCol;
            if (change.Action == NativeWallAction.Detach)
            {
                var proxy = item.itemRigidbodyC.transform;
                return s.TryGetNativeFitting((uint)b.Item, out var mark) && mark.Kind == NativeFittingKind.Wall &&
                    mark.Revision == b.Revision && mark.Life == b.Lifecycle && mark.Pose.Matches(change.Pose) &&
                    item.itemRigidbodyC.attached && entry.HolderNetId == 0 &&
                    WallNearPosition(walk.InverseTransformPoint(proxy.position), change.Pose.Position) &&
                    Mathf.Abs(Quaternion.Dot(Quaternion.Inverse(walk.rotation) * proxy.rotation, change.Pose.Rotation)) >= .99999f;
            }
            if (item.itemRigidbodyC.attached || (own ? HeldItem() != item : entry.HolderNetId != actor)) return false;
            Vector3 point = walk.TransformPoint(change.Pose.Position);
            Vector3 dir = walk.rotation * change.Pose.Rotation * Vector3.forward;
            var ray = new Ray(point - dir * .03f, dir);
            foreach (var contact in walk.GetComponentsInChildren<Collider>())
                if (WallSupportsContact(walk, contact) && contact.Raycast(ray, out var hit, .06f) &&
                    WallNearPosition(point, hit.point) && Vector3.Dot(dir, -hit.normal) >= .999f) return true;
            return false;
        }
    }
}
