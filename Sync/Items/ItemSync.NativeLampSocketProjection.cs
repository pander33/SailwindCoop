using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class NativeLampClientQualification
    {
        // Release gate: static IL/assets and headless receipts are not a
        // two-client native acceptance run. Do not infer this from Hello.
        internal static readonly bool ValidatedInIsolatedNativeGame = false;
        private static bool? _pinnedAssembly;
        internal static bool MatchesPinnedAssembly()
        {
            if (_pinnedAssembly.HasValue) return _pinnedAssembly.Value;
            try
            {
                using (var stream = File.OpenRead(typeof(ShipItemLampHook).Assembly.Location))
                using (var sha = SHA256.Create())
                    _pinnedAssembly = string.Equals(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", ""),
                        NativeLampSocketCatalog.AssemblySha256, StringComparison.Ordinal);
            }
            catch { _pinnedAssembly = false; }
            return _pinnedAssembly == true;
        }

        internal static readonly MethodInfo PickUpItem = typeof(GoPointer).GetMethod("PickUpItem",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
            new[] { typeof(PickupableItem) }, null);

        internal static bool CanAdvertise =>
            ValidatedInIsolatedNativeGame && ItemPatches.NativeLampHooksInstalled && PickUpItem != null &&
            !HooksHangMoreCompat.IsInstalled && !HelmVRCompat.IsVrActive && MatchesPinnedAssembly();
    }

    public sealed partial class ItemSync
    {
        private Runtime.DedicatedClientSession NativeLampSession => Runtime.CoopBehaviour.Instance?.Dedicated;

        private bool BlocksNativeLampLegacyItem(int id) => id > 0 && NativeLampSession?.GuardsNativeLampPlacement((uint)id) == true;

        private bool BlocksNativeLampLegacyResult(ItemOperationResultMsg operation)
        {
            if (NativeLampSession?.UsesNativeLampSockets != true) return false;
            foreach (int id in operation.Consumed) if (BlocksNativeLampLegacyItem(id)) return true;
            foreach (var row in operation.Created)
                if (BlocksNativeLampLegacyItem(row.State.InstanceId) || BlocksNativeLampLegacyItem(row.State.CrateId)) return true;
            foreach (var row in operation.Changed)
                if (BlocksNativeLampLegacyItem(row.InstanceId) || BlocksNativeLampLegacyItem(row.CrateId)) return true;
            return false;
        }

        internal bool TakeNativeLampLocalClick(ShipItemLampHook hook, PickupableItem held)
        {
            var session = NativeLampSession;
            if (InteractionContext.Suppressed || session?.UsesNativeLampSockets != true ||
                !IsVanillaLampSocket(hook) || !(held is ShipItem item) ||
                !NativeLampSocketCatalog.Matches(PrefabIndexOf(hook), PrefabIndexOf(item)) ||
                item.GetComponent<HangableItem>() == null) return false;
            bool typed = session.TryGetNativeFitting((uint)InstanceIdOf(hook), out var mount) &&
                mount.Kind == NativeFittingKind.Wall;
            if (!typed && !hook.nailed) return false;
            if (typed && !VerifiedWallHook(hook, mount)) return true;
            if (HeldItem() == item && TrySharedIdentity(item, out int childId, out _) &&
                TrySharedIdentity(hook, out int hookId, out _))
                session.RequestNativeLampSocket(NativeLampSocketAction.AttachFromHand, (uint)childId, (uint)hookId,
                    NativeLampHookBoat(hook));
            return true; // Interactive: wait for durable disposition, not a local click result.
        }

        private bool VerifiedWallHook(ShipItemLampHook hook, NativeFittingSeed mount)
        {
            var proxy = hook.GetItemRigidbody();
            var walk = hook.currentWalkCol;
            return mount.Kind == NativeFittingKind.Wall && (uint)InstanceIdOf(hook) == mount.Item &&
                PrefabIndexOf(hook) == mount.Prefab && GetTrackedRevision((int)mount.Item) == mount.Revision &&
                NativeLampSession?.NeedsNativeEndpoint(mount.Item) == false && hook.held == null &&
                NativeLampHookBoat(hook) == mount.Boat && BoatGenerationBook.Session.Get(mount.Boat) == mount.Generation &&
                walk != null && proxy != null && proxy.attached && proxy.transform.parent == walk &&
                WallNearPosition(walk.InverseTransformPoint(proxy.transform.position), mount.Pose.Position) &&
                Mathf.Abs(Quaternion.Dot(Quaternion.Inverse(walk.rotation) * proxy.transform.rotation,
                    mount.Pose.Rotation)) >= .99999f;
        }

        // Generic hammer writes cannot change an active bond outside the
        // typed placement writer. Ordinary loose deck items are unaffected.
        internal bool ProtectNativeFitting(ShipItem item) =>
            item != null && !InteractionContext.Suppressed && NativeLampSession?.UsesNativeLampSockets == true &&
            BlocksNativeLampLegacyItem(InstanceIdOf(item));

        internal bool TakeNativeLampLocalPickup(GoPointer pointer, ShipItem item)
        {
            var session = NativeLampSession;
            if (InteractionContext.Suppressed || session?.UsesNativeLampSockets != true || item == null ||
                !TrySharedIdentity(item, out int id, out _)) return false;
            if (session.WallActionPending) return true;
            if (session.TryGetNativeFitting((uint)id, out var mount) && mount.Kind == NativeFittingKind.Wall)
            {
                try { RequestWallPickup(pointer, item, mount); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[ItemSync] Native wall pickup unavailable: " + e.Message); }
                return true; // Don't consume a typed fixture before durable detach.
            }
            if (session.TryGetNativeLampBinding((uint)id, out var bond) && bond.Disposition == NativeSocketDisposition.Attached)
            {
                if (pointer != null && HeldItem() == null && pointer == _gp)
                    session.RequestNativeLampSocket(NativeLampSocketAction.DetachToHand, bond.Item, bond.Hook, bond.Boat);
                return true;
            }
            return session.GuardsNativeLampPlacement((uint)id);
        }

        private static ushort NativeLampHookBoat(ShipItemLampHook hook)
        {
            var physical = ParentBoat(hook.transform);
            var reported = hook.currentActualBoat;
            if (physical != null && reported != null && physical != reported) return BoatLocator.NoBoat;
            var hull = physical != null ? physical : reported;
            return hull != null ? BoatLocator.IndexOf(hull) : BoatLocator.NoBoat;
        }

        private NativeSocketEndpointState ResolveNativeLampItem(uint id, int prefab, out ItemEntry entry)
        {
            entry = null;
            if (_tombstones.Contains((int)id)) return NativeSocketEndpointState.Replaced;
            if (!_byInstanceId.TryGetValue((int)id, out var known) || !IsCurrentItemEntry(known))
                return NativeSocketEndpointState.Waiting;
            if (known.PrefabIndex != prefab) return NativeSocketEndpointState.Replaced;
            if (known.Item.GetItemRigidbody()?.GetBody() == null || !known.Item.gameObject.activeInHierarchy)
                return NativeSocketEndpointState.Waiting;
            entry = known;
            return NativeSocketEndpointState.Current;
        }

        internal NativeSocketEndpointState NativeLampChildReady(NativeLampSocketBinding row)
        {
            if (NativeLampSession?.NeedsNativeEndpoint(row.Item) == true) return NativeSocketEndpointState.Waiting;
            var state = ResolveNativeLampItem(row.Item, row.ItemPrefab, out var child);
            return state == NativeSocketEndpointState.Current &&
                (GetTrackedRevision((int)row.Item) > row.Revision || child.Item.GetComponent<HangableItem>() == null)
                ? NativeSocketEndpointState.Replaced : state;
        }

        internal NativeSocketEndpointState NativeLampParentReady(NativeLampSocketBinding row)
        {
            if (NativeLampSession?.NeedsNativeEndpoint(row.Hook) == true) return NativeSocketEndpointState.Waiting;
            if (BoatGenerationBook.Session.Compare(row.Boat, row.Generation) == GenerationOrder.Past)
                return NativeSocketEndpointState.Replaced;
            if (BoatGenerationBook.Session.Get(row.Boat) != row.Generation || BoatLocator.FindByIndex(row.Boat) == null)
                return NativeSocketEndpointState.Waiting;
            var state = ResolveNativeLampItem(row.Hook, row.HookPrefab, out var parent);
            if (state != NativeSocketEndpointState.Current) return state;
            var hook = parent.Item as ShipItemLampHook;
            if (!IsVanillaLampSocket(hook)) return NativeSocketEndpointState.Replaced;
            if (NativeLampSession?.TryGetNativeFitting(row.Hook, out var mount) == true &&
                mount.Kind == NativeFittingKind.Wall)
                return mount.Vessel == row.Vessel && mount.Generation == row.Generation && mount.Boat == row.Boat &&
                    VerifiedWallHook(hook, mount) ? NativeSocketEndpointState.Current : NativeSocketEndpointState.Replaced;
            return hook.nailed && NativeLampHookBoat(hook) == row.Boat
                ? NativeSocketEndpointState.Current : NativeSocketEndpointState.Waiting;
        }

        // Real native reads only: no OnItemClick, no joint creation and no
        // player's hand mutation can occur while the server is just preparing.
        internal bool WitnessNativeLampSocket(ScopedLease scope, uint actor, NativeLampSocketChange change)
        {
            var row = new NativeLampSocketBinding(NativeSocketDisposition.Attached, scope.Vessel, scope.Boat,
                scope.Generation, change.Item, change.ItemPrefab, change.Hook, change.HookPrefab,
                change.ItemRevision + 1U, change.ItemLife + 1U, 0);
            if (NativeLampParentReady(row) != NativeSocketEndpointState.Current ||
                NativeLampChildReady(row) != NativeSocketEndpointState.Current) return false;
            var lamp = _byInstanceId[(int)row.Item];
            var hook = (ShipItemLampHook)_byInstanceId[(int)row.Hook].Item;
            if (change.Action == NativeLampSocketAction.DetachToHand) return HasVerifiedNativeLampHook(lamp.Item, hook);
            return !HooksHangMoreCompat.IsAttached(lamp.Item) && !lamp.Item.nailed &&
                (lamp.HolderNetId == actor || actor == SessionGateway.LocalNetId(_net) && HeldItem() == lamp.Item) &&
                ReadVanillaLampSocketClaim(lamp.Item) == null &&
                hook.GetItemRigidbody()?.GetComponent<ConfigurableJoint>() == null &&
                !ItemComponents.Read<bool>(hook, "occupied");
        }

        private void ClearNativeFittingPlayback(ItemEntry entry)
        {
            _localHeld.Remove(entry.Item);
            CancelPendingDynamic(entry.Item);
            ResetItemPose(entry);
            entry.AppliedRemoteState = null;
        }

        private static void RestoreVerifiedFittingPointer(ShipItem item)
        {
            // A verified hangable's native joint owns attached/disableCol/inStove.
            // Restore the visible pointer target, not the joint or its proxy flags.
            RestoreHiddenVisualsOnly(item);
            RestoreInteractableLayer(item);
            SetRootCollider(item, true);
        }

        private void PresentNativeFittingHand(ItemEntry entry, uint holder)
        {
            var item = entry.Item;
            if (holder == SessionGateway.LocalNetId(_net))
            {
                RestoreHiddenVisualsOnly(item);
                if (SessionGateway.IsBubbleMember(_net))
                {
                    _localHeld[item] = holder;
                    SetPuppet(item, true);
                }
                return;
            }
            _localHeld[item] = holder;
            PrepareForRemotePose(item, held: true);
            EnterRemoteHeldVisual(item, "verified fitting release");
        }

        internal ItemApplyStatus ProjectNativeLampSocket(NativeLampSocketBinding row)
        {
            if (NativeLampParentReady(row) != NativeSocketEndpointState.Current ||
                NativeLampChildReady(row) != NativeSocketEndpointState.Current) return ItemApplyStatus.Pending;
            var child = _byInstanceId[(int)row.Item];
            var item = child.Item;
            var hook = (ShipItemLampHook)_byInstanceId[(int)row.Hook].Item;
            if (HooksHangMoreCompat.IsAttached(item) || InPersonalInventory(item)) return ItemApplyStatus.Fault;
            bool bound = HasVerifiedNativeLampHook(item, hook);
            var other = ReadVanillaLampSocketClaim(item);
            if (other != null && other != hook && HasVerifiedNativeLampHook(item, other)) return ItemApplyStatus.Fault;
            var session = NativeLampSession;
            if (session == null) return ItemApplyStatus.Fault;
            try
            {
                using (InteractionContext.Begin(InteractionSource.Baseline))
                {
                    if (row.Disposition == NativeSocketDisposition.Attached)
                    {
                        bool localHand = HeldItem() == item;
                        if (localHand && !session.HasNativeLampLocalAction(row, NativeLampSocketAction.AttachFromHand))
                            return ItemApplyStatus.Fault; // Never drop somebody else's input during a baseline reconciliation.
                        if (localHand && (item.held == null || item.held.GetHeldItem() != item) ||
                            !localHand && item.held != null)
                            return ItemApplyStatus.Fault;
                        if (!bound && !TryReplayVanillaLampSocket(item, hook)) return ItemApplyStatus.Fault;
                        if (localHand)
                        {
                            GoPointer hand = item.held;
                            item.OnDrop();
                            if (hand.GetHeldItem() == item) hand.DropItem();
                            if (hand.GetHeldItem() == item) return ItemApplyStatus.Fault;
                        }
                        if (!HasVerifiedNativeLampHook(item, hook)) return ItemApplyStatus.Fault;
                        ClearNativeFittingPlayback(child);
                        SetHolder(child, 0);
                        child.InventorySlot = -1;
                        RestoreVerifiedFittingPointer(item);
                    }
                    else
                    {
                        bool ownHand = row.Holder == SessionGateway.LocalNetId(_net);
                        if (!ownHand)
                        {
                            if (HeldItem() == item || item.held != null) return ItemApplyStatus.Fault;
                            if (bound) item.GetComponent<HangableItem>().DisconnectJoint();
                        }
                        else if (HeldItem() != item)
                        {
                            if (!session.HasNativeLampLocalAction(row, NativeLampSocketAction.DetachToHand))
                                return ItemApplyStatus.Fault; // A receipt retry must not steal a newer hand.
                            if (HeldItem() != null || _gp == null || NativeLampClientQualification.PickUpItem == null)
                                return ItemApplyStatus.Fault;
                            NativeLampClientQualification.PickUpItem.Invoke(_gp, new object[] { item });
                            if (_gp.GetHeldItem() != item) return ItemApplyStatus.Fault;
                        }
                        if (HasVerifiedNativeLampHook(item, hook)) return ItemApplyStatus.Fault;
                        ClearNativeFittingPlayback(child);
                        SetHolder(child, row.Holder);
                        child.InventorySlot = -1;
                        PresentNativeFittingHand(child, row.Holder);
                    }
                    child.Revision = Math.Max(child.Revision, row.Revision);
                    session.NoteNativeLampProjected(row);
                }
                return ItemApplyStatus.Applied;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[ItemSync] Native lamp projection not confirmed: " + ex.Message);
                return ItemApplyStatus.Fault;
            }
        }
    }
}
