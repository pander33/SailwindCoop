using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private readonly ShoreDropWitness _ownShoreDrops = new ShoreDropWitness();
        internal void ObserveShoreDropRoute(uint bubble, uint epoch, uint leader)
        {
            _ownShoreDrops.Assigned(bubble, epoch, leader);
            foreach (var pending in _pendingDynamic)
                if (pending.Scope.Bubble!=bubble || pending.Scope.Epoch!=epoch || pending.Scope.Leader!=leader)
                    pending.Gate.RetireRoute();
            if (_deferredRejectedDrops.Count != 0) FlushDeferredRejectedDrops();
            RetryRejectedUses();
        }

        public void NotifyPickup(GoPointer pointer, PickupableItem pickup)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsConnectedSession) return;
            var item = pickup as ShipItem;
            if (item == null || PaidCartNativeHooks.InProgress(item)) return;
            ForgetPublicScrollPresentationForItem(item);
            if (pointer != null && pointer.GetHeldItem() == item)
                HooksHangMoreCompat.OnLocalPickup(item);
            if (item is ShipItemOar pickupOar) RecordRemoteOarAmount(pickupOar, -1f);
            if (item is ShipItemCompass pickupCompass) ItemComponents.ClearRemoteCompassState(pickupCompass);
            if (item is ShipItemTotem pickupTotem) { pickupTotem.amount = 0f; ItemComponents.ApplyRemoteTotemCharge(pickupTotem, 0f); }
            CancelPendingDynamic(item);
            _droppedBeforeBind.Remove(item);
            bool pickedInLocalHand = pointer != null && pointer.GetHeldItem() == item;
            int pickedId = InstanceIdOf(item);
            if (_pendingBeltProjections.Remove(pickedId))
                OnLocalInstrumentLeftBelt(item);
            _pendingBootstrapMemberships.Remove(pickedId);
            if (_byItem.TryGetValue(item, out var pickedEntry))
                ReleaseNativeContainerReplica(pickedEntry);
            if (SessionGateway.IsBubbleLeader())
            {
                if (pickedInLocalHand) InstrumentPickedUp(item);
                WakeSupportedItems(item);
                CancelCrateRequest(pickedId);
                _pendingCargoRequests.Remove(pickedId);
                PublishStagedLeaderFreightPickup(pointer, item);
            }
            if (!SessionGateway.IsBubbleMember()) return;
            if (pointer != null) _gp = pointer;   // HeldItem() reads _gp
            RefreshItems(force: true);
            if (!_byItem.TryGetValue(item, out var e))
            {
                if (pickedInLocalHand) InstrumentPickedUp(item);
                // Not synced (no stable id / not sold): the host keeps its copy where it lay.
                Remember("local pickup NOT tracked '" + item.name + "' id=" + InstanceIdOf(item) +
                         " prefab=" + PrefabIndexOf(item) + " sold=" + item.sold);
                return;
            }

            PrepareLocalPickupPose(pointer, item);
            if (pickedInLocalHand) InstrumentPickedUp(item);
            SyncHeldBoatMembership(item);
            // Taken off a hook that holds it only on the host: this copy has the host's attached flag
            // but no joint, and the game's OnPickup clears the flags only through a joint. Left set,
            // the drop below reads it as a wall attach and the item hangs in the air for everyone.
            ClearStaleHangFlags(item);
            _solidCargo.Remove(item); // the hand's proxy is the probe's now; ApplyRemote re-adds it once free
            SetPuppet(item, true);    // client-held items are visual only; no collision/boat push
            uint myNetId = SessionGateway.LocalNetId();
            e.ConfirmedLocalHand = false; // every local pickup starts a new custody attempt
            SetHolder(e, myNetId);
            ResetItemPose(e);
            _localHeld[item] = myNetId;
            // A player-local item (just withdrawn from our belt) has no host id yet — don't send a Pickup the
            // host can't resolve. OnLocalInventory(slot<0) re-authors it; the deferred Pickup follows the remap.
            if (!_hostIds.Contains(e.InstanceId) || _localClaimed.Contains(e.InstanceId))
            {
                Remember("local pickup (player-local, waiting for authoring) '" + item.name + "'");
                return;
            }
            SendRequest(e, ItemAction.Pickup, reliable: true);
            Remember("out pickup #" + e.Index + " '" + item.name + "'");
        }

        private ItemEntry _stagedOwnFreightLoose;
        private uint _stagedOwnFreightLooseRevision;
        private Guid _stagedOwnFreightLooseRoute;

        private void PublishStagedLeaderFreightPickup(GoPointer pointer, ShipItem item)
        {
            if (_stagedOwnFreightLoose?.Item == item)
            {
                _stagedOwnFreightLoose = null;
                _stagedOwnFreightLooseRoute = Guid.Empty;
                _stagedOwnFreightLooseRevision = 0;
            }
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            if (dedicated?.CanCaptureStagedLeaderFreightPickup != true || pointer == null ||
                pointer.GetHeldItem() != item || !LocalHand(item)) return;
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(item, out var entry) || entry.Item != item || !IsCurrentItemEntry(entry) ||
                DeckAuthorityHeld(entry) || (entry.HolderNetId != 0 && entry.HolderNetId != dedicated.AssignedNetId) ||
                MissionSync.Instance?.IsStagedGoldRockFreightPickup(item, entry.InstanceId, entry.PrefabIndex) != true) return;

            // This is a real native held replica, not a compensating state
            // synthesized from a later loose item. Ordinary leader pickup still
            // uses its original stream when the isolated binding is absent.
            var state = BuildState(entry, _clock.ServerTick);
            if (dedicated.TrySendStagedLeaderFreightPickup(state, entry.InstanceId, entry.PrefabIndex))
                RecordHostSentPose(entry, state, clearDeferredFar: true);
        }

        internal bool TrySendStagedLeaderFreightPort(ShipItem item, MissionDeliverMsg native)
        {
            var entry = _stagedOwnFreightLoose;
            return entry != null && entry.Item == item && native.InstanceId == entry.InstanceId &&
                native.PrefabIndex == entry.PrefabIndex && entry.Revision == _stagedOwnFreightLooseRevision &&
                IsCurrentItemEntry(entry) && !LocalHand(item) &&
                Runtime.CoopBehaviour.Instance?.Dedicated?.TrySendStagedLeaderFreightPort(
                    native, _stagedOwnFreightLooseRoute, _stagedOwnFreightLooseRevision) == true;
        }

        private void PreparePendingBeforeBindDrop(ShipItem item)
        {
            _droppedBeforeBind.Add(item);
            if (!EnterCrateContents(item, "drop before bind")) RestoreLocalInventoryVisual(item, inInventory: false);
            bool placedAttach = IsProxyAttached(item);
            if (placedAttach) MoveItemToProxy(item);
            if (LocalPlayerBoat(resolveNow: true) == null)
                EnsureWorldParentState(item);
            if (placedAttach) SetProxyAttached(item, true);
            if (!placedAttach && ReferenceEquals(_seenHeld, item) && _seenHeldFrame == Time.frameCount)
                item.transform.rotation = _seenHeldRot;
            if (!placedAttach)
                MoveProxyToItem(item, kinematic: true, Vector3.zero);
        }

        private void ResetLocalDropTransientState(ShipItem item)
        {
            if (_pendingHeldItem == item) _pendingHeldItem = null;
            if (_rowingOar?.Item == item) FlushOarStroke();
            if (item is ShipItemTotem dropTotem)
            {
                dropTotem.amount = 0f;
                ItemComponents.ApplyRemoteTotemCharge(dropTotem, 0f);
                ItemComponents.ResetTotemCasting(dropTotem);
            }
        }

        public void NotifyDrop(GoPointer pointer, PickupableItem pickup, Vector3 throwVelocity, bool surfacePlaced = false)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsConnectedSession) return;
            var item = pickup as ShipItem;
            if (item == null || PaidCartNativeHooks.InProgress(item)) return;
            ForgetPublicScrollPresentationForItem(item);
            bool isMember = SessionGateway.IsBubbleMember();
            ResetLocalDropTransientState(item);
            if (_suppressNextDrop.Remove(item))
            {
                Remember("local drop suppressed '" + item.name + "'");
                return;
            }
            HeldProbe.ReleaseIfHolding(item);

            int personalSlot = PersonalInventorySlotOf(item);
            if (personalSlot >= 0)
            {
                // Item dropped into a personal belt slot → it becomes player-local (see ClaimItemToBelt).
                _pendingPickupReassert.Remove(item);
                ForgetOrphanHandItem(item);
                ClaimItemToBelt(item, personalSlot);
                return;
            }

            RefreshItems(force: true);
            if (!_byItem.TryGetValue(item, out var e) ||
                (isMember && (!_hostIds.Contains(e.InstanceId) || _localClaimed.Contains(e.InstanceId))))
            {
                if (isMember && _pendingClientItems.Contains(item))
                    PreparePendingBeforeBindDrop(item);
                _localHeld.Remove(item);
                _pendingPickupReassert.Remove(item);
                ForgetOrphanHandItem(item);
                return;
            }

            NotifyDropCore(pointer, item, e, throwVelocity, surfacePlaced, ignoreSuppressed: false);
        }

        internal void NotifyForcedLocalDrop(GoPointer pointer, ShipItem item)
        {
            if (item == null || !IsConnectedSession) return;
            HeldProbe.ReleaseIfHolding(item);
            ForgetOrphanHandItem(item);
            ForgetPublicScrollPresentationForItem(item);
            bool isMember = SessionGateway.IsBubbleMember();
            ResetLocalDropTransientState(item);
            _suppressNextDrop.Remove(item);

            int personalSlot = PersonalInventorySlotOf(item);
            if (personalSlot >= 0)
            {
                _pendingPickupReassert.Remove(item);
                ClaimItemToBelt(item, personalSlot);
                return;
            }

            RefreshItems(force: true);
            if (!_byItem.TryGetValue(item, out var e) ||
                (isMember && (!_hostIds.Contains(e.InstanceId) || _localClaimed.Contains(e.InstanceId))))
            {
                if (isMember && _pendingClientItems.Contains(item))
                    PreparePendingBeforeBindDrop(item);
                _localHeld.Remove(item);
                _pendingPickupReassert.Remove(item);
                return;
            }

            NotifyDropCore(pointer, item, e, Vector3.zero, surfacePlaced: false, ignoreSuppressed: true);
        }

        private void NotifyDropCore(GoPointer pointer, ShipItem item, ItemEntry e, Vector3 throwVelocity, bool surfacePlaced, bool ignoreSuppressed)
        {
            bool isMember = SessionGateway.IsBubbleMember();
            bool forcedDrop = ignoreSuppressed || ForcedHandDrop.InProgress;
            var stagedDedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            if (!forcedDrop &&
                stagedDedicated?.CanCaptureStagedLeaderFreightPickup == true &&
                !Runtime.AtomicMissionHandInClient.IsOwnFreightNativeRelease(pointer != null,
                    pointer != null && pointer.GetHeldItem() == item, LocalHand(item)) &&
                MissionSync.Instance?.IsStagedGoldRockFreightPickup(item, e.InstanceId, e.PrefabIndex) == true)
                return; // A cancelled or intercepted native Drop must not publish a synthetic loose replica.

            _localHeld.Remove(item);
            ForgetOrphanHandItem(item);
            _pendingPickupReassert.Remove(item);
            e.InventorySlot = -1;
            if (item is ShipItemOar dropOar) RecordRemoteOarAmount(dropOar, -1f);

            if (isMember)
            {
                if (!EnterCrateContents(item, "local drop")) RestoreLocalInventoryVisual(item, inInventory: false);
                // F-place (wall/surface attach): vanilla OnDrop just teleported the PROXY to the attach
                // pose and set ItemRigidbody.attached. Read the flag before EnsureWorldParentState (its
                // ExitBoat clears it) and adopt the proxy's pose so the wire carries the attach point,
                // not the stale hand pose.
                bool placedAttach = IsProxyAttached(item);
                if (placedAttach) MoveItemToProxy(item);
                if (LocalPlayerBoat(resolveNow: true) == null)
                    EnsureWorldParentState(item);
                // The game drops from inside GoPointer.LateUpdate, right after it turned the item to
                // the pointer: a mug or a bowl is then tilted by the pitch of the camera, and its
                // own ExtraLateUpdate, which holds it upright, has not run and will not (it is no
                // longer held). The game goes on from the proxy, which has the upright pose; a held
                // item here is a puppet with a stale proxy, so the pose the player saw is put back.
                if (!placedAttach && ReferenceEquals(_seenHeld, item) && _seenHeldFrame == Time.frameCount)
                    item.transform.rotation = _seenHeldRot;
                if (!placedAttach)
                    MoveProxyToItem(item, kinematic: true, Vector3.zero);
                var msg = BuildRequest(e, ItemAction.Drop, _clock.ServerTick);
                msg.Attached = placedAttach;
                if (placedAttach)
                {
                    msg.Vel = Vector3.zero;   // BuildPose saw the hand→wall teleport as a velocity spike
                }
                else if (forcedDrop || GameState.recovering)
                {
                    // Forced drop / recovery / orphan hand recovery: avoid leaking a stale hand-motion or
                    // teleport-delta velocity spike from BuildPose/RealItemVelocity.
                    msg.Vel = Vector3.zero;
                }
                else if (!surfacePlaced && throwVelocity.sqrMagnitude > 0.0001f)
                {
                    // T-throw: the item was a kinematic puppet while held, so vanilla's deferred
                    // ThrowItemAfterDelay impulse never lands on the body (RealItemVelocity is ~0 here).
                    // Send the throw velocity we computed from the pointer (world axes) in the wire frame.
                    msg.Vel = WorldToFrameAxes(msg.Frame, msg.BoatIndex, throwVelocity);
                }
                else if (surfacePlaced || e.DropWithoutProxyVelocity)
                {
                    msg.Vel = Vector3.zero;
                    msg.CargoIndex = -2; // settle without leaking a stale proxy velocity
                }
                e.DropWithoutProxyVelocity = false;
                var coop = Runtime.CoopBehaviour.Instance;
                var auth = coop?.Authority;
                if (auth != null) _ownShoreDrops.Remember(msg, e, coop.Dedicated, SessionGateway.LocalNetId(),
                    auth.ActiveBubbleId, auth.ActiveBubbleEpoch, auth.LeaderNetId == 0, Time.unscaledTime,
                    coop.Dedicated.JoinTicket, GetTrackedRevision(e.InstanceId));
                SessionGateway.Send(msg, LiteNetLib.DeliveryMethod.ReliableOrdered);
                SetHolder(e, SessionGateway.LocalNetId());  // keep ApplyRemote off until the host sends the free state
                ResetItemPose(e);
                if (!placedAttach && !surfacePlaced)
                {
                    e.PendingDrop = true;
                    e.PendingDropFrame = msg.Frame;
                    e.PendingDropBoatIndex = msg.BoatIndex;
                    e.PendingDropPos = msg.Pos;
                    e.PendingDropRot = msg.Rot;
                    e.PendingDropVel = msg.Vel;
                    e.DropShape = DropProxyFootprint.Capture(item);
                    e.PendingDropUntil = Time.unscaledTime + 0.60f;
                }
                SetPuppet(item, true);    // wait for the host's authoritative free pose
                Remember("out drop #" + e.Index + " '" + item.name + "' " + PoseLabel(msg.Frame, msg.BoatIndex, msg.Pos));
            }
            else if (SessionGateway.IsBubbleLeader())
            {
                e.ActiveQuietSeconds = 0f;
                e.HostMoving = true;
                e.HostMovingUntil = Time.time + 0.50f;
                InvalidateLooseCache();
                // Host dropped: send exactly one reliable free-state so clients stop following the hand,
                // place the item at the release point and resume local physics with the throw impulse.
                SetHolder(e, 0);
                var nativeHook = ReadVanillaLampSocketClaim(item);
                if (LegacyLampBond(item, nativeHook))
                {
                    if (!PublishLegacyHookAttachment(e, nativeHook)) _pendingLegacyLampHooks[item] = nativeHook;
                    return;
                }
                var preProxy = item.itemRigidbodyC;
                var preBody = preProxy != null ? preProxy.GetBody() : null;
                bool wasPuppet = e.PuppetApplied ||
                    (preProxy != null && (!preProxy.enabled || (preBody != null && !preBody.detectCollisions)));
                bool placedAttach = IsProxyAttached(item);
                bool releaseToVanilla = OrphanHandWatchdogPolicy.ShouldReleaseLeaderDropToVanilla(
                    forcedDrop: forcedDrop,
                    sold: item.sold,
                    nailed: item.nailed,
                    attached: placedAttach,
                    holdsSleepingCargo: HoldsSleepingCargo(item),
                    playing: GameState.playing,
                    currentlyLoading: GameState.currentlyLoading,
                    recovering: GameState.recovering,
                    sleeping: GameState.sleeping || SleepPhysics.FreezeCargoActive,
                    inBed: ScopedCargoFreeze.BedFreeze(item),
                    inShipyard: ScopedCargoFreeze.ShipyardFreeze(item),
                    kinematicItemsTimer: Debugger.kinematicItemsTimer);
                // The host's own copy may still be a puppet from when a client carried it (a lantern
                // a client hung on a hook keeps that state while hanging): its ItemRigidbody is off,
                // so the game would never make it fall. The host's drop gives it back to the game,
                // staying kinematic for vanilla ItemRigidbody.FixedUpdate() on forced/recovery/guarded drops.
                bool enteredCrate = EnterCrateContents(item, "host drop");
                if (!enteredCrate) SetPuppet(item, false, releaseToVanilla: releaseToVanilla);
                if (releaseToVanilla && !placedAttach && !enteredCrate)
                    EnsureDynamicColTimer(preProxy, SupportWakePolicy.WakeDynamicTimerMin);
                // F-place: only the proxy is at the attach pose yet — adopt it so the broadcast carries
                // the wall pose instead of the hand pose (vanilla would sync the visual next FixedUpdate).
                if (placedAttach) MoveItemToProxy(item);
                // A forced drop of a formerly-puppeted item (e.g., promoted from member or wallAttachment
                // puppet) has a stale proxy pose; sync the proxy to the item while keeping it kinematic with
                // collisions preserved so vanilla ItemRigidbody.FixedUpdate() enforces all kinematic guards.
                else if (forcedDrop && wasPuppet && !enteredCrate)
                    MoveProxyToItem(item, kinematic: true, Vector3.zero, preserveCollisionMode: true);
                // The same tilt the client's drop puts back (see above): the release happens right after
                // the item was turned to the camera's pitch. The host's own game goes on from the proxy,
                // whose rotation is upright, but this one state carried the tilt, and every client
                // resumed its local physics from it — a mug the host set down fell over and spilled on
                // the clients only. Send the rotation the host is about to show.
                else UprightFromProxy(item);
                e.WasActive = false;
                var state = BuildState(e, _clock.ServerTick);
                state.HolderNetId = 0;
                if (placedAttach || forcedDrop || GameState.recovering)
                {
                    state.Vel = Vector3.zero;
                }
                else
                {
                    Vector3 rbVel = RealItemVelocity(item);   // proxy body → walk-copy axes
                    if (rbVel.sqrMagnitude > 0.0001f)
                        state.Vel = ProxyToWireAxes(item, state.Frame, rbVel);
                    else if (throwVelocity.sqrMagnitude > 0.0001f)   // T-throw impulse hasn't hit the body yet
                        state.Vel = WorldToFrameAxes(state.Frame, state.BoatIndex, throwVelocity);
                }
                RecordHostSentPose(e, state, clearDeferredFar: true);
                // Keep WasActive armed for dynamic free drops so the landed/water resting pose is
                // always flushed via SendReliableSettle even if the fall finishes between stream ticks.
                e.WasActive = !placedAttach && !item.nailed && !ItemComponents.InStove(item) && !IsHanging(item);
                if (stagedDedicated?.CanCaptureStagedLeaderFreightPickup == true &&
                    MissionSync.Instance?.IsStagedGoldRockFreightPickup(item, e.InstanceId, e.PrefabIndex) == true &&
                    stagedDedicated.TrySendStagedLeaderFreightRelease(state, out var route))
                {
                    _stagedOwnFreightLoose = e;
                    _stagedOwnFreightLooseRevision = state.Revision;
                    _stagedOwnFreightLooseRoute = route;
                }
                else SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("out drop(host) #" + e.Index + " '" + item.name + "'");
            }
        }

        public void OnItemRequest(ItemRequestMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (msg.Action == ItemAction.ScrollPresentation)
            {
                ReceiveWorldContentScrollPresentation(msg, fromPeer);
                return;
            }
            if (SessionGateway.IsBubbleMember())
            {
                if (msg.Action == ItemAction.AltActivate)
                {
                    uint senderNetId = SessionGateway.SenderNetId();
                    if (SessionGateway.IsDedicatedPlaying && senderNetId != 0u && senderNetId == SessionGateway.LocalNetId())
                        return;
                    RefreshItems(force: false);
                    var visual = ResolveClient(msg.InstanceId, msg.PrefabIndex, msg.Frame, msg.BoatIndex, msg.Pos,
                                               msg.Amount, msg.Health, msg.Sold, msg.Nailed, allowSpawn: false);
                    if (visual != null && visual.Item is ShipItemBroom)
                        PulseBroom(visual.Item);
                }
                return;
            }
            if (!SessionGateway.IsBubbleLeader()) return;

            uint actor = SessionGateway.SenderNetId();
            if (actor == 0) return;
            if (actor == SessionGateway.LocalNetId())
            {
                var coop = Runtime.CoopBehaviour.Instance;
                if ((msg.Action != ItemAction.Drop && msg.Action != ItemAction.Pickup && msg.Action != ItemAction.Inventory) ||
                    coop?.Dedicated?.IsServerPeer(fromPeer) != true || _tombstones.Contains(msg.InstanceId) ||
                    coop.Dedicated.ItemLedger.IsTombstoned((uint)msg.InstanceId) ||
                    !_byInstanceId.TryGetValue(msg.InstanceId, out var e) || !IsCurrentItemEntry(e) || e.Item == null) return;
                msg = _ownShoreDrops.TakeOriginals(msg, e, coop.Dedicated, coop.Dedicated.JoinTicket, actor,
                    coop.Authority.ActiveBubbleId, coop.Authority.ActiveBubbleEpoch, e.LastLocalRequest, GetTrackedRevision(e.InstanceId),
                    e.HolderNetId == actor && e.InventorySlot < 0 && !LocalHand(e.Item) && !InPersonalInventory(e.Item) &&
                    !DeckAuthorityHeld(e), Time.unscaledTime, out var withdrawal, out var pickup);
                if (msg == null) return;
                if (withdrawal != null) ApplyAcceptedItemRequest(withdrawal, fromPeer, actor, exactEntry:e);
                if (pickup != null) ApplyAcceptedItemRequest(pickup, fromPeer, actor, exactEntry:e);
                ApplyAcceptedItemRequest(msg, fromPeer, actor, exactEntry:e);
                if (IsCurrentItemEntry(e) && e.HolderNetId == 0 && e.AckRequester == actor && e.AckRequest == msg.RequestId)
                {
                    e.Gate.Cancel(actor,msg.RequestId,actor);
                    e.PendingDrop = e.PendingDropHandover = false;
                }
                return;
            }
            ApplyAcceptedItemRequest(msg, fromPeer, actor);
        }

        private void ApplyAcceptedItemRequest(ItemRequestMsg msg, LiteNetLib.NetPeer fromPeer, uint actor, bool replayOrdered = false, ItemEntry exactEntry = null, bool drainingDeferred = false)
        {
            // Ready-ping (InstanceId == 0): a client finished loading and asks for the full item set so
            // it can match/remap its own copies to host ids. Reply with a SpawnObject for every item.
            if (msg.InstanceId == 0)
            {
                // Charts and dirt textures are not pushed here: the client asks for each map and each
                // surface when it binds it, and pushing them as well sent every texture twice.
                RefreshItems(force: true);
                // Never answer with an empty/partial manifest while this leader is still loading or
                // settling its own baseline; otherwise the member's PruneUnsharedItems wipes its world.
                if (!IsLeaderManifestReady())
                {
                    QueueDeferredManifest();
                    return;
                }
                SendManifest(fromPeer);
                return;
            }

            bool pose = msg.Action == ItemAction.Pose;
            bool consume = msg.Action == ItemAction.Consume;
            bool physicalConsume = SessionGateway.IsDedicatedPlaying && msg.IsPhysicalConsumption;
            if ((msg.Action == ItemAction.Pickup ||
                 (msg.Action == ItemAction.Inventory && msg.InventorySlot < 0) ||
                 (msg.Action == ItemAction.Cargo && msg.CargoPort < 0)) &&
                _restoringItems.ContainsKey(msg.InstanceId))
            {
                if (IsCurrentItemEntry(HostLookup(msg.InstanceId, msg.PrefabIndex)))
                    _restoringItems.Remove(msg.InstanceId);
                else
                {
                    _nextRestoreCheck = 0f;
                    FlushRestoredItems();
                }
            }
            if (exactEntry != null && (!IsCurrentItemEntry(exactEntry) || exactEntry.InstanceId != msg.InstanceId ||
                exactEntry.PrefabIndex != msg.PrefabIndex || exactEntry.Item == null)) return;
            var e = exactEntry ?? (pose || consume ? HostLookup(msg.InstanceId, msg.PrefabIndex) : null);
            if (consume && e != null && _destroyingItems.Contains(e.Item)) return;
            if (!IsCurrentItemEntry(e))
            {
                if (_consumeRefresh) FlushReceivedItems();
                else RefreshItems(force: true);
                e = HostLookup(msg.InstanceId, msg.PrefabIndex);
            }
            if (e == null || e.Item == null)
            {
                Remember("reject req id=" + msg.InstanceId + " prefab=" + msg.PrefabIndex);
                return;
            }

            if (DeckAuthorityHeld(e) || DeckAuthorityHeld(msg.BoatIndex)) return;

            // Decline competing cart requests explicitly even if the first
            // actor still holds the item. This path can only report current
            // state; it cannot reassign the holder or replace the first queue.
            if (msg.Action == ItemAction.Cargo && _pendingCargoRequests.TryGetValue(e.InstanceId, out var firstCargo) &&
                ItemCargoMembershipPolicy.CompetingActor(firstCargo.Actor, actor))
            {
                if (e.Requests.Accept(actor, msg.RequestId, pose: false))
                    BeginCargoRequest(e, msg, actor, fromPeer);
                return;
            }

            // Access ownership and physical possession are independent. Never move or consume
            // another player's currently held copy (including the local leader's pointer).
            if (e.ParkedRemoteHand || (e.HolderNetId != 0 && e.HolderNetId != actor) || LocalHand(e.Item) ||
                (physicalConsume && !MayUseUp(e, actor)) ||
                (e.InventorySlot >= 0 && msg.Action != ItemAction.Inventory) ||
                (msg.Action == ItemAction.Inventory && (msg.InventorySlot < -1 || msg.InventorySlot >= 5 ||
                    (msg.InventorySlot >= 0 && e.HolderNetId != actor))))
                return;

            bool continuous = pose || msg.Action == ItemAction.AltHeld;
            if (!replayOrdered && !e.Requests.WouldAccept(actor, msg.RequestId, continuous))
            {
                if (pose) ReceiveHistoricalHeldPose(e, msg, actor);
                return;
            }
            bool isCargoCompanion = !replayOrdered && _pendingCargoRequests.TryGetValue(e.InstanceId, out var waitingCargoCheck) &&
                waitingCargoCheck.Actor == actor && (continuous || msg.Action == ItemAction.Pickup || msg.Action == ItemAction.Drop);
            bool isCrateDropCompanion = !replayOrdered && msg.Action == ItemAction.Drop &&
                _pendingCrateRequests.TryGetValue(e.InstanceId, out var crateWaitCheck) && crateWaitCheck.Actor == actor;

            DeckDropScope validatedDropScope = default;
            bool hasValidatedDropScope = false;
            if (!isCargoCompanion && !isCrateDropCompanion)
            {
                if (!PrepareAcceptedItemRequest(e, msg, fromPeer, actor, replayOrdered, drainingDeferred,
                        out hasValidatedDropScope, out validatedDropScope))
                    return;
            }

            if (!replayOrdered && (pose ? !e.Requests.AcceptPose(actor, msg.RequestId, msg.Tick) :
                !e.Requests.Accept(actor, msg.RequestId, continuous)))
            {
                if (pose) ReceiveHistoricalHeldPose(e, msg, actor);
                return;
            }
            if (!replayOrdered && _pendingCargoRequests.TryGetValue(e.InstanceId, out var waiting) &&
                waiting.Actor == actor)
            {
                if (continuous) return;
                if (msg.Action == ItemAction.Pickup || msg.Action == ItemAction.Drop)
                {
                    waiting.Companions.TryQueue(msg);
                    return;
                }
            }
            // The game drops an item right after it was put into a crate. While the crate is not ready
            // yet, the drop waits for the result: applied now, it would cancel the insert.
            if (!replayOrdered && msg.Action == ItemAction.Drop &&
                _pendingCrateRequests.TryGetValue(e.InstanceId, out var crateWait) && crateWait.Actor == actor)
            {
                crateWait.Drop = msg;
                return;
            }
            if (msg.Action == ItemAction.Cargo)
            {
                if (SessionGateway.IsDedicatedPlaying && actor != SessionGateway.LocalNetId())
                {
                    ApplyRemotePersonalCargo(e, msg, actor);
                    return;
                }
                BeginCargoRequest(e, msg, actor, fromPeer);
                return; // no holder, revision, or sender acknowledgement until membership is confirmed
            }
            if (msg.Action == ItemAction.Pickup || msg.Action == ItemAction.Drop ||
                msg.Action == ItemAction.Crate || msg.Action == ItemAction.Inventory ||
                msg.Action == ItemAction.LampHook || consume)
            {
                _pendingCargoRequests.Remove(e.InstanceId);
                _pendingBootstrapMemberships.Remove(e.InstanceId);
                CancelCrateRequest(e.InstanceId);
            }
            // Semantic actions (state, opening a sealed crate, rod hook changes)
            // do not move the item. They must not discard an already accepted
            // drop while its native walk copy is still materializing.
            bool preservePendingRelease = PendingDeckPlacementWitness.PreservePendingRelease(msg.Action,
                FindPendingDynamic(e) != null);
            if (!pose && !preservePendingRelease) CancelPendingDynamic(e.Item);
            if (!continuous && !(msg.Action == ItemAction.State && e.HolderNetId == actor)) ClearClientHeldPose(e);
            if (consume)
            {
                // The client ate/consumed the item. The eater's PlayerNeeds is personal and already
                // applied on the client; the host only owns the shared lifecycle, so it just destroys
                // its authoritative copy. RefreshItems then diffs it gone and broadcasts DespawnObject.
                var ce = HostLookup(msg.InstanceId, msg.PrefabIndex);
                if (ce != null && ce.Item != null)
                {
                    var item = ce.Item;
                    _deferredAcceptedRequests.RemoveForItem(ce.InstanceId);
                    WakeSupportedItems(item);
                    _localHeld.Remove(item);
                    _authoredIdentity.Remove(item);
                    _authoredPersonalCartPorts.Remove(item);
                    _baselineItems.Remove(item);
                    _hiddenVisuals.Remove(item);
                    _hostHeldFromBelt.Remove(item);
                    if (item is ShipItemOar consumeOar) RecordRemoteOarAmount(consumeOar, -1f);
                    CancelPendingDynamic(item);
                    var previous = _consumingItem;
                    _consumingItem = item;
                    if (msg.WalletTrade) MarkWalletTrade(item, true);
                    try { item.DestroyItem(); }
                    catch (Exception ex) { Plugin.Logger.LogWarning("[ItemSync] Consume destroy: " + ex.Message); }
                    finally { _consumingItem = previous; }
                    _consumeRefresh = true;
                    if (!_receivingBatch) FlushReceivedItems();
                    Remember("in consume #" + ce.Index + " actor=" + actor);
                }
                else Remember("reject consume id=" + msg.InstanceId);
                return;
            }

            if (msg.Action == ItemAction.RodHook)
            {
                // Крючок удочки поставлен/потерян на машине держащего (attach/DetachHook — симуляция
                // рыбалки бежит только там). Хост принимает результат (health = наличие крючка),
                // обновляет визуал и рассылает ItemState — покоящаяся удочка иначе не стримится.
                var rodEntry = HostLookup(msg.InstanceId, msg.PrefabIndex);
                var rrod = rodEntry != null ? rodEntry.Item as ShipItemFishingRod : null;
                if (rrod != null)
                {
                    rrod.health = msg.Health;
                    InvokeRodUpdateHook(rrod);
                    StageAcceptedAckCorrelation(rodEntry, actor, msg.RequestId, allowCorrelation: true, out var rodAck);
                    if (TryBuildAcceptedItemState(rodEntry, out var rodState, out _))
                    {
                        ApplyAcceptedReplyCorrelation(rodState, in rodAck);
                        ZeroInactiveStateVelocity(rodEntry, rodState);
                        RecordHostSentPose(rodEntry, rodState, clearDeferredFar: true);
                        SessionGateway.Send(rodState, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    }
                    else
                    {
                        RestoreAcceptedAckCorrelation(rodEntry, in rodAck);
                        EnqueueDeferredAppliedReply(rodEntry, msg, actor, attachedDrop: false, memberReleased: false, atHead: drainingDeferred);
                    }
                    Remember("in rod-hook #" + rodEntry.Index + " health=" + msg.Health + " actor=" + actor);
                }
                else Remember("reject rod-hook id=" + msg.InstanceId);
                return;
            }

            if (msg.Action == ItemAction.Nail)
            {
                // The client (un)nailed a TARGET item (chosen by its own pointer) with a hammer. The
                // hammer's vanilla replay would aim the HOST's pointer at the wrong thing, so instead
                // we apply the only authoritative result — target.nailed — directly and broadcast it.
                var ne = HostLookup(msg.InstanceId, msg.PrefabIndex);
                if (ne != null && ne.Item != null)
                {
                    StageAcceptedAckCorrelation(ne, actor, msg.RequestId, allowCorrelation: true, out var nailAck);
                    ne.Item.nailed = msg.Nailed;
                    if (msg.Nailed) ne.WasActive = false;
                    var nailState = BuildState(ne, _clock.ServerTick);
                    ApplyAcceptedReplyCorrelation(nailState, in nailAck);
                    ZeroInactiveStateVelocity(ne, nailState);
                    RecordHostSentPose(ne, nailState, clearDeferredFar: true);
                    if (!msg.Nailed)
                    {
                        WakeSupportedItems(ne.Item, includeSelf: true);
                        if (!InCrate(ne.Item) && !ItemComponents.InStove(ne.Item) && !IsHanging(ne.Item))
                        {
                            ne.WasActive = true;
                            ne.ActiveQuietSeconds = 0f;
                            ne.HostMoving = true;
                            ne.HostMovingUntil = Mathf.Max(ne.HostMovingUntil, Time.time + 0.35f);
                            InvalidateLooseCache();
                        }
                    }
                    SessionGateway.Send(nailState, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    Remember("in nail #" + ne.Index + "=" + msg.Nailed + " actor=" + actor);
                }
                else Remember("reject nail id=" + msg.InstanceId);
                return;
            }

            if (msg.Action == ItemAction.Crate)
            {
                var pending = CaptureCrateRequest(e, msg, actor, fromPeer);
                if (msg.CrateId > 0) WakeSupportedItems(e.Item);
                var status = TryApplyCrateMembership(e.Item, msg.CrateId);
                if (status == ItemApplyStatus.Pending)
                    _pendingCrateRequests[e.InstanceId] = pending;
                else
                    SendCrateResult(e, msg, actor, status);
                return;
            }

            if (msg.Action == ItemAction.Unseal)
            {
                // Client unsealed a crate. Item creation is host-only, so the host runs the vanilla unseal
                // (authoring the contained items with host ids + currentCrateId); RefreshItems then
                // broadcasts the new items, and we push the crate's new amount explicitly.
                var ce = HostLookup(msg.InstanceId, msg.PrefabIndex);
                var crate = ce != null ? ce.Item as ShipItemCrate : null;
                if (crate != null)
                {
                    // UnsealCrate ends by opening the crate window (OpenAfterDelay) — on this machine, in
                    // front of the host's camera. The window belongs to the client that unsealed it.
                    var unsealed = crate.GetComponent<CrateInventory>();
                    if (unsealed != null)
                    {
                        if (_remoteUnsealed.Count > 0 && Time.frameCount > _remoteUnsealedLast) _remoteUnsealed.Clear();
                        _remoteUnsealedLast = Time.frameCount + RemoteUnsealFrames;
                        _remoteUnsealed[unsealed] = _remoteUnsealedLast;
                    }
                    // The seal break is the unsealing player's interface sound; on the host it played
                    // in front of the host's camera.
                    try { WithoutUiSound(UISounds.crateSealBreak, crate.UnsealCrate); }   // amount decrements synchronously; items insert next frame (coroutine)
                    catch (Exception ex) { Plugin.Logger.LogWarning("[ItemSync] UnsealCrate: " + ex.Message); }
                    // Broadcast the crate's new amount now. The contained items are authored across the next
                    // frames (InsertItem coroutine sets currentCrateId); the periodic RefreshItems then
                    // broadcasts them as SpawnObject WITH their CrateId — so we deliberately don't force a
                    // refresh here, which would send them before they're marked as crate contents.
                    StageAcceptedAckCorrelation(ce, actor, msg.RequestId, allowCorrelation: true, out var unsealAck);
                    if (ce != null && TryBuildAcceptedItemState(ce, out var unsealState, out _))
                    {
                        ApplyAcceptedReplyCorrelation(unsealState, in unsealAck);
                        RecordHostSentPose(ce, unsealState, clearDeferredFar: true);
                        SessionGateway.Send(unsealState, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    }
                    else if (ce != null)
                    {
                        RestoreAcceptedAckCorrelation(ce, in unsealAck);
                        EnqueueDeferredAppliedReply(ce, msg, actor, attachedDrop: false, memberReleased: false, atHead: drainingDeferred);
                    }
                    Remember("in unseal crate #" + (ce != null ? ce.Index.ToString() : "?") + " actor=" + actor);
                }
                else Remember("reject unseal id=" + msg.InstanceId);
                return;
            }

            if (msg.Action == ItemAction.Inventory)
            {
                // Personal belt slots are per-player UI. Do not insert a guest item into the host's own
                // belt; keep the authoritative copy hidden/kinematic until the guest withdraws it.
                var ie = HostLookup(msg.InstanceId, msg.PrefabIndex);
                if (ie != null && ie.Item != null)
                {
                    if (msg.InventorySlot >= 0)
                    {
                        foreach (var other in _items)
                            if (other != ie && other.HolderNetId == actor && other.InventorySlot == msg.InventorySlot)
                                return;
                    }
                    StageAcceptedAckCorrelation(ie, actor, msg.RequestId, allowCorrelation: true, out var invAck);
                    ie.InventorySlot = msg.InventorySlot;
                    if (SessionGateway.IsDedicatedPlaying)
                        ie.Revision = Math.Max(ie.Revision, GetTrackedRevision(ie.InstanceId));
                    if (msg.InventorySlot >= 0)
                    {
                        if (ie.Item is ShipItemLampHook stowedHook) ReleaseLegacyHookOccupant(stowedHook);
                        SetHolder(ie, actor);
                        if (ie.Item is ShipItemOar invOar) RecordRemoteOarAmount(invOar, -1f);
                        _localHeld[ie.Item] = actor;
                        WakeSupportedItems(ie.Item);
                        EnterRemoteInventoryHidden(ie.Item, "host inventory in #" + ie.Index);
                    }
                    else
                    {
                        // Fallback for the old inventory-out path: do not leave the hidden belt puppet
                        // parked at its slot while waiting for a later Pickup/Pose. The request already
                        // carries the client's hand pose, so reveal and move the host copy immediately.
                        ie.InventorySlot = -1;
                        SetHolder(ie, actor);
                        _localHeld[ie.Item] = actor;
                        EnterRemoteHeldVisual(ie.Item, "host inventory out #" + ie.Index);
                        ApplyWirePose(ie.Item, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, Vector3.zero,
                                      FoldableState.Capture(ie.Item), ie.Item.health, ie.Item.sold, ie.Item.nailed, held: true);
                    }

                    var invState = BuildState(ie, _clock.ServerTick);
                    ApplyAcceptedReplyCorrelation(invState, in invAck);
                    invState.InventorySlot = ie.InventorySlot;
                    RecordHostSentPose(ie, invState, clearDeferredFar: true);
                    ie.WasActive = false;
                    SessionGateway.Send(invState, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    if (msg.InventorySlot < 0 && SessionGateway.IsDedicatedPlaying)
                        BroadcastSpawn(ie, snapshot: true);
                    Remember("in inventory #" + ie.Index + " slot=" + msg.InventorySlot + " actor=" + actor);
                }
                else Remember("reject inventory id=" + msg.InstanceId);
                return;
            }

            if (msg.Action == ItemAction.AltHeld || msg.Action == ItemAction.AltActivate)
            {
                // The client holds the item and triggered an alt action whose effect is
                // authoritative (hammer nail/repair, oar rowing, eat/drink). Replay the same
                // handler on the host's copy so its game logic — and the resulting state sync —
                // is the source of truth. The host doesn't physically hold the item, so we point
                // its 'held' at the host pointer for the duration so handlers gated on being held
                // still run, then restore it.
                ReplayHeldAction(e, msg.Action, actor);
                if (msg.Action == ItemAction.AltActivate && e.Item is ShipItemBroom)
                {
                    PulseBroom(e.Item);
                    SessionGateway.RelayBubble(msg, LiteNetLib.DeliveryMethod.ReliableOrdered);
                }
                StageAcceptedAckCorrelation(e, actor, msg.RequestId, allowCorrelation: msg.Action == ItemAction.AltActivate, out var altAck);
                var afterAction = BuildState(e, _clock.ServerTick);
                ApplyAcceptedReplyCorrelation(afterAction, in altAck);
                // AltActivate carries the acknowledgement of a pending request; AltHeld is a stream.
                SessionGateway.Send(afterAction, msg.Action == ItemAction.AltActivate
                    ? LiteNetLib.DeliveryMethod.ReliableOrdered : LiteNetLib.DeliveryMethod.Unreliable);
                if (msg.Action != ItemAction.AltHeld) Remember("in " + msg.Action + " #" + e.Index + " actor=" + actor);
                return;
            }

            if (msg.Action == ItemAction.LampHook)
            {
                if (ItemComponents.InStove(e.Item) || HooksHangMoreCompat.IsAttached(e.Item)) return;
                var hookEntry = HostLookup(msg.CrateId, msg.CargoIndex);
                var hook = hookEntry != null ? hookEntry.Item as ShipItemLampHook : FindLiveItem(msg.CrateId, msg.CargoIndex) as ShipItemLampHook;
                var verifiedPrevious = ReadVanillaLampSocketClaim(e.Item);
                if (verifiedPrevious != null && verifiedPrevious != hook && HasVerifiedNativeLampHook(e.Item, verifiedPrevious))
                {
                    // A replay aimed at a different hook must not move or
                    // detach the real occupant of its already-confirmed socket.
                    var unchanged = BuildState(e, _clock.ServerTick);
                    if (ReferenceEquals(e.LastSemantic, unchanged))
                        unchanged = AcceptedRequestAckPolicy.CloneStateForRefusal(unchanged);
                    unchanged.Requester = actor;
                    unchanged.RequestId = msg.RequestId;
                    unchanged.Attached = true;
                    SessionGateway.Send(unchanged, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    Remember("reject lamp-hook #" + e.Index + " already has a different native socket, actor=" + actor);
                    return;
                }
                if (hook != null && e.Item != null && e.Item.GetComponent<HangableItem>() != null)
                {
                    bool exactHook = IsVanillaLampSocket(hook);
                    CoordFrame hookFrame = CoordFrame.World;
                    ushort hookBoat = BoatLocator.NoBoat;
                    if (exactHook && (!LegacyHookFrame(hook, out hookFrame, out hookBoat) ||
                        BlocksNativeLampLegacyItem(InstanceIdOf(hook))))
                    {
                        var refused = BuildState(e, _clock.ServerTick);
                        if (ReferenceEquals(e.LastSemantic, refused))
                            refused = AcceptedRequestAckPolicy.CloneStateForRefusal(refused);
                        refused.Requester = actor;
                        refused.RequestId = msg.RequestId;
                        SessionGateway.Send(refused, LiteNetLib.DeliveryMethod.ReliableOrdered);
                        return;
                    }
                    e.InventorySlot = -1;
                    SetHolder(e, 0);
                    _localHeld.Remove(e.Item);
                    e.Item.held = null;
                    RestoreHiddenVisualsOnly(e.Item);
                    bool vanillaSocket = exactHook;
                    bool hung = vanillaSocket && HasVerifiedNativeLampHook(e.Item, hook);
                    if (!hung)
                    {
                        SetProxyAttached(e.Item, false);
                        bool supportReady = true;
                        if (!vanillaSocket)
                            ApplyWirePose(e.Item, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, Vector3.zero,
                                          FoldableState.Capture(e.Item), e.Item.health, e.Item.sold, e.Item.nailed, held: false);
                        else
                        {
                            SnapHangableToHook(e.Item, hook);
                            if (hookFrame == CoordFrame.Boat)
                            {
                                EnsureBoatParentState(e.Item, hookBoat);
                                supportReady = e.Item.currentActualBoat == BoatLocator.FindByIndex(hookBoat) &&
                                    e.Item.currentWalkCol != null;
                            }
                            else if (e.Item.currentActualBoat != null) EnsureWorldParentState(e.Item);
                        }
                        var hangableItem = e.Item.GetComponent<HangableItem>();
                        try
                        {
                            hung = vanillaSocket ? supportReady && TryReplayVanillaLampSocket(e.Item, hook) :
                                (hangableItem.IsHanging() || (hook.OnItemClick(e.Item) && hangableItem.IsHanging()));
                        }
                        catch (Exception ex)
                        {
                            Plugin.Logger.LogWarning("[ItemSync] LampHook replay: " + ex.Message);
                            hung = vanillaSocket && HasVerifiedNativeLampHook(e.Item, hook);
                        }
                    }
                    // Old peers can still request a native click for a tool
                    // that the installed HHM patch takes into its own holder.
                    if (!hung && HooksHangMoreCompat.IsAttached(e.Item)) return;
                    StageAcceptedAckCorrelation(e, actor, msg.RequestId, allowCorrelation: true, out var lampAck);
                    if (!hung)
                    {
                        // An occupied or failed socket must not unset the real
                        // occupant's joint; only reset this item's unattached proxy.
                        if (vanillaSocket) ClearUnbackedNativeLampClaim(e.Item);
                        ClearStaleHangFlags(e.Item);
                        var releaseFrame = vanillaSocket
                            ? (e.Item.currentActualBoat != null ? CoordFrame.Boat : CoordFrame.World)
                            : msg.Frame;
                        EnterFreeDynamic(e.Item, releaseFrame, Vector3.zero, "host lamp-hook occupied #" + e.Index);
                        e.WasActive = false;
                        var freeState = BuildState(e, _clock.ServerTick);
                        ApplyAcceptedReplyCorrelation(freeState, in lampAck);
                        freeState.HolderNetId = 0;
                        freeState.Attached = false;
                        RecordHostSentPose(e, freeState, clearDeferredFar: true);
                        e.WasActive = !InCrate(e.Item) && !e.Item.nailed && !ItemComponents.InStove(e.Item) && !IsHanging(e.Item);
                        SessionGateway.Send(freeState, LiteNetLib.DeliveryMethod.ReliableOrdered);
                        Remember("reject lamp-hook #" + e.Index + " hook=" + msg.CrateId + " occupied, actor=" + actor);
                        return;
                    }
                    if (vanillaSocket)
                    {
                        if (!PublishLegacyHookAttachment(e, hook)) _pendingLegacyLampHooks[e.Item] = hook;
                        return;
                    }
                    SnapHangableToHook(e.Item, hook);
                    MoveProxyToItem(e.Item, kinematic: true, Vector3.zero);
                    SetProxyAttached(e.Item, true);
                    WindicatorsCompat.SyncVisual(e.Item, remoteHeld: false, inInventory: false, attached: true);
                    RestoreInteractableLayer(e.Item);
                    SetRootCollider(e.Item, true);
                    try
                    {
                        var irb = e.Item.GetItemRigidbody();
                        var body = irb != null ? irb.GetBody() : null;
                        if (body != null) body.detectCollisions = true;   // MoveProxyToItem(kinematic) turned it off
                    }
                    catch { }
                    var hookState = BuildState(e, _clock.ServerTick);
                    ApplyAcceptedReplyCorrelation(hookState, in lampAck);
                    hookState.HolderNetId = 0;
                    hookState.Attached = true;
                    RecordHostSentPose(e, hookState, clearDeferredFar: true);
                    e.WasActive = false;
                    SessionGateway.Send(hookState, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    Remember("in lamp-hook #" + e.Index + " -> hook=" + msg.CrateId + " actor=" + actor);
                }
                else
                {
                    if (e.Item != null)
                    {
                        StageAcceptedAckCorrelation(e, actor, msg.RequestId, allowCorrelation: true, out var missingHookAck);
                        e.InventorySlot = -1;
                        SetHolder(e, 0);
                        _localHeld.Remove(e.Item);
                        e.Item.held = null;
                        ApplyWirePose(e.Item, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, Vector3.zero,
                                      FoldableState.Capture(e.Item), e.Item.health, e.Item.sold, e.Item.nailed, held: false);
                        ClearStaleHangFlags(e.Item);
                        EnterFreeDynamic(e.Item, msg.Frame, Vector3.zero, "host lamp-hook missing #" + e.Index);
                        e.WasActive = false;
                        var freeState = BuildState(e, _clock.ServerTick);
                        ApplyAcceptedReplyCorrelation(freeState, in missingHookAck);
                        freeState.HolderNetId = 0;
                        freeState.Attached = false;
                        RecordHostSentPose(e, freeState, clearDeferredFar: true);
                        e.WasActive = !InCrate(e.Item) && !e.Item.nailed && !ItemComponents.InStove(e.Item) && !IsHanging(e.Item);
                        SessionGateway.Send(freeState, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    }
                    Remember("reject lamp-hook item=" + msg.InstanceId + " hook=" + msg.CrateId);
                }
                return;
            }

            bool releasedConfirmedHand = msg.Action == ItemAction.Drop && e.HolderNetId == actor && actor != 0 &&
                msg.RequestId != 0;
            // Capture before the held entry loses its custody. This observation
            // is not a license to ignore a later restore or newer revision.
            ulong preDropPlacementObservation = releasedConfirmedHand ? CapturePreDropPlacementObservation(e.InstanceId) : 0;
            bool memberReleased = releasedConfirmedHand && !msg.Attached && SessionGateway.IsDedicatedPlaying &&
                Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsReleasedMissionDelivery == true;
            if (msg.Action == ItemAction.Pickup)
            {
                WakeSupportedItems(e.Item);
                if (e.Item is ShipItemLampHook pickedHook) ReleaseLegacyHookOccupant(pickedHook);
                e.InventorySlot = -1;
                SetHolder(e, actor);
                _localHeld[e.Item] = actor;
                SetProxyAttached(e.Item, false);   // vanilla OnPickup ran only on the client's copy
                HangingHammocksCompat.Apply(e.Item, "");
                DisconnectHangable(e.Item);
                ItemComponents.ClearCookBinding(e.Item);
                ItemComponents.ApplyInstruments(e.Item, msg.Details);
                // Выгрузка из телеги/крейта: ваниль зовёт PickUpItem ВНУТРИ WithdrawItem, поэтому этот
                // Pickup приходит РАНЬШЕ Cargo/Crate-запроса. Зеркалим членство прямо из запроса
                // (идемпотентно), иначе state уйдёт со старым CargoPort/CrateId и клиент по эху засунет
                // только что выданный в руку предмет обратно в carrier/крейт.
                ApplyCrateMembership(e.Item, msg.CrateId);
                ApplyCargoMembership(e.Item, msg.CargoPort);
                ReleaseNativeContainerReplica(e);
            }
            else if (msg.Action == ItemAction.Drop)
            {
                e.InventorySlot = -1;
                SetHolder(e, 0);
                _localHeld.Remove(e.Item);
                e.Item.held = null;
                ReleaseNativeContainerReplica(e);
            }
            else
            {
                if (e.HolderNetId == actor) SetPuppet(e.Item, true);                    // keep it a clean puppet while held
            }

            bool freshHolderState = (msg.Action == ItemAction.State || msg.Action == ItemAction.Drop) &&
                NativeConsumptionWire.CanApplyHolderScalars(e.NativeConsumeRevision, msg.KnownRevision) &&
                !e.ContentEpoch.SupersedesClientScalars(actor, msg.KnownRevision);
            bool acceptClientScalars = freshHolderState && !IsConsumableItem(e.Item, e.PrefabIndex);
            // A vanilla lamp burns/refuels only on the authority. Old clients send a
            // generic State immediately after LoadFuel; it must not bypass the paired commit.
            if (e.Item is ShipItemLight) msg.Health = e.Item.health;
            bool worldDrop = msg.Action == ItemAction.Drop && msg.Frame == CoordFrame.World;
            bool delayedContainerDrop = msg.Action == ItemAction.Drop && msg.CargoIndex == -2;
            bool attachedDrop = msg.Action == ItemAction.Drop && msg.Attached;
            bool looseBoatDrop = msg.Action == ItemAction.Drop && msg.Frame == CoordFrame.Boat && !attachedDrop &&
                !msg.Nailed && !e.Item.nailed && !InCrate(e.Item) && CargoPortOf(e.Item)<0 &&
                !ItemComponents.InStove(e.Item) && !IsHanging(e.Item) && !HooksHangMoreCompat.IsAttached(e.Item) &&
                !HangingHammocksCompat.IsHung(e.Item);
            // An interactive State is an absolute result of the player's action and is taken whole.
            if (acceptClientScalars && (msg.Action == ItemAction.Drop || (msg.Action == ItemAction.State && !msg.IsInteraction)))
                msg.Health = KeepWorldOwned(e, msg.Details, msg.Health, captureModPayloads: false);
            // The holder's pose stream is played from a buffer (ApplyClientHeldOnHost); a pose from
            // anyone else, and every other action, is put down at once as before.
            bool oarWaterChanged = false;
            if (msg.Action == ItemAction.Pose)
            {
                if (e.HolderNetId != actor)
                {
                    // Reject unowned Pose instead of falling through into ApplyWirePose(..., held: false)
                    // which would spawn the item floating in mid-air at the stale hand position.
                    float now = Time.unscaledTime;
                    if (now >= e.UnownedPoseResyncAt)
                    {
                        e.UnownedPoseResyncAt = now + 1f;
                        e.UnownedPoseBoat = msg.BoatIndex;
                        var resyncState = BuildState(e, _clock.ServerTick);
                        SessionGateway.Send(resyncState, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    }
                    return;
                }
                var previous = e.HeldSample;
                BufferClientHeldPose(e, msg);
                if (e.Item is ShipItemOar oar && ReferenceEquals(e.HeldSample, msg) && ValidOarWaterAmount(msg.Amount))
                {
                    RecordRemoteOarAmount(oar, msg.Amount);
                    oarWaterChanged = previous == null || previous.Amount != msg.Amount;
                }
            }
            else if (msg.Action == ItemAction.State && (preservePendingRelease || e.HolderNetId == actor || e.Item is ShipItemLight))
            {
                if (acceptClientScalars)
                    ApplyScalarState(e.Item, msg.Amount, msg.Health, msg.Sold,
                        preservePendingRelease ? e.Item.nailed : msg.Nailed, msg.LightOn);
            }
            else if (!attachedDrop && (looseBoatDrop || delayedContainerDrop) && msg.Frame == CoordFrame.Boat &&
                BoatLocator.FindByIndex(msg.BoatIndex) == null)
            {
                // The logical drop and ordinary scalars are accepted even when
                // ApplyWirePose cannot yet resolve a native hull transform.
                if (acceptClientScalars)
                    ApplyScalarState(e.Item, msg.Amount, msg.Health, msg.Sold, msg.Nailed, msg.LightOn);
            }
            else
                ApplyWirePose(e.Item, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, msg.Vel,
                              acceptClientScalars ? msg.Amount : FoldableState.Capture(e.Item),
                              acceptClientScalars ? msg.Health : e.Item.health,
                              acceptClientScalars ? msg.Sold : e.Item.sold, acceptClientScalars ? msg.Nailed : e.Item.nailed,
                              e.HolderNetId != 0 || worldDrop || delayedContainerDrop || looseBoatDrop || attachedDrop || HangingHammocksCompat.IsHung(e.Item),
                              lightOn: acceptClientScalars ? (bool?)msg.LightOn : null,
                              preserveNailedState: msg.Action == ItemAction.State);
            if (acceptClientScalars)
                ItemComponents.Apply(e.Item, msg.Details);
            else if (freshHolderState)
                TryApplyWorldContentScrollPresentation(e, msg.Details, freshHolderState);
            bool preDropWasActive = e.WasActive;
            bool scheduledLostRoute = false;
            if (msg.Action == ItemAction.Pickup)
                EnterRemoteHeldVisual(e.Item, "host pickup #" + e.Index);
            else if (msg.Action == ItemAction.Drop)
            {
                if (attachedDrop)
                    EnterAttachedStatic(e.Item, msg.Frame, "host place #" + e.Index);
                else if (PendingDeckPlacementWitness.NeedsDelayedRelease(delayedContainerDrop, looseBoatDrop,
                    !looseBoatDrop || DropProjectionReady(e.Item, msg.Frame, msg.BoatIndex)))
                {
                    bool scheduled = ScheduleFreeDynamic(e.Item, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, msg.Vel,
                        "host delayed drop #" + e.Index, preDropPlacementObservation,
                        hasValidatedDropScope ? (DeckDropScope?)validatedDropScope : null);
                    scheduledLostRoute = !scheduled && msg.Frame == CoordFrame.Boat &&
                        !InCrate(e.Item) && !ItemComponents.InStove(e.Item);
                }
                else
                    EnterFreeDynamic(e.Item, msg.Frame, msg.Vel, "host drop #" + e.Index, msg.BoatIndex);
                // Keep BuildState from reading a hand-to-drop history spike; WasActive is re-armed
                // below after RecordHostSentPose for dynamic drops.
                e.WasActive = false;
            }
            StageAcceptedAckCorrelation(e, actor, msg.RequestId, allowCorrelation: !continuous,
                out var finalAck, previousWasActiveOverride: preDropWasActive);
            if (scheduledLostRoute || !TryBuildAcceptedItemState(e, out var state, out bool pendingRelease))
            {
                RestoreAcceptedAckCorrelation(e, in finalAck);
                if (!scheduledLostRoute && !continuous && msg.RequestId != 0)
                    EnqueueDeferredAppliedReply(e, msg, actor, attachedDrop, memberReleased, atHead: drainingDeferred);
                return;
            }
            ApplyAcceptedReplyCorrelation(state, in finalAck);
            if (msg.Action != ItemAction.Pose && msg.Action != ItemAction.State && state.HolderNetId == actor)
                state.PoseTick = msg.Tick;
            // On drop, BuildState's velocity is derived from the position history and spikes because the
            // transform just teleported to the drop point — use the client's real rigidbody velocity
            // instead, or the dropped item would be flung off the ship on every receiver.
            if (msg.Action == ItemAction.Drop && !pendingRelease)
                state.Vel = ConvertDropWireVelocity(state, msg.Frame, msg.BoatIndex, msg.Vel);
            // A held oar can go wet/dry without a position change. A lost transition
            // would otherwise leave the observer in the wrong state after the stream settles.
            bool reliableRelay = oarWaterChanged || !(msg.Action == ItemAction.Pose && SessionGateway.CanSendUnreliable());
            RecordHostSentPose(e, state, clearDeferredFar: reliableRelay);
            if (msg.Action == ItemAction.Drop)
            {
                e.WasActive = !attachedDrop && !InCrate(e.Item) && !e.Item.nailed &&
                    !ItemComponents.InStove(e.Item) && !IsHanging(e.Item);
                e.ActiveQuietSeconds = 0f;
                e.ReleasedCargoRevision = memberReleased && state.HolderNetId == 0 && state.CrateId == 0 &&
                    state.CargoPort < 0 && state.InventorySlot < 0 && !state.Attached && !state.Nailed
                    ? state.Revision : 0;
                e.ReleasedCargoUntil = Time.realtimeSinceStartup + 5f;
            }
            // A holder's resting pose arrives reliably and is relayed the same way: no later packet would repair it.
            SessionGateway.Send(state, reliableRelay
                ? LiteNetLib.DeliveryMethod.ReliableOrdered : LiteNetLib.DeliveryMethod.Unreliable);
            if (msg.Action != ItemAction.Pose && msg.IsInteraction)
                Remember("in " + msg.Action + " #" + e.Index + " actor=" + actor + " " + PoseLabel(msg.Frame, msg.BoatIndex, msg.Pos));
        }

        public void OnItemState(ItemStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if(QuarantineBlocks(msg.InstanceId,msg.Revision))return;
            if (OlderThanManagedCarrier(msg.InstanceId, msg.Revision)) return;
            // Scoped replay runs as a provisional member before the host manifest.
            // Promotion can discard the queued puppet pose. Preserve the mod's
            // geometry separately so the first simulator doesn't publish an empty bed.
            if (msg.Details?.Hammock != null &&
                Runtime.CoopBehaviour.Instance?.Dedicated?.IsApplyingJoinCatchUp(fromPeer) == true &&
                !_tombstones.Contains(msg.InstanceId))
            {
                var known = HostLookup(msg.InstanceId, msg.PrefabIndex);
                if (known == null || known.Revision <= msg.Revision)
                {
                    var item = known?.Item;
                    if (item == null) item = FindLiveItem(msg.InstanceId, msg.PrefabIndex);
                    if (item != null && item.held == null && (msg.Details.Hammock.Length == 0 || item.nailed))
                    {
                        HangingHammocksCompat.Apply(item, msg.Details.Hammock);
                        Plugin.Logger?.LogDebug("[HangingHammocks] Staged geometry for #" + msg.InstanceId);
                    }
                }
            }
            if (TryApplyItemState(msg) != ItemApplyStatus.Applied) QueueState(msg);
        }
        private ItemApplyStatus TryApplyItemState(ItemStateMsg msg, bool operationResult = false,
            bool acceptLeaderHandSnapshot = false)
        {
            if (OlderThanManagedCarrier(msg.InstanceId, msg.Revision) || BlocksNativeLampLegacyItem(msg.InstanceId) ||
                BlocksNativeLampLegacyItem(msg.CrateId)) return ItemApplyStatus.Applied;
            if ((!SessionGateway.IsBubbleMember() && !acceptLeaderHandSnapshot) || _tombstones.Contains(msg.InstanceId))
                return ItemApplyStatus.Applied;
            // Direct crate membership wins over inherited cart metadata. The
            // root crate may be in a cart; its children are not separate cart rows.
            if (SessionGateway.IsDedicatedActive && msg.CrateId > 0)
            {
                if (msg.CrateId == msg.InstanceId) return ItemApplyStatus.Applied;
                msg.CargoPort = -1;
            }
            var deferredIssue = SailwindCoop.WorldServer.ItemAncestorIssue.None;
            if (_pendingDedicatedBootstrapSpawns.TryGet(msg.InstanceId, out var deferred) &&
                !MatchesDeferredBootstrapPlacement(deferred, msg.PrefabIndex, msg.Revision, msg.CrateId,
                    msg.CargoPort, msg.Frame, msg.BoatIndex, out deferredIssue))
                return ItemApplyStatus.Applied;
            if (!_hostIds.Contains(msg.InstanceId))
                return WaitForItemState(msg, "item identity");
            if (!_byInstanceId.TryGetValue(msg.InstanceId, out var e) || e.Item == null)
                e = TryMaterializeDeferredState(msg);
            if (e == null || e.Item == null) return WaitForItemState(msg, "item identity");
            if (e.PrefabIndex != msg.PrefabIndex) return WaitForItemState(msg, "prefab mismatch");

            // ForgetPose allows same-revision replays on return. A late state from the
            // previous bubble must not make the departed holder's hand visible again.
            if (e.ParkedRemoteHand && msg.HolderNetId != 0 && msg.HolderNetId != SessionGateway.LocalNetId() &&
                Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles?.HasMember(msg.HolderNetId) != true)
                return ItemApplyStatus.Applied;

            if (acceptLeaderHandSnapshot && (e.Revision > msg.Revision || LocalHand(e.Item) || InPersonalInventory(e.Item)))
                return ItemApplyStatus.Applied;
            if (acceptLeaderHandSnapshot && LeaderHandSnapshotAlreadyBuffered(e, msg))
                return ItemApplyStatus.Applied;
            if (PlacementPending(e))
            {
                if (msg.Revision < e.Revision) return ItemApplyStatus.Applied;
                bool parentReady = msg.CrateId > 0
                    ? TryGetBootstrapCrateStage(msg.CrateId, deferredIssue, out _, out _, out _, out _)
                    : BootstrapSpatialReady(msg.Frame, msg.BoatIndex, 0, out _);
                if (!parentReady) return WaitForItemState(msg, "spatial parent");
            }
            uint myNetId = SessionGateway.LocalNetId();
            var accepted = e.Gate.CaptureSnapshot();
            long gateTick = e.RemotePose != null && SameHeldAttachment(e.RemotePose, msg)
                ? Math.Max(msg.SampleTick, e.RemotePose.SampleTick) : msg.SampleTick;
            if (!accepted.Receive(msg.Revision, gateTick, msg.Requester, msg.RequestId, myNetId, out bool semantic, out bool pose))
            {
                if (!e.Gate.Pending && msg.Revision == e.Gate.Version && e.RemotePose != null &&
                    msg.SampleTick < e.RemotePose.SampleTick && SameHeldAttachment(e.RemotePose, msg) && !LocalHand(e.Item))
                    e.HeldPose.Push(msg.SampleTick, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, msg.Vel);
                // A just-promoted leader already received this pose as a member,
                // but hasn't started its own playback of the remote hand yet.
                if (acceptLeaderHandSnapshot && !e.Gate.Pending && msg.Revision == e.Gate.Version &&
                    e.RemotePose != null && e.RemotePose.Revision == e.Gate.Version &&
                    e.RemotePose.HolderNetId == msg.HolderNetId)
                    StartLeaderHandPlayback(e, e.RemotePose);
                return ItemApplyStatus.Applied;
            }
            int localBeltSlot = PersonalInventorySlotOf(e.Item);
            bool locallyBelted = localBeltSlot >= 0;
            bool locallyHeld = locallyBelted || (msg.HolderNetId == myNetId && HeldItem() == e.Item);
            if (!operationResult && !acceptLeaderHandSnapshot && !semantic && !locallyHeld && msg.HolderNetId != myNetId &&
                !_pendingBootstrapMemberships.TryGet(msg.InstanceId, out _) &&
                e.AppliedLocalRequest == e.LastLocalRequest && !ItemComponents.HasPendingBinding(e.Item) &&
                ItemSemanticState.Equal(e.AppliedRemoteState, msg))
            {
                bool fastStored = ApplyNativeContainerReplica(e, msg.CrateId, msg.CargoPort, membershipChanged: false);
                bool fastPoseApplied = false;
                if (pose && !fastStored)
                {
                    PushRemoteItemPose(e, msg);
                    fastPoseApplied = true;
                }
                _pendingBootstrapMemberships.Remove(msg.InstanceId);
                e.Gate.Commit(accepted);
                ApplyPendingDropPlacementFromState(e, msg, fastPoseApplied,
                    IsLooseAppliedItemState(e, msg, locallyHeld, locallyBelted, fastStored));
                ForgetAcknowledgedInteraction(e, msg, myNetId);
                CompleteCargoWithdrawal(e, msg, myNetId);
                return ItemApplyStatus.Applied;
            }
            if (!ItemComponents.BindingsReady(e.Item, msg.Details, out var stoveTargets))
                return WaitForItemState(msg, "stove binding");
            // A legacy world/boat attachment is not a free physics sample. Install the
            // announced hull membership explicitly before playback; keep exact typed
            // sockets, cookers, containers and mod-managed bonds on their own paths.
            if (!locallyHeld && msg.Attached && msg.Frame == CoordFrame.Boat && msg.HolderNetId == 0 &&
                msg.InventorySlot < 0 && msg.CrateId == 0 && msg.CargoPort < 0 &&
                !BlocksNativeLampLegacyItem(e.InstanceId) && !InStove(e) &&
                (msg.Details?.CookStoveId ?? 0) == 0 && msg.Details?.FuelInserted != true &&
                !HooksHangMoreCompat.IsAttached(e.Item) && !HangingHammocksCompat.IsHung(e.Item))
            {
                var hull = BoatLocator.FindByIndex(msg.BoatIndex);
                if (hull == null) return WaitForItemState(msg, "attachment hull");
                if (e.Item.currentActualBoat != hull || e.Item.transform.parent != hull)
                {
                    EnsureBoatParentState(e.Item, msg.BoatIndex);
                    if (e.Item.currentActualBoat != hull || e.Item.currentWalkCol == null)
                        return WaitForItemState(msg, "attachment parent");
                }
            }
            if (!locallyHeld && (msg.CrateId != 0 || msg.CargoPort >= 0) && !MembershipTargetsReady(e.Item, msg))
                return WaitForItemState(msg, "container target");
            if (!locallyHeld && !ReleaseRejectedCargoHand(e, msg, myNetId))
                return WaitForItemState(msg, "rejected cargo handoff");
            // The writes below can partially succeed before a container or binding fails.
            e.AppliedRemoteState = null;
            e.PuppetSettled = false;
            e.PuppetSettledWorld = false;
            // Exit old containers before applying a new stove or container binding. Their
            // vanilla exits reset scale and colliders, which would undo a new native placement.
            if (!locallyHeld)
            {
                if (msg.CargoPort < 0)
                {
                    var abandonedCargo = TryApplyCargoMembership(e.Item, -1, projectAge: false);
                    if (abandonedCargo != ItemApplyStatus.Applied) return WaitForItemState(msg, "cargo exit", abandonedCargo);
                }
                if (msg.CrateId == 0)
                {
                    var abandonedCrate = TryApplyCrateMembership(e.Item, 0);
                    if (abandonedCrate != ItemApplyStatus.Applied) return WaitForItemState(msg, "crate exit", abandonedCrate);
                }
            }
            SetHolder(e, locallyBelted ? myNetId : msg.HolderNetId);
            e.InventorySlot = locallyBelted ? localBeltSlot : msg.InventorySlot;
            // Every accepted revision is complete; no individual metadata field bypasses ordering.
            // The one exception is an item this hand reports (SendHolderReport), for as long as the
            // host has nothing newer than the report: the hand has gone on since, and the host's
            // copy of it would put back what was drunk or smoked meanwhile. The values of the
            // host's world are still taken.
            bool ownReport = msg.RequestId != 0 && msg.Requester == myNetId && msg.RequestId == e.HolderReport &&
                LocalHand(e.Item) && !HasUnfinishedOperationResult(e.InstanceId);
            if (operationResult && !locallyHeld && msg.HolderNetId == 0 &&
                (msg.Details.CookSlot == ItemComponents.VittlesPanSlot || msg.Details.CookSlot <= ItemComponents.VittlesSoakSlotBase) &&
                LocalHand(e.Item))
                e.Item.held.DropItem();
            float amount = msg.Amount, health = msg.Health;
            bool maskedConsumption = NativeConsumptionWire.MaskReplicaScalars(e.NativeConsumeRevision,
                msg.Revision, e.Item.amount, e.Item.health, ref amount, ref health);
            // The server's lure projection may have already applied newer canonical health
            // while the ordinary pose gate still lags. Keep other fields and accept the pose.
            bool maskedRodWear = !ownReport && e.Item is ShipItemFishingRod &&
                e.PrefabIndex == SwapLureWire.RodPrefab && e.ConfirmedRodWearRevision > msg.Revision &&
                ModApi.ModApiRuntime.IsSwapLureNegotiated() && IsCurrentItemEntry(e) &&
                BetterFishingLureContract.KeepNewerRodWear(e.ConfirmedRodWearRevision, msg.Revision, e.Item.health, ref health);
            if (ownReport)
            {
                if (!maskedConsumption) ApplyWorldOwned(e, msg);
            }
            else
            {
                // A server-approved Take may arrive before an older bubble pose for this
                // same box. Units never go back in; a later purchase has a different ID.
                if (amount > e.Item.amount && ConsumableBoxCapacity(e.PrefabIndex) > 0 &&
                    IsConsumableItem(e.Item, e.PrefabIndex)) amount = e.Item.amount;
                ApplyScalarState(e.Item, amount, health, msg.Sold, msg.Nailed, msg.LightOn);
                if (maskedConsumption && e.Item is ShipItemSoup pot && msg.Details != null)
                {
                    // Pose/drop at the confirmed revision may move the pot, never rewind the seven recipe fields.
                    msg.Details.RecipeKind = 1; msg.Details.Water = pot.currentWater; msg.Details.Energy = pot.currentEnergy;
                    msg.Details.UncookedEnergy = pot.currentUncookedEnergy; msg.Details.SoupSalted = pot.currentSalted;
                    msg.Details.SoupSpoiled = pot.currentSpoiled; msg.Details.Vitamins = pot.currentVitamins;
                    msg.Details.Protein = pot.currentProtein;
                }
                ItemComponents.Apply(e.Item, msg.Details, stoveTargets);
            }
            if (!locallyHeld)
            {
                if (msg.CrateId != 0)
                {
                    var crate = TryApplyCrateMembership(e.Item, msg.CrateId);
                    if (crate != ItemApplyStatus.Applied) return WaitForItemState(msg, "crate apply", crate);
                }
                if (msg.CargoPort >= 0)
                {
                    var cargo = TryApplyCargoMembership(e.Item, msg.CargoPort, projectAge: false);
                    if (cargo != ItemApplyStatus.Applied) return WaitForItemState(msg, "cargo apply", cargo);
                }
                ConfirmAuthoritativeCargoMembership(e.Item, msg.CargoPort, msg.Revision);
                SetProxyAttached(e.Item, msg.CrateId != 0 || msg.Attached || (msg.Details?.CookStoveId ?? 0) != 0);
                // The host refused a hook this client hung the item on (occupied there), or another
                // player took it: a joint made by this machine's own hook click must not stay.
                if (!msg.Attached && msg.HolderNetId != myNetId) DisconnectHangable(e.Item);
            }
            if (ItemComponents.HasPendingBinding(e.Item)) return WaitForItemState(msg, "binding apply");
            bool wasContained = e.NativeContainerReplica;
            bool stored = !locallyHeld && !InStove(e) &&
                ApplyNativeContainerReplica(e, msg.CrateId, msg.CargoPort, membershipChanged: true);
            bool poseApplied = false;
            if (!stored)
            {
                if (wasContained && msg.InventorySlot < 0 && msg.CrateId == 0 && msg.CargoPort < 0 && !InStove(e))
                    ReleaseNativeContainerReplica(e);
                else
                    e.NativeContainerReplica = false;
                // Free items use remote visuals; a piece of fuel inside the stove keeps its
                // native child transform and collider state, just like crate/cart contents.
                if (locallyBelted) RestoreLocalInventoryVisual(e.Item, inInventory: true);
                else if (!InStove(e)) SetRemoteInventoryVisual(e.Item, hidden: msg.InventorySlot >= 0 && msg.HolderNetId != myNetId);
                if (!locallyHeld && (pose || wasContained))
                {
                    PushRemoteItemPose(e, msg);
                    poseApplied = true;
                }
            }
            if (!locallyHeld)
                WindicatorsCompat.SyncVisual(e.Item,
                    remoteHeld: msg.HolderNetId != 0 && msg.HolderNetId != myNetId && msg.InventorySlot < 0,
                    inInventory: msg.InventorySlot >= 0 || msg.CrateId != 0 || msg.CargoPort >= 0,
                    attached: msg.Attached);
            EconomyOverhaulCompat.ReceiveCondition(e.InstanceId, e.PrefabIndex, msg.Extras, e.Item);
            if (PlacementPending(e)) _pendingDedicatedBootstrapSpawns.Remove(msg.InstanceId);
            e.AppliedRemoteState = ownReport || locallyHeld || maskedConsumption || maskedRodWear ? null : msg;
            e.AppliedLocalRequest = e.LastLocalRequest;
            _pendingBootstrapMemberships.Remove(msg.InstanceId);
            // AppliedRemoteState is a pose/dedup cache, cleared for a local hand or belt
            // even when we just installed its exact scalar. Do not lose that wear evidence.
            if (!ownReport && !maskedConsumption && !maskedRodWear) ObserveConfirmedRodWear(e, msg.Revision, msg.Health);
            ObserveNativeWaterItemState(e, msg, appliedScalars: !ownReport && !maskedConsumption);
            e.ParkedRemoteHand = false;
            e.Gate.Commit(accepted);
            ApplyPendingDropPlacementFromState(e, msg, poseApplied,
                IsLooseAppliedItemState(e, msg, locallyHeld, locallyBelted, stored));
            e.ConfirmedLocalHand = msg.HolderNetId == myNetId && msg.InventorySlot < 0 && locallyHeld && !locallyBelted;
            ForgetAcknowledgedInteraction(e, msg, myNetId);
            if (acceptLeaderHandSnapshot && !locallyHeld)
                StartLeaderHandPlayback(e, msg);
            CompleteCargoWithdrawal(e, msg, myNetId);
            return ItemApplyStatus.Applied;
        }

        private bool IsLooseAppliedItemState(ItemEntry e, ItemStateMsg msg, bool locallyHeld, bool locallyBelted, bool stored)
        {
            if (e?.Item == null || msg == null || locallyHeld || locallyBelted || stored) return false;
            if (msg.HolderNetId != 0 || msg.InventorySlot >= 0 || msg.CrateId != 0 || msg.CargoPort >= 0 ||
                msg.Attached || msg.Nailed || InStove(e) ||
                (msg.Details?.CookStoveId ?? 0) != 0 || msg.Details?.FuelInserted == true ||
                IsHanging(e.Item) || HooksHangMoreCompat.IsAttached(e.Item) ||
                HooksHangMoreCompat.VerifiedHook(e.Item) != null || HangingHammocksCompat.IsHung(e.Item))
                return false;
            return msg.Frame == CoordFrame.Boat || msg.Frame == CoordFrame.World;
        }

        private static bool LeaderHandSnapshotAlreadyBuffered(ItemEntry entry, ItemStateMsg state) =>
            DedicatedItemPolicy.IsDuplicateLeaderHandSnapshot(entry.Revision, entry.HolderNetId,
                entry.HeldSample?.Tick, state.Revision, state.HolderNetId, state.SampleTick);

        private void StartLeaderHandPlayback(ItemEntry entry, ItemStateMsg state)
        {
            if (!DedicatedItemPolicy.MaySeedRemoteHand(entry.HolderNetId, entry.InventorySlot,
                entry.HeldSample?.Tick, state.HolderNetId, state.SampleTick)) return;
            entry.Revision = Math.Max(entry.Revision, state.Revision);
            _localHeld[entry.Item] = state.HolderNetId;
            CancelPendingDynamic(entry.Item);
            EnterRemoteHeldVisual(entry.Item, "server hand snapshot #" + entry.InstanceId);
            BufferClientHeldPose(entry, new ItemRequestMsg
            {
                Frame = state.Frame, BoatIndex = state.BoatIndex, Tick = state.SampleTick,
                Pos = state.Pos, Rot = state.Rot, Vel = state.Vel,
            });
        }

        private void PushRemoteItemPose(ItemEntry e, ItemStateMsg msg)
        {
            e.PuppetSettled = false;
            e.PuppetSettledWorld = false;
            InvalidateLooseCache();
            var previous = e.RemotePose;
            if (previous != null && msg.SampleTick < previous.SampleTick && SameHeldAttachment(previous, msg))
            {
                e.HeldPose.Push(msg.SampleTick, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, msg.Vel);
                return;
            }
            bool frameChanged = previous == null || previous.Frame != msg.Frame ||
                (msg.Frame == CoordFrame.Boat && previous.BoatIndex != msg.BoatIndex);
            bool attachmentChanged = previous == null || previous.HolderNetId != msg.HolderNetId ||
                previous.InventorySlot != msg.InventorySlot || previous.CrateId != msg.CrateId ||
                previous.CargoPort != msg.CargoPort || previous.Attached != msg.Attached ||
                previous.Nailed != msg.Nailed ||
                previous.Details?.CookStoveId != msg.Details?.CookStoveId ||
                previous.Details?.CookSlot != msg.Details?.CookSlot ||
                previous.Details?.FuelStoveId != msg.Details?.FuelStoveId ||
                previous.Details?.FuelInserted != msg.Details?.FuelInserted;
            bool keepPendingDrop = e.PendingDrop && msg.HolderNetId == 0 && msg.InventorySlot < 0 &&
                msg.CrateId == 0 && msg.CargoPort < 0 && !msg.Attached && !msg.Nailed &&
                e.PendingDropFrame == msg.Frame &&
                (msg.Frame != CoordFrame.Boat || e.PendingDropBoatIndex == msg.BoatIndex);
            var keptDropShape = keepPendingDrop ? e.DropShape : null;
            bool freePendingCancel = e.PendingDrop && !keepPendingDrop && e.Item != null &&
                msg.HolderNetId == 0 && msg.InventorySlot < 0 && msg.CrateId == 0 &&
                msg.CargoPort < 0 && !msg.Attached && !msg.Nailed;
            Vector3 handoverWorld = freePendingCancel ? e.Item.transform.position : Vector3.zero;
            if (!attachmentChanged && frameChanged && msg.HolderNetId != 0)
                e.Net.Clear();
            else if (frameChanged || attachmentChanged) ResetItemPose(e);
            if (keepPendingDrop)
            {
                e.PendingDrop = true;
                e.DropShape = keptDropShape;
            }
            else if (freePendingCancel)
            {
                e.PendingDropHandover = true;
                e.PendingDropHandoverWorld = handoverWorld;
            }
            if (frameChanged) ConfigureNetFrame(e, msg.Frame, msg.BoatIndex);
            bool freeWorld = msg.HolderNetId == 0 && msg.Frame == CoordFrame.World && msg.InventorySlot < 0 &&
                msg.CrateId == 0 && msg.CargoPort < 0 && !msg.Attached && !msg.Nailed;
            bool activeWorldMotion = msg.Vel.sqrMagnitude > ItemStreamPolicy.MinMoveSpeedSq;
            if (freeWorld && e.ClientFloatingOnCrest && activeWorldMotion)
                e.ClientFloatingOnCrest = false;
            if (msg.HolderNetId == 0 && msg.Frame == CoordFrame.World && !e.ClientFloatingOnCrest &&
                (e.FreePlayback != null || msg.Vel.sqrMagnitude > 0.0001f || (!frameChanged && Quaternion.Angle(previous.Rot, msg.Rot) > 0.1f)))
            {
                e.FreePlayback ??= new PlayerPlaybackClock();
                double localNow = _clock.LocalTimeMs;
                if (msg.Vel.sqrMagnitude <= 1e-8f)
                    e.FreePlayback.ObserveIdle(msg.SampleTick, localNow + _clock.OffsetMs, localNow);
                else
                    e.FreePlayback.Observe(msg.SampleTick, localNow + _clock.OffsetMs, localNow);
            }
            e.RemotePose = msg;
            if (freeWorld)
            {
                e.ClientFloatChecked = false;
                e.ClientFloatProbeTries = 0;
            }
            else
            {
                e.ClientFloatingOnCrest = false;
                e.ClientFloatChecked = true;
                e.ClientFloatProbeTries = 0;
            }
            if (msg.HolderNetId != 0) e.HeldPose.Push(msg.SampleTick, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, msg.Vel);
            e.Net.Push(msg.SampleTick, msg.Pos, msg.Rot, msg.Vel);
        }

        private static bool SameHeldAttachment(ItemStateMsg a, ItemStateMsg b)
            => a.HolderNetId != 0 && a.HolderNetId == b.HolderNetId && a.Requester == b.Requester && a.RequestId == b.RequestId &&
               a.InventorySlot == b.InventorySlot && a.CrateId == b.CrateId && a.CargoPort == b.CargoPort &&
               a.Attached == b.Attached && a.Nailed == b.Nailed &&
               a.Details?.CookStoveId == b.Details?.CookStoveId && a.Details?.CookSlot == b.Details?.CookSlot &&
               a.Details?.FuelStoveId == b.Details?.FuelStoveId && a.Details?.FuelInserted == b.Details?.FuelInserted;

        private void ReceiveHistoricalHeldPose(ItemEntry e, ItemRequestMsg msg, uint actor)
        {
            var latest = e.HeldSample;
            if (latest == null || e.HolderNetId != actor || latest.RequestId != msg.RequestId ||
                msg.Tick >= latest.Tick || !e.Requests.Accept(actor, msg.RequestId, true)) return;
            CoordFrame frame = msg.Frame;
            ushort boatIndex = msg.BoatIndex;
            Vector3 pos = msg.Pos;
            Quaternion rot = msg.Rot;
            Vector3 vel = msg.Vel;
            if (!TrySanitizeDedicatedWirePose(ref frame, ref boatIndex, ref pos, ref rot, ref vel))
                return;
            // Another peer may still need a sample this host has already played.
            // Local playout decides only whether to display it, not whether to relay it.
            e.HeldPose.Push(msg.Tick, frame, boatIndex, pos, rot, vel);
            // Preserve current semantic fields and the newest source pose. Only the outgoing
            // sample uses the historical coordinates; never temporarily overwrite HeldSample.
            var state = BuildState(e, _clock.ServerTick);
            state.PoseTick = msg.Tick; state.Frame = frame; state.BoatIndex = boatIndex;
            state.Pos = pos; state.Rot = rot; state.Vel = vel;
            SessionGateway.Send(state, SessionGateway.CanSendUnreliable() ? LiteNetLib.DeliveryMethod.Unreliable : LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

#if DEBUG
        private float _nextPendingReport;
        private readonly Dictionary<string, int> _pendingAttemptsByReason = new Dictionary<string, int>();
#endif
        private ItemApplyStatus WaitForItemState(ItemStateMsg msg, string reason, ItemApplyStatus status = ItemApplyStatus.Pending)
        {
#if DEBUG
            _pendingAttemptsByReason.TryGetValue(reason, out int attempts);
            _pendingAttemptsByReason[reason] = attempts + 1;
            float now = Time.unscaledTime;
            if (now >= _nextPendingReport)
            {
                _nextPendingReport = now + 2f;
                var summary = new System.Text.StringBuilder();
                foreach (var count in _pendingAttemptsByReason)
                    summary.Append(count.Key).Append('=').Append(count.Value).Append(' ');
                Plugin.Logger.LogInfo("[ItemSync] Waiting for " + reason + " id=" + msg.InstanceId +
                    " pending=" + _pendingStates.Count + " sampleAgeMs=" + (_clock.ServerTick - msg.Tick) +
                    " attempts: " + summary);
                _pendingAttemptsByReason.Clear();
            }
#endif
            return status;
        }

        private void QueueState(ItemStateMsg msg)
        {
            ItemStateMsg previous;
            if (!_pendingStates.TryGetValue(msg.InstanceId, out previous) ||
                unchecked((int)(msg.Revision - previous.Revision)) > 0 ||
                (msg.Revision == previous.Revision &&
                    (msg.SampleTick > previous.SampleTick || (msg.SampleTick == previous.SampleTick && msg.Tick > previous.Tick))))
                _pendingStates[msg.InstanceId] = msg;
        }

        public void ClearRemoteActor(uint actorNetId)
        {
            if (actorNetId == 0) return;
            ForgetWaitingOperations(actorNetId);
            foreach (var child in _instruments.Values) child.Requests.RemoveActor(actorNetId);
            VittlesCompat.ForgetActor(actorNetId);
            BetterStovesCompat.ForgetActor(actorNetId);
            DiscardCargoPreparationsForActor(actorNetId);
            ForgetCargoActor(actorNetId);
            _deferredAcceptedRequests.RemoveForActor(actorNetId);
            _crateRequestScratch.Clear();
            foreach (var pair in _pendingCrateRequests)
                if (pair.Value.Actor == actorNetId) _crateRequestScratch.Add(pair.Key);
            foreach (int id in _crateRequestScratch) _pendingCrateRequests.Remove(id);
            _crateRequestScratch.Clear();

            int released = 0;
            int parked = 0;
            foreach (var e in _items)
            {
                if (e == null) continue;
                e.Requests.RemoveActor(actorNetId);
                if (e.Item == null || e.HolderNetId != actorNetId) continue;

                CancelPendingDynamic(e.Item);
                SetHolder(e, 0);
                var departureAction = DedicatedItemPolicy.ClassifyRemoteActorDeparture(
                    SessionGateway.IsDedicatedActive, e.InventorySlot);
                if (departureAction == RemoteActorDepartureAction.ParkBelt)
                {
                    // A player's disconnect/departure releases their hand, not their durable belt.
                    // Park a non-interactive replica until the holder withdraws with a new net ID.
                    ClearClientHeldPose(e);
                    ResetItemPose(e);
                    _localHeld.Remove(e.Item);
                    e.WasActive = false;
                    e.SemanticActive = false;
                    EnterRemoteInventoryHidden(e.Item, "parked belt #" + e.Index);
                    continue;
                }
                if (departureAction == RemoteActorDepartureAction.ParkHand)
                {
                    // Bubble departure is a visibility boundary, not an authoritative drop or disconnect:
                    // the holder may still carry the item in another bubble. Hide the local copy and keep it
                    // non-interactive and non-streaming without bumping revision until the server confirms a
                    // free release (e.g. real disconnect) or replays a public hand snapshot on return.
                    e.InventorySlot = -1;
                    e.ParkedRemoteHand = true;
                    e.Gate.ForgetPose();
                    ClearClientHeldPose(e);
                    ResetItemPose(e);
                    e.RemotePose = null;
                    e.AppliedRemoteState = null;
                    _localHeld.Remove(e.Item);
                    _solidCargo.Remove(e.Item);
                    if (!LocalHand(e.Item)) e.Item.held = null;
                    if (e.Item is ShipItemOar oar) RecordRemoteOarAmount(oar, -1f);
                    e.WasActive = false;
                    e.SemanticActive = false;
                    e.HostMoving = false;
                    EnterRemoteInventoryHidden(e.Item, "departed remote hand #" + e.Index);
                    WindicatorsCompat.SyncVisual(e.Item, remoteHeld: false, inInventory: true, attached: false);
                    parked++;
                    continue;
                }
                e.InventorySlot = -1;
                if (SessionGateway.IsBubbleLeader()) ClearClientHeldPose(e);
                _localHeld.Remove(e.Item);
                ReleaseRemoteActorItem(e.Item);

                if (SessionGateway.IsBubbleLeader() && SessionGateway.IsConnected())
                {
                    e.WasActive = false;
                    var releasedState = BuildState(e, _clock.ServerTick);
                    RecordHostSentPose(e, releasedState, clearDeferredFar: true);
                    e.WasActive = !InCrate(e.Item) && !e.Item.nailed && !ItemComponents.InStove(e.Item) && !IsHanging(e.Item);
                    SessionGateway.Send(releasedState, LiteNetLib.DeliveryMethod.ReliableOrdered);
                }
                released++;
            }

            if (released > 0 || parked > 0)
            {
                Remember("cleared actor " + actorNetId + " released=" + released + " parked=" + parked);
                Plugin.Logger.LogInfo("[ItemSync] Cleared actor " + actorNetId +
                    " items (released=" + released + ", parked=" + parked + ")");
            }
        }

        private ShipItem _seenHeld;
        private Quaternion _seenHeldRot;
        private int _seenHeldFrame = -1;
        private void SendLocalHeldPose(float dt)
        {
            if (!IsConnectedSession) return;
            bool isClient = IsClientSession;
            var held = HeldItem() as ShipItem;
            if (isClient)
            {
                // Every frame, not at the pose rate: what the player saw last frame, after every
                // LateUpdate (see NotifyDrop).
                _seenHeld = held; _seenHeldFrame = Time.frameCount;
                if (held != null) _seenHeldRot = held.transform.rotation;
            }
            float interval = 1f / Mathf.Max(1f, HeldPoseHz);
            _heldPoseTimer += dt;
            if (_heldPoseTimer < interval) return;
            float totalTimer = _heldPoseTimer;
            _heldPoseTimer %= interval;
            float stepDt = Mathf.Min(totalTimer - _heldPoseTimer, 0.2f);

            if (isClient)
            {
                if (held != null) StreamLocalPose(held);

                // Items the local player tucked into a personal belt slot (GPButtonInventorySlot) are no longer
                // pointer-held — vanilla parents them to a slot transform on the body. Without continuing to
                // stream their pose the host puppet would freeze at the pickup spot ("hangs in the air"). Keep
                // them riding the client's avatar by streaming the belt-local pose every tick; the host already
                // thinks the actor holds them (set at Pickup), so the Pose updates keep applying.
                // Also streams an item in hand that HeldItem() missed (it may read a different GoPointer).
                if (_localHeld.Count > 0)
                {
                    uint myNetId = SessionGateway.LocalNetId();
                    _poseScratch.Clear();
                    foreach (var kv in _localHeld)
                        if (kv.Value == myNetId) _poseScratch.Add(kv.Key);
                    foreach (var it in _poseScratch)
                    {
                        if (it == null || it == held) continue;
                        if (InPersonalInventory(it) || it.held != null) StreamLocalPose(it);
                    }
                }
            }

            PruneLocalPickupReasserts();
            StepOrphanHandWatchdog(held, stepDt);
        }

        /// <summary>A replay is only for an item still in the hand. Vanilla can destroy the item, and a
        /// hang or a container can take it, without a drop that reaches <see cref="NotifyDropCore"/>;
        /// a leftover key would hold <see cref="HasUnsettledAdminBodyFlight"/> for the whole session.
        /// Also retires orphaned <see cref="ItemEntry.PendingInteraction"/> (and expired member drop
        /// flags after promotion to leader) whose state gate already closed without an ItemState ack.</summary>
        private void PruneLocalPickupReasserts()
        {
            if (_pendingPickupReassert.Count != 0)
            {
                _poseScratch.Clear();
                foreach (var item in _pendingPickupReassert.Keys)
                    if (item == null || !LocalHand(item) || InPersonalInventory(item)) _poseScratch.Add(item);
                for (int i = 0; i < _poseScratch.Count; i++) _pendingPickupReassert.Remove(_poseScratch[i]);
                _poseScratch.Clear();
            }

            bool isLeader = SessionGateway.IsBubbleLeader();
            float now = Time.unscaledTime;
            for (int i = 0; i < _items.Count; i++)
            {
                var e = _items[i];
                if (e == null) continue;
                if (e.PendingInteraction != null && !_deferredRejectedDrops.ContainsKey(e.InstanceId) &&
                    (isLeader || e.Gate.PendingRequest != e.PendingInteraction.RequestId))
                {
                    TryRecoverExpiredInteraction(e);
                    e.PendingInteraction = null;
                }
                if (isLeader && (e.PendingDrop || e.PendingDropHandover) && now > e.PendingDropUntil)
                    e.PendingDrop = e.PendingDropHandover = false;
            }
            FlushExpiredInteractionRecovery(now);
        }

        private void TryRecoverExpiredInteraction(ItemEntry entry)
        {
            var request = entry.PendingInteraction;
            if (request == null || !entry.Gate.TakeExpiredRequest(request.RequestId)) return;
            var route = CurrentPendingDropRouteKey();
            // No replay or authoritative mutation, and no request addressed to a former writer.
            if (route.Leader == 0 || route.IsLeader || route.Bubble != entry.RequestBubble || route.Epoch != entry.RequestEpoch) return;
            if (!_expiredInteractionRecoveryRoute.Equals(route))
            {
                _expiredInteractionRecovery = default;
                _expiredInteractionRecoveryRoute = route;
            }
            // Retain a single coalesced intent until the ordinary baseline can be requested.
            // The existing 5s cadence limits requests, but is not a permanent per-route budget.
            _expiredInteractionRecovery.Queue();
        }

        private void FlushExpiredInteractionRecovery(float now)
        {
            var route = CurrentPendingDropRouteKey();
            if (!_expiredInteractionRecoveryRoute.Equals(route))
            {
                _expiredInteractionRecovery = default;
                _expiredInteractionRecoveryRoute = route;
            }
            bool canSend = route.IsValid && route.Leader != 0 && !route.IsLeader &&
                IsClientSession && _baselineReady && GameState.playing && !GameState.currentlyLoading;
            if (_expiredInteractionRecovery.TakeWhenReady(now, hasPending: true, canRequest: canSend)) SendReadyPing();
        }
        /// <summary>Send one unreliable Pose for a locally-carried item (hand or belt).</summary>
        private void StreamLocalPose(ShipItem item)
        {
            if (!_byItem.TryGetValue(item, out var e) || !IsCurrentItemEntry(e))
            {
                RefreshItems(force: false);
                if (!_byItem.TryGetValue(item, out e)) return;
            }
            if (IsBeltProjectionPending(e.InstanceId)) return;
            _localHeld[item] = SessionGateway.LocalNetId();
            if (!InPersonalInventory(item))
                SetPuppet(item, true);    // hand-held items stay visual/kinematic; belt slots need vanilla ItemRigidbody
            else
                RestoreLocalInventoryVisual(item, inInventory: true);
            if (!_hostIds.Contains(e.InstanceId)) return;
            if (_pendingPickupReassert.TryGetValue(item, out ushort pickupBoat))
            {
                if (!LocalHand(item) || InPersonalInventory(item))
                    _pendingPickupReassert.Remove(item);
                else
                {
                    // There is no recipient during a leader vacancy. Keep the
                    // request until a real leader can acknowledge this hand.
                    if (Runtime.CoopBehaviour.Instance?.Authority?.LeaderNetId == 0 ||
                        DeckAuthorityHeld(pickupBoat) || DeckAuthorityHeld(e)) return;
                    _pendingPickupReassert.Remove(item);
                    SendRequest(e, ItemAction.Pickup, reliable: true);
                    return;
                }
            }
            // The pose is boat-local on deck: an item held still (or parked on the belt) sends nothing.
            var msg = BuildRequest(e, ItemAction.Pose, _clock.ServerTick);
            bool oarAmountChanged = e.Item is ShipItemOar && (e.SentPose == null || !e.SentPose.Amount.Equals(msg.Amount));
            bool changed = e.SentPose == null || e.SentPose.Frame != msg.Frame || e.SentPose.BoatIndex != msg.BoatIndex ||
                (e.SentPose.Pos - msg.Pos).sqrMagnitude > 1e-6f || Quaternion.Angle(e.SentPose.Rot, msg.Rot) > 0.1f ||
                oarAmountChanged;
            var mode = e.PoseStream.Next(changed);
            if (mode == StreamSend.None) return;
            e.SentPose = msg;
            SessionGateway.Send(msg, mode == StreamSend.Reliable ? LiteNetLib.DeliveryMethod.ReliableOrdered : LiteNetLib.DeliveryMethod.Unreliable);
        }

        private void SendRequest(ItemEntry e, ItemAction action, bool reliable)
        {
            if (e == null || e.Item == null) return;
            if (SessionGateway.IsBubbleMember() && !_hostIds.Contains(e.InstanceId)) return;
            var msg = BuildRequest(e, action, _clock.ServerTick);
            if (reliable && (action == ItemAction.Inventory || action == ItemAction.Pickup))
            {
                var coop = Runtime.CoopBehaviour.Instance;
                if (coop?.Authority != null && coop.Dedicated != null)
                    _ownShoreDrops.RememberPart(msg,e,coop.Dedicated,coop.Dedicated.JoinTicket,SessionGateway.LocalNetId(),
                        coop.Authority.ActiveBubbleId,Time.unscaledTime);
            }
            SessionGateway.Send(msg, reliable ? LiteNetLib.DeliveryMethod.ReliableOrdered : LiteNetLib.DeliveryMethod.Unreliable);
        }

        private ItemRequestMsg BuildRequest(ItemEntry e, ItemAction action, long tick)
        {
            ResolveComponents(e);
            uint previousPending = 0;
            if (action != ItemAction.Pose && action != ItemAction.AltHeld)
            {
                previousPending = e.Gate.PendingRequest;
                if (++_nextRequest == 0) ++_nextRequest;
                e.LastLocalRequest = _nextRequest;
                e.Gate.Begin(_nextRequest);
                if (LocalHand(e.Item)) LocalPlayerBoat(resolveNow: true);
            }
            // Withdraw and Drop may run outside the LocalHand window. Sample the player's
            // current support instead of keeping the frame observed at the cargo carrier.
            bool usePlayerFrame = e.DropWithoutProxyVelocity &&
                (action == ItemAction.Drop || action == ItemAction.Cargo);
            BuildPose(e.Item, tick, out CoordFrame frame, out ushort boatIndex, out Vector3 pos, out Quaternion rot, out Vector3 vel, usePlayerFrame);
            // On drop/throw the meaningful velocity is the impulse Sailwind just applied to the
            // item's physics proxy, not the smoothed hand motion — read it straight off the body
            // so the host launches the throw authoritatively. The proxy simulates in the boat's
            // walk copy, so re-express it in the wire frame's axes.
            if (action == ItemAction.Drop)
            {
                Vector3 rbVel = RealItemVelocity(e.Item);
                if (rbVel.sqrMagnitude > 0.0001f)
                    vel = ProxyToWireAxes(e.Item, frame, rbVel);
            }
            ReadInventoryAndCargo(e.Item, out int personalSlot, out int cargoPort);
            if (action != ItemAction.Pose && action != ItemAction.AltHeld)
            {
                CargoWithdrawalLease(out uint bubble, out uint epoch);
                CargoPredictionInput prediction = action == ItemAction.Cargo && cargoPort < 0
                    ? CargoPredictionInput.BeginWithdrawal : action == ItemAction.Pickup || action == ItemAction.Drop
                    ? CargoPredictionInput.CompanionMove : CargoPredictionInput.Supersede;
                e.CargoWithdrawal.Observe(prediction, previousPending, e.LastLocalRequest,
                    SessionGateway.LocalNetId(), bubble, epoch);
            }
            var request = new ItemRequestMsg
            {
                Action = action,
                IsInteraction = action != ItemAction.Pose && action != ItemAction.AltHeld,
                RequestId = e.LastLocalRequest,
                KnownRevision = e.Gate.HasState ? e.Gate.Version : 0,
                LightOn = e.Light != null && LightSync.IsOn(e.Light),
                Extras = Array.Empty<float>(),
                Details = ItemComponents.Capture(e.Item),
                Index = e.Index,
                InstanceId = e.InstanceId,
                PrefabIndex = e.PrefabIndex,
                Tick = tick,
                Frame = frame,
                BoatIndex = boatIndex,
                Pos = pos,
                Rot = rot,
                Vel = vel,
                Amount = FoldableState.Capture(e.Item),
                Health = e.Item.health,
                Sold = e.Item.sold,
                Nailed = e.Item.nailed,
                CrateId = CrateIdOf(e),
                CargoPort = cargoPort,
                InventorySlot = personalSlot,
                Attached = IsProxyAttached(e.Item),
            };
            if (request.IsInteraction)
            {
                _deferredRejectedDrops.Remove(e.InstanceId);
                var authority = Runtime.CoopBehaviour.Instance?.Authority;
                // A withdrawal and its pickup can arrive in either order, and a held item can be
                // used before a leader acknowledges it. The live hand is checked again by
                // StreamLocalPose before replay.
                bool inHand = request.CrateId == 0 && cargoPort < 0 && personalSlot < 0 && LocalHand(e.Item);
                switch (PickupReassertPolicy.Decide(action == ItemAction.Pickup,
                    crateWithdrawal: action == ItemAction.Crate,
                    releases: action == ItemAction.Drop || action == ItemAction.Consume || action == ItemAction.LampHook,
                    vacant: authority?.LeaderNetId == 0, inHand: inHand))
                {
                    case PickupReassertChange.Arm:
                        _pendingPickupReassert[e.Item] = frame == CoordFrame.Boat ? boatIndex : BoatLocator.NoBoat;
                        break;
                    case PickupReassertChange.Cancel:
                        _pendingPickupReassert.Remove(e.Item);
                        break;
                }
                // Keep the actual request. Drop finalizes its throw/placement fields after BuildRequest.
                e.PendingInteraction = request;
                e.RequestBubble = authority?.ActiveBubbleId ?? 0;
                e.RequestEpoch = authority?.ActiveBubbleEpoch ?? 0;
                e.RequestGeneration = frame == CoordFrame.Boat ? BoatGenerationBook.Session.Get(boatIndex) : 0;
            }
            return request;
        }

        private static void ResolveComponents(ItemEntry e)
        {
            if (e.ComponentsResolved) return;
            e.ComponentsResolved = true;
            e.Saveable = e.Item.GetComponent<SaveablePrefab>();
            e.Food = e.Item.GetComponent<FoodState>();
            e.Cook = e.Item.GetComponent<CookableFood>();
            e.CrateInv = e.Item.GetComponent<CrateInventory>();
            e.Mug = e.Item.GetComponent<Mug>();
            e.Light = e.Item as ShipItemLight;
            if (!e.FuelResolved) { e.Fuel = e.Item.GetComponent<StoveFuel>(); e.FuelResolved = true; }
        }

        private ItemStateMsg _extraScratch;

        private static void RecordHostSentPose(ItemEntry e, ItemStateMsg state, bool clearDeferredFar = false)
        {
            if (e == null || state == null) return;
            e.HasHostSentPose = true;
            e.HostSentFrame = state.Frame;
            e.HostSentBoatIndex = state.BoatIndex;
            e.HostSentPos = state.Pos;
            e.HostSentRot = state.Rot;
            e.HostSentHolder = state.HolderNetId;
            if (clearDeferredFar)
            {
                e.DeferredFarSync = false;
                e.FarQuietSeconds = 0f;
            }
        }

        private ItemStateMsg BuildState(ItemEntry e, long tick)
            => BuildStateInto(e, tick, new ItemStateMsg(), allowReuse: false, includePose: true);

        /// <summary>Zero-allocation steady-state builder for immediate synchronous broadcasts: reuses
        /// <see cref="_extraScratch"/> whenever semantic state is unchanged, detaching it only when
        /// <see cref="ItemEntry.LastSemantic"/> takes ownership.</summary>
        private ItemStateMsg BuildStateReusable(ItemEntry e, long tick)
        {
            var scratch = _extraScratch ?? (_extraScratch = new ItemStateMsg());
            return BuildStateInto(e, tick, scratch, allowReuse: true, includePose: true);
        }

        private ItemStateMsg BuildSemanticProbe(ItemEntry e, long tick)
        {
            var scratch = _extraScratch ?? (_extraScratch = new ItemStateMsg());
            return BuildStateInto(e, tick, scratch, allowReuse: true, includePose: false);
        }

        private void PopulateStatePose(ItemEntry e, long tick, ItemStateMsg state)
        {
            if (TryWritePendingDropPose(e,state)) return;
            CoordFrame frame;
            ushort boatIndex;
            Vector3 pos;
            Quaternion rot;
            Vector3 vel;
            var held = e.HeldSample;
            if (held != null && e.HolderNetId != 0 && e.HolderNetId != SessionGateway.LocalNetId())
            {
                frame = held.Frame; boatIndex = held.BoatIndex; pos = held.Pos; rot = held.Rot; vel = held.Vel;
                if (!TrySanitizeDedicatedWirePose(ref frame, ref boatIndex, ref pos, ref rot, ref vel))
                {
                    held = null;
                    BuildPose(e.Item, tick, out frame, out boatIndex, out pos, out rot, out vel);
                }
            }
            else
            {
                held = null;
                if (SessionGateway.IsBubbleLeader() && !e.WasActive && e.HolderNetId == 0 && !LocalHand(e.Item))
                {
                    PeekWirePose(e, e.Item, localHeld: false, out frame, out boatIndex, out pos, out rot);
                    vel = Vector3.zero;
                    e.HaveLast = false;
                }
                else
                {
                    BuildPose(e.Item, tick, out frame, out boatIndex, out pos, out rot, out vel);
                }
            }
            state.PoseTick = held?.Tick ?? long.MinValue;
            state.Frame = frame;
            state.BoatIndex = boatIndex;
            state.Pos = pos;
            state.Rot = rot;
            state.Vel = vel;
        }

        private ItemStateMsg BuildStateInto(ItemEntry e, long tick, ItemStateMsg state, bool allowReuse,
            bool includePose = true, bool authorRevision = true)
        {
            ResolveComponents(e);
            if (includePose)
            {
                PopulateStatePose(e, tick, state);
            }
            else
            {
                state.PoseTick = long.MinValue;
            }
            ReadInventoryAndCargo(e.Item, out int personalSlot, out int cargoPort);
            // Do not leak a half-applied native attempt into ambient/semantic
            // snapshots. The correlated success removes the operation first.
            if (personalSlot < 0 && _pendingCargoRequests.TryGetValue(e.InstanceId, out var pendingCargo) &&
                ReferenceEquals(pendingCargo.Entry, e) && ReferenceEquals(pendingCargo.Item, e.Item))
                cargoPort = pendingCargo.OriginalPort;
            uint holder = e.HolderNetId != 0 ? e.HolderNetId
                : ((LocalHand(e.Item) || personalSlot >= 0) ? SessionGateway.LocalNetId() : 0);
            int inventorySlot = personalSlot >= 0 ? personalSlot : e.InventorySlot;
            state.Requester = e.AckRequester;
            state.RequestId = e.AckRequest;
            state.LightOn = e.Light != null && LightSync.IsOn(e.Light);
            state.Extras = EconomyOverhaulCompat.CaptureCondition(e.Item, e.InstanceId, e.PrefabIndex, e.LastSemantic?.Extras);
            if (state.Details == null) state.Details = new ItemDetails();
            ItemComponents.CaptureInto(
                e.Item, state.Details, e.Food, e.Cook, e.Fuel, e.Mug,
                mugResolved: true, instanceId: e.InstanceId, previousVittles: e.LastSemantic?.Details?.Vittles);
            state.Index = e.Index;
            state.InstanceId = e.InstanceId;
            state.PrefabIndex = e.PrefabIndex;
            state.Tick = tick;
            state.HolderNetId = holder;
            var held = e.HeldSample;
            state.Amount = e.Item is ShipItemOar && holder != 0 && holder != SessionGateway.LocalNetId() &&
                held != null && ValidOarWaterAmount(held.Amount) ? held.Amount : FoldableState.Capture(e.Item);
            state.Health = e.Item.health;
            if (e.Light != null && LightSync.TryGetPendingProjection(e.Light, out bool pendingOn, out float pendingHealth))
            {
                state.LightOn = pendingOn;
                state.Amount = pendingOn ? 1f : 0f;
                state.Health = pendingHealth;
            }
            state.Sold = e.Item.sold;
            state.Nailed = e.Item.nailed;
            state.CrateId = CrateIdOf(e);
            state.CargoPort = inventorySlot >= 0 ? -1 : cargoPort;
            if (inventorySlot >= 0) state.CrateId = 0;
            if (holder == 0 && inventorySlot < 0 && _pendingBootstrapMemberships.TryGet(e.InstanceId, out var stored) &&
                ReferenceEquals(stored.Item, e.Item))
            {
                state.CrateId = stored.CrateId;
                state.CargoPort = stored.CargoPort;
                if (includePose && stored.ShoreAnchor != null)
                {
                    // Preserve the saved world anchor; an unready cart's hidden
                    // replica may still be at the previous hand or deck pose.
                    state.Frame = CoordFrame.World;
                    state.BoatIndex = BoatLocator.NoBoat;
                    state.Pos = stored.ShoreAnchor.LocalPos;
                    state.Rot = stored.ShoreAnchor.LocalRot;
                    state.Vel = Vector3.zero;
                }
            }
            state.InventorySlot = inventorySlot;
            state.Attached = IsProxyAttached(e.Item);
            if (!authorRevision)
            {
                state.Revision = GetTrackedRevision(e.InstanceId);
                return state;
            }
            // A new revision is what makes SendExtraState send the item. Drying, spoiling, a burning
            // log and a burning lamp move every frame, so compared exactly every such item in the
            // world was sent twice a second for the whole session.
            if (!IsBeltProjectionPending(e.InstanceId) && !DeckAuthorityHeld(e) &&
                !ItemSemanticState.Settled(e.LastSemantic, state, LampFull(e)))
            {
                if (++e.Revision == 0) ++e.Revision;
                e.LastSemantic = state;
                if (allowReuse && ReferenceEquals(state, _extraScratch)) _extraScratch = null;
            }
            state.Revision = e.Revision;
            e.InstrumentEpoch.Observe(state.Revision, state.Requester, state.RequestId);
            return state;
        }

        /// <summary>
        /// WorldServer rejects ItemState/SpawnObject carrying any BoatIndex outside the active bubble's
        /// SimulatedBoatIndices (e.g. unpurchased showroom hulls or boats during bubble transitions).
        /// Re-express such boat-frame poses in World real-space so relay and persistence stay intact.
        /// </summary>
        private bool TrySanitizeDedicatedWirePose(ref CoordFrame frame, ref ushort boatIndex,
            ref Vector3 pos, ref Quaternion rot, ref Vector3 vel)
        {
            if (frame != CoordFrame.Boat)
            {
                if (SessionGateway.IsDedicatedActive && boatIndex != BoatLocator.NoBoat)
                    boatIndex = BoatLocator.NoBoat;
                return true;
            }
            if (!SessionGateway.IsDedicatedActive || SessionGateway.IsDedicatedBubbleBoat(boatIndex))
                return true;
            Transform boat = BoatLocator.FindByIndex(boatIndex);
            if (boat == null || !CoordSpace.Ready)
                return false;
            pos = CoordSpace.LocalToReal(boat.TransformPoint(pos));
            rot = boat.rotation * rot;
            vel = boat.TransformDirection(vel);
            frame = CoordFrame.World;
            boatIndex = BoatLocator.NoBoat;
            return true;
        }

        // A frozen fuel item's own boat fields no longer receive native embark callbacks.
        // Its visual and wire anchor must follow the current stove, not its previous hull.
        private Transform ItemSupportBoat(ShipItem item)
        {
            if (ItemComponents.TryGetBoundFuelStove(item, out var stove))
            {
                if (LocalHand(stove)) return LocalPlayerBoat(resolveNow: true);
                if (_byItem.TryGetValue(stove, out var stoveEntry) && stoveEntry.HolderNetId != 0 &&
                    stoveEntry.HeldSample is ItemRequestMsg hand)
                    return hand.Frame == CoordFrame.Boat ? BoatLocator.FindByIndex(hand.BoatIndex) : null;
                if (stove.currentActualBoat != null && stove.transform.IsChildOf(stove.currentActualBoat))
                    return stove.currentActualBoat;
                var parent = stove.transform.parent;
                return parent != null && BoatLocator.IndexOf(parent) != BoatLocator.NoBoat ? parent : ParentBoat(stove.transform);
            }
            return item.currentActualBoat != null ? item.currentActualBoat : ParentBoat(item.transform);
        }

        private void PeekWirePose(ItemEntry e, ShipItem item, bool localHeld,
            out CoordFrame frame, out ushort boatIndex, out Vector3 pos, out Quaternion rot)
        {
            Transform boat = localHeld
                ? LocalPlayerBoat()
                : ItemSupportBoat(item);
            boatIndex = BoatLocator.IndexOf(boat);
            boat = BoatLocator.FindByIndex(boatIndex);
            if (boatIndex != BoatLocator.NoBoat && !SessionGateway.IsDedicatedBubbleBoat(boatIndex))
            {
                boat = null;
                boatIndex = BoatLocator.NoBoat;
            }
            if (boatIndex != BoatLocator.NoBoat)
            {
                frame = CoordFrame.Boat;
                pos = boat.InverseTransformPoint(item.transform.position);
                rot = Quaternion.Inverse(boat.rotation) * item.transform.rotation;
            }
            else
            {
                Transform poseT = ResolveWorldPoseTransform(item, usePlayerFrame: false,
                    held: localHeld || item.held != null || (e != null && e.HolderNetId != 0),
                    syncVisualToProxy: SessionGateway.IsBubbleLeader());
                frame = CoordFrame.World;
                pos = CoordSpace.Ready ? CoordSpace.LocalToReal(poseT.position) : poseT.position;
                rot = poseT.rotation;
            }
        }

        private void BuildPose(ShipItem item, long tick, out CoordFrame frame, out ushort boatIndex, out Vector3 pos, out Quaternion rot, out Vector3 vel, bool usePlayerFrame = false)
        {
            _byItem.TryGetValue(item, out var e);
            Transform boat = usePlayerFrame || LocalHand(item)
                ? LocalPlayerBoat(resolveNow: usePlayerFrame)
                : ItemSupportBoat(item);
            // The frame follows the INDEX, not the transform. A boat whose index is not currently
            // resolvable (BoatLocator withholds them while the boat set is still moving) cannot be used
            // as a frame at all: the receiver addresses the frame by index, so a Boat-frame pose carrying
            // NoBoat is a boat-LOCAL coordinate with nothing to map it through. ConfigureNetFrame's
            // fallback then passed it straight into world space, and a deck-local (2, 1, -5) resolves to
            // the floating origin — i.e. every item on the boat jumps to the local player's feet.
            // Falling back to world frame instead only costs the item its rigid attachment to the deck
            // for the ~0.2 s of the settling window (it drifts by the boat's travel, then snaps back),
            // matching what PlayerSync already does with the local avatar.
            boatIndex = BoatLocator.IndexOf(boat);
            boat = BoatLocator.FindByIndex(boatIndex);
            if (boatIndex != BoatLocator.NoBoat && !SessionGateway.IsDedicatedBubbleBoat(boatIndex))
            {
                boat = null;
                boatIndex = BoatLocator.NoBoat;
            }
            if (boatIndex != BoatLocator.NoBoat)
            {
                frame = CoordFrame.Boat;
                pos = boat.InverseTransformPoint(item.transform.position);
                rot = Quaternion.Inverse(boat.rotation) * item.transform.rotation;
            }
            else
            {
                Transform poseT = ResolveWorldPoseTransform(item, usePlayerFrame: usePlayerFrame,
                    held: LocalHand(item) || item.held != null || (e != null && e.HolderNetId != 0),
                    syncVisualToProxy: SessionGateway.IsBubbleLeader());
                frame = CoordFrame.World;
                pos = CoordSpace.Ready ? CoordSpace.LocalToReal(poseT.position) : poseT.position;
                rot = poseT.rotation;
            }

            // Velocity must be in the SAME frame as the wire pos (boat-local axes for Boat frame, real
            // space for World): receivers extrapolate pos + vel*dt in that frame, and on drop the host
            // feeds it into the item's physics proxy, which simulates inside the boat's STATIC walk copy.
            // Real-space history here used to leak the boat's world speed into items dropped while sailing
            // (the item slid forward across the deck at the ship's speed).
            vel = Vector3.zero;
            if (e != null)
            {
                if (e.HaveLast && e.LastFrame == frame && e.LastBoatIndex == boatIndex)
                {
                    float secs = (tick - e.LastTick) / 1000f;
                    if (secs > 0.0001f) vel = (pos - e.LastPos) / secs;
                }
                e.LastPos = pos;
                e.LastTick = tick;
                e.LastFrame = frame;
                e.LastBoatIndex = boatIndex;
                e.HaveLast = true;
            }
        }

        private static Transform LocalPlayerBoat(bool resolveNow = false)
        {
            try
            {
                var instance = Runtime.CoopBehaviour.Instance;
                var players = instance != null ? instance.Players : null;
                if (players == null) return null;
                return resolveNow ? players.ResolveLocalBoatNow() : players.LocalBoat;
            }
            catch { return null; }
        }

        private void ApplyWirePose(ShipItem item, CoordFrame frame, ushort boatIndex, Vector3 pos, Quaternion rot, Vector3 vel,
            float amount, float health, bool sold, bool nailed, bool held, bool? lightOn = null, bool preserveNailedState = false)
        {
            if (item == null) return;
            bool adjustingNailed = preserveNailedState && !held && item.nailed && nailed;
            // A late pose of a log already put into a stove would take it out of the stove again.
            if (ItemComponents.InStove(item)) { ApplyScalarState(item, amount, health, sold, nailed, lightOn); return; }
            Vector3 worldPos;
            Quaternion worldRot;
            if (frame == CoordFrame.Boat)
            {
                Transform boat = BoatLocator.FindByIndex(boatIndex);
                if (boat == null) return;
                worldPos = boat.TransformPoint(pos);
                worldRot = boat.rotation * rot;
            }
            else
            {
                worldPos = CoordSpace.Ready ? CoordSpace.RealToLocal(pos) : pos;
                worldRot = rot;
            }

            item.transform.position = worldPos;
            item.transform.rotation = worldRot;
            item.transform.localScale = Vector3.one;
            if (frame == CoordFrame.Boat)
                EnsureBoatParentState(item, boatIndex);
            else
                EnsureWorldParentState(item);
            ApplyScalarState(item, amount, health, sold, nailed, lightOn);
            // Repositioning an already nailed item is not a drop or a held puppet.
            // Keep its native static body and preserve its current collisions.
            MoveProxyToItem(item, kinematic: held || adjustingNailed,
                adjustingNailed ? Vector3.zero : vel, preserveCollisionMode: adjustingNailed);
        }

        private void ApplyScalarState(ShipItem item, float amount, float health, bool sold, bool nailed, bool? lightOn = null)
        {
            if (item == null) return;
            bool localOwnedAmount = SessionGateway.IsBubbleMember() && item.held != null &&
                (item is ShipItemFoldable || SailorsKeepsakesCompat.IsLanternPost(item) ||
                 (item is ShipItemCompass localComp && localComp.chronoLatitude != null) ||
                 item is ShipItemTotem);
            if (localOwnedAmount) amount = item.amount; // Do not undo a fresh local fold or height tweak with an old host echo.
            bool amountChanged = !item.amount.Equals(amount);
            bool contentsChanged = amountChanged || !item.health.Equals(health);
            bool soldChanged = item.sold != sold;
            var lamp = item as ShipItemLight;
            if (lamp == null) item.amount = amount;
            if (item is ShipItemOar oarItem)
                RecordRemoteOarAmount(oarItem, item.held == null && IsRemoteInHand(oarItem) ? amount : -1f);
            if (lamp == null) item.health = health;
            item.sold = sold;
            item.nailed = nailed;
            // Snapshots have explicit LightOn; manifests and saves encode it in amount.
            // SetLight normalizes amount for a fuel-empty lamp; do not overwrite it afterwards.
            if (lamp != null) LightSync.ApplyState(lamp, lightOn ?? (amount >= 1f), health);
            // У удочки health = наличие крючка; ваниль обновляет hookVisuals только из своих методов
            // (OnItemClick/DetachHook/OnLoad), поэтому после сетевого health зовём UpdateHook сами —
            // иначе удочка «выглядит без крючка», хотя health уже 1 (и наоборот).
            if (item is ShipItemFishingRod fr) InvokeRodUpdateHook(fr);
            if (soldChanged && sold && HasInstrument(item)) OnInstrumentSold(item);
            if (item is ShipItemFoldable foldable && !localOwnedAmount) FoldableState.Apply(foldable, amount);
            if (item is ShipItemCompass compass && compass.chronoLatitude != null && !localOwnedAmount)
                ItemComponents.ApplyRemoteChronometer(compass, amount);
            if (item is ShipItemTotem totem && !localOwnedAmount)
                ItemComponents.ApplyRemoteTotemCharge(totem, amount);
            if (amountChanged && item is ShipItemCrate crate)
            {
                try { crate.UpdateLookText(); } catch { }
                try { if (crate.itemRigidbodyC != null) crate.itemRigidbodyC.UpdateMass(); } catch { }
                if (amount > 0f)
                {
                    try
                    {
                        var ui = CrateInventoryUI.instance;
                        var inv = crate.GetComponent<CrateInventory>();
                        if (ui != null && ui.showingUI && inv != null && ui.currentCrate == inv)
                            ui.HideInventory(false);
                    }
                    catch { }
                }
                else
                {
                    try
                    {
                        var sealUi = CrateSealUI.instance;
                        if (sealUi != null && sealUi.showingUI && sealUi.currentCrate == crate)
                            sealUi.HideUI(false);
                    }
                    catch { }
                }
            }
            if (amountChanged && !localOwnedAmount) SailorsKeepsakesCompat.OnScalarStateApplied(item);
            if ((contentsChanged || soldChanged) && item is ShipItemBottle)
            {
                // The label and the weight of a bottle follow its contents only in the game's own methods.
                try { item.UpdateLookText(); } catch { }
                try
                {
                    var irb = item.itemRigidbodyC;
                    if (contentsChanged && irb != null && irb.GetBody() != null) irb.UpdateMass();
                }
                catch { }
            }
        }

        private static readonly MethodInfo RodUpdateHookMethod = typeof(ShipItemFishingRod).GetMethod(
            "UpdateHook", BindingFlags.Instance | BindingFlags.NonPublic);

        private static void InvokeRodUpdateHook(ShipItemFishingRod rod)
        {
            try { RodUpdateHookMethod?.Invoke(rod, null); }
            catch (Exception ex) { Plugin.Logger.LogWarning("[ItemSync] Fishing rod UpdateHook: " + ex.Message); }
        }
    }
}
