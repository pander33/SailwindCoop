using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // Anti-echo: set while we apply a remote crate change, so the Insert/Withdraw postfix patches
        // don't re-forward it (R13). Static because the patches are static.
        internal static bool ApplyingCrate;
        // Host: the crates it unsealed for clients, each with the last frame its window stays
        // shut. The game opens the window one frame after the unseal (OpenAfterDelay); for these
        // frames every opening of that crate is dropped, a later click of the host is not.
        private static readonly Dictionary<CrateInventory, int> _remoteUnsealed = new Dictionary<CrateInventory, int>();
        private static int _remoteUnsealedLast;
        private const int RemoteUnsealFrames = 3;
        internal static bool DropsCrateWindow(CrateInventory crate)
        {
            if (_remoteUnsealed.Count == 0 || crate == null) return false;
            return _remoteUnsealed.TryGetValue(crate, out int last) && Time.frameCount <= last;
        }

        // A crate window keeps the items it showed and puts each of them at its button every frame.
        // After another player took one out, the window still held it and dragged the item, now
        // free and solid, back to the window — into the crate, which it then threw about.
        private static void RefreshCrateWindow()
        {
            try
            {
                var ui = CrateInventoryUI.instance;
                if (ui != null && ui.showingUI && ui.currentCrate != null) ui.RefreshButtons();
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[ItemSync] RefreshCrateWindow: " + ex.Message); }
        }

        // Client: crates it unsealed. Vanilla is skipped there, so their windows open here once
        // the host's contents have arrived and the player is not busy in another UI/action.
        private struct PendingUnsealedCrate
        {
            public ShipItemCrate Crate;
            public int Count;
            public float Deadline;
        }
        private readonly List<PendingUnsealedCrate> _unsealedCrates = new List<PendingUnsealedCrate>();
        private const int MaxUnsealedQueue = 8;
        private const float UnsealOpenWait = 5f;
        private const float UnsealOpenReach = 3f;

        private void QueueUnsealedCrate(ShipItemCrate crate, int count)
        {
            for (int i = _unsealedCrates.Count - 1; i >= 0; i--)
                if (_unsealedCrates[i].Crate == crate || _unsealedCrates[i].Crate == null)
                    _unsealedCrates.RemoveAt(i);
            if (_unsealedCrates.Count >= MaxUnsealedQueue)
                _unsealedCrates.RemoveAt(0);
            _unsealedCrates.Add(new PendingUnsealedCrate
            {
                Crate = crate,
                Count = count,
                Deadline = Time.unscaledTime + UnsealOpenWait,
            });
        }

        private void TickUnsealedCrate()
        {
            if (_unsealedCrates.Count == 0) return;
            float now = Time.unscaledTime;
            var cam = Camera.main;
            var ui = CrateInventoryUI.instance;
            var coop = Runtime.CoopBehaviour.Instance;
            bool playerBusy = GameState.inCursorMenu || GameState.inBed != null || HeldItem() != null ||
                (ui != null && ui.showingUI) || coop?.WorldGameplayPaused == true;

            for (int i = 0; i < _unsealedCrates.Count; i++)
            {
                var pending = _unsealedCrates[i];
                var crate = pending.Crate;
                var inventory = crate != null ? crate.GetComponent<CrateInventory>() : null;
                if (inventory == null || cam == null || crate.held != null ||
                    Vector3.Distance(cam.transform.position, crate.transform.position) > UnsealOpenReach ||
                    now > pending.Deadline + 120f)
                {
                    _unsealedCrates.RemoveAt(i--);
                    continue;
                }
                bool late = now > pending.Deadline;
                if (crate.amount > 0f)
                {
                    if (late) _unsealedCrates.RemoveAt(i--);
                    continue;
                }
                if (inventory.containedItems.Count < pending.Count && !late)
                    continue;
                if (playerBusy) continue;
                _unsealedCrates.RemoveAt(i);
                try { inventory.OpenCrate(); }
                catch (Exception ex) { Plugin.Logger.LogWarning("[ItemSync] OpenCrate after unseal: " + ex.Message); }
                return;
            }
        }

        /// <summary>
        /// Mirror a crate membership change onto a local item: withdraw it from its old crate and/or
        /// insert it into the new one. The crate is resolved by its instanceId via the item registry
        /// (the vanilla static <c>ShipItemCrate.crates</c> dict is never populated). Insert/Withdraw is
        /// done under the anti-echo guard so the relay patches don't bounce it back.
        /// </summary>
        private void ApplyCrateMembership(ShipItem item, int crateId) => TryApplyCrateMembership(item, crateId);
        private sealed class PendingCrateRequest
        {
            internal ItemEntry Entry;
            internal ShipItem Item;
            internal ItemRequestMsg Message;
            internal ItemRequestMsg Drop;
            internal uint Actor, Bubble, Epoch, Revision, Holder;
            internal ulong Session;
            internal LiteNetLib.NetPeer Peer;
            internal GoPointer NativeHolder;
            internal int Crate, Carrier, Slot;
            internal float Deadline;
        }
        private readonly Dictionary<int, PendingCrateRequest> _pendingCrateRequests = new Dictionary<int, PendingCrateRequest>();
        private readonly List<int> _crateRequestScratch = new List<int>();
        private readonly List<PendingCrateRequest> _cancelledCrateRequests = new List<PendingCrateRequest>();

        private void CancelCrateRequest(int id)
        {
            if (!_pendingCrateRequests.TryGetValue(id, out var pending)) return;
            _pendingCrateRequests.Remove(id);
            _cancelledCrateRequests.Add(pending);
        }

        private PendingCrateRequest CaptureCrateRequest(ItemEntry entry, ItemRequestMsg msg, uint actor, LiteNetLib.NetPeer peer)
        {
            var coop = SessionGateway.IsDedicatedPlaying ? Runtime.CoopBehaviour.Instance : null;
            return new PendingCrateRequest
            {
                Entry = entry, Item = entry.Item, Message = msg, Actor = actor, Peer = peer,
                Session = coop?.Dedicated?.SessionId ?? 0, Bubble = coop?.Authority?.ActiveBubbleId ?? 0,
                Epoch = coop?.Authority?.ActiveBubbleEpoch ?? 0, Revision = entry.Revision,
                Holder = entry.HolderNetId, NativeHolder = entry.Item.held, Slot = entry.InventorySlot,
                Crate = CrateIdOf(entry.Item), Carrier = CargoPortOf(entry.Item), Deadline = Time.unscaledTime + 2f
            };
        }

        private bool CrateActorCurrent(PendingCrateRequest pending)
        {
            if (!SessionGateway.IsBubbleLeader()) return false;
            var coop = Runtime.CoopBehaviour.Instance;
            return pending.Session != 0 && coop?.Dedicated?.SessionId == pending.Session &&
                pending.Bubble != 0 && coop.Authority?.ActiveBubbleId == pending.Bubble &&
                coop.Authority.ActiveBubbleEpoch == pending.Epoch &&
                coop.Dedicated.Bubbles.HasMember(pending.Actor);
        }

        private bool CrateSubjectCurrent(PendingCrateRequest pending)
            => _byInstanceId.TryGetValue(pending.Message.InstanceId, out var entry) &&
                ReferenceEquals(entry, pending.Entry) && ReferenceEquals(entry.Item, pending.Item) &&
                IsCurrentItemEntry(entry) && !_tombstones.Contains(entry.InstanceId);

        private bool CrateSourceUnchanged(PendingCrateRequest pending)
        {
            var e = pending.Entry;
            return e.Revision == pending.Revision && e.HolderNetId == pending.Holder &&
                e.InventorySlot == pending.Slot && CrateIdOf(e.Item) == pending.Crate &&
                CargoPortOf(e.Item) == pending.Carrier && !LocalHand(e.Item) &&
                ReferenceEquals(e.Item.held, pending.NativeHolder) &&
                !DeckAuthorityHeld(e) && !DeckAuthorityHeld(pending.Message.BoatIndex);
        }

        private void RejectPendingCrate(PendingCrateRequest pending)
        {
            // Corrections don't advance the host's acknowledged action, which
            // may already belong to a newer request from this or another actor.
            if (pending.Message.RequestId == 0) return;
            var state = BuildState(pending.Entry, _clock.ServerTick);
            state.Requester = pending.Actor;
            state.RequestId = pending.Message.RequestId;
            SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        private void SendCancelledCrateResults()
        {
            foreach (var pending in _cancelledCrateRequests)
                if (CrateActorCurrent(pending) && CrateSubjectCurrent(pending))
                    RejectPendingCrate(pending);
            _cancelledCrateRequests.Clear();
        }

        private void ClearPendingCrateRequests()
        {
            _pendingCrateRequests.Clear();
            _cancelledCrateRequests.Clear();
        }

        private void RetryCrateRequests()
        {
            if (_pendingCrateRequests.Count == 0) return;
            float now = Time.unscaledTime;
            _crateRequestScratch.AddRange(_pendingCrateRequests.Keys);
            foreach (int id in _crateRequestScratch)
            {
                if (!_pendingCrateRequests.TryGetValue(id, out var pending)) continue;
                bool subjectCurrent = CrateSubjectCurrent(pending);
                // A boat between two simulators refuses item requests. Wait: the held drop would be lost.
                if (subjectCurrent && pending.Drop != null && CrateDropBlocked(pending)) continue;
                bool actorCurrent = subjectCurrent && CrateActorCurrent(pending);
                var decision = CrateRetryFence.Decide(subjectCurrent, actorCurrent,
                    actorCurrent && CrateSourceUnchanged(pending), now, pending.Deadline);
                if (decision != CrateRetryDecision.Apply)
                {
                    _pendingCrateRequests.Remove(id);
                    if (decision == CrateRetryDecision.Reject) RejectPendingCrate(pending);
                    // The insert belongs to an old bubble epoch, but the player has still let go of the item.
                    if (decision == CrateRetryDecision.Reject ||
                        (subjectCurrent && pending.Entry.HolderNetId == pending.Actor))
                        ReplayCrateDrop(pending, inserted: false);
                    continue;
                }

                var status = TryApplyCrateMembership(pending.Item, pending.Message.CrateId);
                if (status == ItemApplyStatus.Pending) continue;
                _pendingCrateRequests.Remove(id);
                SendCrateResult(pending.Entry, pending.Message, pending.Actor, status);
                ReplayCrateDrop(pending, status == ItemApplyStatus.Applied);
            }
            _crateRequestScratch.Clear();
        }

        private bool CrateDropBlocked(PendingCrateRequest pending)
            => DeckAuthorityHeld(pending.Entry) || DeckAuthorityHeld(pending.Drop.BoatIndex);

        private void ReplayCrateDrop(PendingCrateRequest pending, bool inserted)
        {
            var drop = pending.Drop;
            if (drop == null) return;
            pending.Drop = null;
            // The insert itself marked the item attached on the sender. Outside the crate it must fall.
            if (!inserted && pending.Message.CrateId != 0) drop.Attached = false;
            ApplyAcceptedItemRequest(drop, pending.Peer, pending.Actor, replayOrdered: true);
        }

        private void SendCrateResult(ItemEntry entry, ItemRequestMsg request, uint actor, ItemApplyStatus status)
        {
            if (status == ItemApplyStatus.Applied && request.CrateId == 0)
                ReleaseNativeContainerReplica(entry);
            if (request.RequestId != 0 && (entry.AckRequester != actor ||
                unchecked((int)(request.RequestId - entry.AckRequest)) >= 0))
            {
                entry.AckRequester = actor;
                entry.AckRequest = request.RequestId;
            }
            var state = BuildState(entry, _clock.ServerTick);
            state.Requester = actor;
            state.RequestId = request.RequestId;
            RecordHostSentPose(entry, state, clearDeferredFar: true);
            SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Remember("crate #" + entry.Index + "->" + request.CrateId + " " + status + " actor=" + actor);
        }

        private ItemApplyStatus TryApplyCrateMembership(ShipItem item, int crateId)
        {
            if (item == null) return ItemApplyStatus.Pending;
            var sv = item.GetComponent<SaveablePrefab>();
            var target = CrateInventoryFor(crateId);
            return _crateMembership.Apply(item,
                () => sv != null && sv.currentCrateId == crateId && CrateListsMatch(item, target) && (crateId == 0 ||
                    (target != null && target.containedItems?.Contains(item) == true)),
                () => sv != null && CrateChangeReady(item, sv.currentCrateId, crateId, target),
                () => {
                    ApplyingCrate = true;
                    try
                    {
                        int sourceId = sv.currentCrateId;
                        foreach (var inventory in CrateInventories())
                            if (inventory != null && inventory != target && IsCrateSource(inventory, item, sourceId))
                                inventory.WithdrawItem(item);
                        if (target != null) target.InsertItem(item);
                        else sv.currentCrateId = 0;
                    }
                    finally { ApplyingCrate = false; }
                    RefreshCrateWindow();
                }, error => Plugin.Logger.LogWarning("[ItemSync] ApplyCrateMembership id=" + InstanceIdOf(item) + " crate=" + crateId + ": " + error));
        }
        private CrateInventory CrateInventoryFor(int id)
        {
            return id != 0 && _byInstanceId.TryGetValue(id, out var entry) && entry.Item != null
                ? entry.Item.GetComponent<CrateInventory>() : null;
        }
        // Asked for every incoming item state: resolve the crates once per frame, not once per packet.
        private readonly List<CrateInventory> _crateScan = new List<CrateInventory>();
        private int _crateScanFrame = -1, _crateScanCount = -1;
        private List<CrateInventory> CrateInventories()
        {
            if (_crateScanFrame != Time.frameCount || _crateScanCount != _items.Count)
            {
                _crateScan.Clear(); _crateScanFrame = Time.frameCount; _crateScanCount = _items.Count;
                foreach (var entry in _items)
                {
                    if (entry.Item == null) continue;
                    ResolveComponents(entry);
                    // The game adds the inventory in OnLoad, which can run after the entry was resolved.
                    if (entry.CrateInv == null && entry.Item is ShipItemCrate)
                        entry.CrateInv = entry.Item.GetComponent<CrateInventory>();
                    if (entry.CrateInv != null) _crateScan.Add(entry.CrateInv);
                }
            }
            return _crateScan;
        }
        private bool CrateListsMatch(ShipItem item, CrateInventory target)
        {
            foreach (var inventory in CrateInventories())
                if (inventory != null && inventory != target && inventory.containedItems?.Contains(item) == true) return false;
            return true;
        }
        private static bool IsCrateSource(CrateInventory inventory, ShipItem item, int sourceId)
            => inventory.containedItems?.Contains(item) == true ||
                (sourceId != 0 && inventory.GetComponent<SaveablePrefab>()?.instanceId == sourceId);

        private static bool CrateBodyReady(CrateInventory inventory)
            => inventory != null && inventory.containedItems != null &&
                inventory.GetComponent<ShipItem>()?.itemRigidbodyC?.GetBody() != null;

        private bool CrateChangeReady(ShipItem item, int sourceId, int crateId, CrateInventory target)
        {
            // Both vanilla methods call UpdateMass on the item and the crate after mutating
            // membership. The proxy component exists before Start creates its Rigidbody.
            bool itemReady = item.itemRigidbodyC?.GetBody() != null;
            if (crateId != 0 && (!itemReady || !CrateBodyReady(target))) return false;
            // A missing registered source can still load from a native cache;
            // do not leave a stale membership in that source on late load.
            if (sourceId > 0 && sourceId != crateId && !_tombstones.Contains(sourceId) &&
                (!itemReady || !CrateBodyReady(CrateInventoryFor(sourceId)))) return false;
            foreach (var inventory in CrateInventories())
                if (inventory != null && inventory != target && IsCrateSource(inventory, item, sourceId) &&
                    (!itemReady || !CrateBodyReady(inventory))) return false;
            return true;
        }

        private bool MembershipTargetsReady(ShipItem item, ItemStateMsg state)
        {
            var carriers = CargoCarrier.carriers;
            return item != null && item.itemRigidbodyC != null &&
                CrateChangeReady(item, CrateIdOf(item), state.CrateId, CrateInventoryFor(state.CrateId)) &&
                (state.CargoPort < 0 || (carriers != null && state.CargoPort < carriers.Length && carriers[state.CargoPort] != null &&
                    carriers[state.CargoPort].cargo != null));
        }

        // Anti-echo guard for cargo membership (the Insert/Withdraw patches check it).
        internal static bool ApplyingCargo;

        /// <summary>
        /// Mirror a cargo-storage membership change without replaying the local wallet.
        /// </summary>
        private void ApplyCargoMembership(ShipItem item, int port) => TryApplyCargoMembership(item, port);
        private ItemApplyStatus TryApplyCargoMembership(ShipItem item, int port, bool projectAge = true, bool reportFault = true)
        {
            if (item == null) return ItemApplyStatus.Pending;
            var carriers = CargoCarrier.carriers;
            var target = TargetCargoCarrier(port);
            var result = _cargoMembership.Apply(item, () => CargoMembershipMatches(item, port),
                () => item.itemRigidbodyC?.GetBody() != null && item.GetComponent<Collider>() != null &&
                    (port < 0 || (target != null && target.cargo != null)),
                () => {
                    ApplyingCargo = true;
                    try
                    {
                        int current = CargoPortOf(item);
                        if (carriers != null)
                            foreach (var carrier in carriers)
                                if (carrier != null && carrier != target) carrier.cargo?.Remove(item);
                        if (current >= 0 && current != port || (port < 0 && item.itemRigidbodyC.GetCurrentInventorySlot() != null &&
                            item.itemRigidbodyC.GetCurrentInventorySlot().GetComponent<CargoCarrier>() != null))
                        {
                            item.itemRigidbodyC.ExitInventorySlot();
                            item.WithdrawFromCarrier();
                            RestoreLocalInventoryVisual(item, inInventory: false);
                        }
                        if (target != null)
                        {
                            target.cargo.Remove(item);
                            target.LoadSavedItem(item);
                        }
                    }
                    finally { ApplyingCargo = false; }
                }, error => {
                    if (reportFault) Plugin.Logger.LogWarning("[ItemSync] ApplyCargoMembership id=" + InstanceIdOf(item) + " port=" + port + ": " + error);
                });
            if (projectAge && result == ItemApplyStatus.Applied) ApplyAuthoritativeCargoAge(item);
            return result;
        }
        private static CargoCarrier TargetCargoCarrier(int port)
        {
            var carriers = CargoCarrier.carriers;
            return port >= 0 && carriers != null && port < carriers.Length ? carriers[port] : null;
        }

        private static bool CargoMembershipMatches(ShipItem item, int port)
        {
            if (item == null || item.itemRigidbodyC == null) return false;
            var target = TargetCargoCarrier(port);
            var slot = item.itemRigidbodyC.GetCurrentInventorySlot();
            return ItemComponents.Read<CargoCarrier>(item, "currentCargoCarrier") == target &&
                CargoListsMatch(item, target) && (port < 0
                    ? slot == null || slot.GetComponent<CargoCarrier>() == null
                    : target != null && target.cargo != null && target.cargo.Contains(item) && slot == target.transform);
        }

        private static bool CargoListsMatch(ShipItem item, CargoCarrier target)
        {
            if (CargoCarrier.carriers != null)
                foreach (var carrier in CargoCarrier.carriers)
                    if (carrier != null && carrier != target && carrier.cargo != null && carrier.cargo.Contains(item)) return false;
            return true;
        }

        // Held alt-actions (hammer/oar/eat/drink) — client forward, host replay

        /// <summary>
        /// Client: the player consumed the item (ate food → it will DestroyItem locally). Tell the host
        /// to destroy its authoritative copy. Must be called BEFORE the local destroy so the entry still
        /// resolves; the eater's PlayerNeeds is personal and stays local.
        /// </summary>
        public void NotifyConsume(ShipItem item)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsClientSession) return;
            if (item == null) return;
            // Check pending authored items first: a freshly swapped/withdrawn item has no host id yet
            // (and its temporary local id could collide with an unrelated host item). Marking it here
            // makes OnSpawnObject tombstone and consume the host copy as soon as its receipt lands.
            int prefabIndex = PrefabIndexOf(item);
            if (prefabIndex > 0 && _pendingClientItems.MarkSoldBeforeBind(item, prefabIndex))
            {
                Remember("out consume(pending) prefab=" + prefabIndex + " '" + item.name + "'");
                return;
            }
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(item, out var e)) return;
            if (SessionGateway.IsDedicatedPlaying && !IsHandConsumable(item) && !TentandPlankCompat.UsesUp(e.PrefabIndex))
            {
                // Not an item the leader accepts as used in place. The server checks the plain
                // removal against the item's owner and does not answer a refusal.
                if (SessionGateway.IsBubbleMember() && !_hostIds.Contains(e.InstanceId)) return;
                SessionGateway.Send(new ItemRequestMsg { Action = ItemAction.Consume, InstanceId = e.InstanceId, PrefabIndex = e.PrefabIndex },
                    LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("out use up #" + e.Index + " '" + item.name + "'");
                return;
            }
            SendRequest(e, ItemAction.Consume, reliable: true);
            RememberUse(item, e.PendingInteraction);
            Remember("out consume #" + e.Index + " '" + item.name + "'");
        }

        private static bool IsHandConsumable(ShipItem item) => item is ShipItemFood || item is ShipItemFishingHook;

        // Physical use does not depend on who owns the item: food and hooks are used from the hand,
        // Tent and Plank material where it lies. Another player's hand is refused before this check.
        private static bool MayUseUp(ItemEntry entry, uint actor) =>
            IsHandConsumable(entry.Item) ? entry.HolderNetId == actor : TentandPlankCompat.UsesUp(entry.PrefabIndex);

        /// <summary>
        /// A hammer (un)nailed a TARGET item locally (chosen by the local player's own pointer). The
        /// hammer's own held-action replay can't aim at the right target, so we sync only the result —
        /// target.nailed. Client forwards it to the host; the host (which already applied it via vanilla)
        /// just broadcasts so other peers learn it (a resting nailed item isn't otherwise streamed).
        /// </summary>
        public void OnLocalNail(ShipItem target)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsConnectedSession || target == null) return;
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(target, out var e)) return;
            bool isMember = SessionGateway.IsBubbleMember();
            if (isMember && !_hostIds.Contains(e.InstanceId)) return;
            long tick = _clock.ServerTick;
            if (isMember)
            {
                var msg = BuildRequest(e, ItemAction.Nail, tick);
                msg.Nailed = target.nailed;
                SessionGateway.Send(msg, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("out nail #" + e.Index + "=" + target.nailed + " '" + target.name + "'");
            }
            else
            {
                if (target.nailed) e.WasActive = false;
                var state = BuildState(e, tick);
                RecordHostSentPose(e, state, clearDeferredFar: true);
                if (!target.nailed)
                {
                    WakeSupportedItems(target, includeSelf: true);
                    if (!InCrate(target) && !ItemComponents.InStove(target) && !IsHanging(target))
                    {
                        e.WasActive = true;
                        e.ActiveQuietSeconds = 0f;
                        e.HostMoving = true;
                        e.HostMovingUntil = Mathf.Max(e.HostMovingUntil, Time.time + 0.35f);
                        InvalidateLooseCache();
                    }
                }
                SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("nail(host) #" + e.Index + "=" + target.nailed);
            }
        }

        /// <summary>
        /// Крючок удочки появился/пропал ЛОКАЛЬНО: attach через ванильный OnItemClick (health 0→1,
        /// крючок-предмет уничтожен) или DetachHook (рыба сорвалась / шанс при CollectFish). Симуляция
        /// рыбалки бежит только на машине держащего, поэтому форвардим результат — health удочки (как
        /// nail): клиент шлёт RodHook (+Consume за потраченный крючок), хост применяет и рассылает
        /// ItemState; хост-рыбак просто рассылает своё уже изменённое состояние.
        /// </summary>
        public void OnLocalRodHook(ShipItemFishingRod rod, bool attached, ShipItem consumedHook)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsConnectedSession || rod == null) return;
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(rod, out var e)) return;
            bool isMember = SessionGateway.IsBubbleMember();
            if (isMember && !_hostIds.Contains(e.InstanceId)) return;
            long tick = _clock.ServerTick;
            if (isMember)
            {
                // Ваниль уже уничтожила локальную копию крючка; пусть хост убьёт общую (как еда/продажа).
                if (consumedHook != null)
                {
                    int hookId = InstanceIdOf(consumedHook);
                    int hookPrefab = PrefabIndexOf(consumedHook);
                    if (hookId > 0 && hookPrefab > 0 && _hostIds.Contains(hookId))
                    {
                        bool sharedWorld = SessionGateway.IsDedicatedPlaying;
                        uint useRequest = sharedWorld ? ++_nextRequest : 0u;
                        if (sharedWorld && useRequest == 0) useRequest = ++_nextRequest;
                        var use = new ItemRequestMsg
                        {
                            Action = ItemAction.Consume, InstanceId = hookId, PrefabIndex = hookPrefab,
                            IsInteraction = sharedWorld, RequestId = useRequest,
                        };
                        RememberUse(consumedHook, use);
                        SessionGateway.Send(use, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    }
                }
                SessionGateway.Send(BuildRequest(e, ItemAction.RodHook, tick), LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("out rod-hook #" + e.Index + "=" + (attached ? 1 : 0));
            }
            else
            {
                var state = BuildState(e, tick);
                RecordHostSentPose(e, state, clearDeferredFar: true);
                SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("rod-hook(host) #" + e.Index + "=" + (attached ? 1 : 0));
            }
        }

        /// <summary>
        /// A crate's contents changed locally (the player inserted/withdrew an item via the crate UI).
        /// The new membership is already on the item (currentCrateId, set by vanilla Insert/Withdraw).
        /// Client forwards it; the host (authoritative) broadcasts the item's state so peers mirror it.
        /// </summary>
        public void OnLocalCrate(ShipItem item)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (ApplyingCrate || !IsConnectedSession || item == null) return;
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(item, out var e)) return;
            if (CrateIdOf(item) == 0) ReleaseNativeContainerReplica(e);
            bool isMember = SessionGateway.IsBubbleMember();
            if (isMember && !_hostIds.Contains(e.InstanceId)) return;
            long tick = _clock.ServerTick;
            if (isMember)
            {
                SessionGateway.Send(BuildRequest(e, ItemAction.Crate, tick), LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("out crate #" + e.Index + "->" + CrateIdOf(item));
            }
            else
            {
                if (CrateIdOf(item) > 0) WakeSupportedItems(item);
                CancelCrateRequest(e.InstanceId);
                var state = BuildState(e, tick);
                RecordHostSentPose(e, state, clearDeferredFar: true);
                SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("crate(host) #" + e.Index + "->" + CrateIdOf(item));
            }
        }

        private bool TryGetCanonicalUnsealIdentity(ShipItemCrate crate, out int id, out int prefab)
        {
            id = prefab = 0;
            if (!_byItem.TryGetValue(crate, out var entry) || !IsCurrentItemEntry(entry)) return false;
            if (!DedicatedItemPolicy.CanRequestUnseal(_baselineReady, _hostIds.Contains(entry.InstanceId),
                crate, entry.Item, entry.InstanceId, entry.PrefabIndex)) return false;
            id = entry.InstanceId;
            prefab = entry.PrefabIndex;
            return true;
        }

        /// <summary>Client: forward an unseal so the host authors the crate's contents (host-only creation).</summary>
        public bool ForwardUnseal(ShipItemCrate crate)
        {
            if (InteractionContext.Suppressed || crate == null) return false;
            if (!SessionGateway.IsBubbleMember())
            {
                if (HasWorldServerItemContext && (!SessionGateway.IsGameplayConnected() || !SessionGateway.IsBubbleLeader()))
                {
                    Remember("hold unseal crate (awaiting world sync)");
                    return true;
                }
                return false;
            }
            if (!IsClientSession)
            {
                Remember("hold unseal crate (awaiting world sync)");
                return true;
            }
            if (!TryGetCanonicalUnsealIdentity(crate, out int id, out int prefab))
            {
                // The host does not know this crate under its id yet (a crate this client just
                // bought waits for its host id). A vanilla unseal here would author the contents
                // with ids of this client only, and every later crate action would name items and a
                // crate the host has never seen. Skip the unseal; it works once the id has arrived.
                if (Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsNativeConsumption == true)
                    Runtime.DedicatedClientSession.NotifyConsumption("Waiting for this crate to sync. Try again shortly.");
                Remember("hold unseal crate (awaiting exact shared identity)");
                return true;
            }
            SessionGateway.Send(new ItemRequestMsg
            {
                Action = ItemAction.Unseal,
                InstanceId = id,
                PrefabIndex = prefab,
            }, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Remember("out unseal crate id=" + id);
            QueueUnsealedCrate(crate, (int)crate.amount);
            try { UISoundPlayer.instance.PlayUISound(UISounds.crateSealBreak, 1f, 1f); } catch { }
            return true;
        }

        // Cargo storage — local money, shared membership. The player loads/unloads a port carrier with
        // their OWN wallet (vanilla runs locally); only the physical membership is synced, exactly like a
        // crate: the item's CargoPort rides every state message and ApplyCargoMembership mirrors it
        // (visual-only, no wallet). This method just triggers a state send when membership changes locally.

        /// <summary>A cargo membership change happened locally (load/unload). Client forwards the request;
        /// the host mirrors it and broadcasts authoritative state.</summary>
        public void OnLocalCargo(ShipItem item)
            => OnLocalCargo(item, null);

        private void OnLocalCargo(ShipItem item, ItemEntry e)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (ApplyingCargo || !IsConnectedSession || item == null) return;
            if (e == null)
            {
                RefreshItems(force: false);
                if (!_byItem.TryGetValue(item, out e)) return;
            }
            int port = CargoPortOf(item);
            if (port < 0) ReleaseNativeContainerReplica(e);
            bool isMember = SessionGateway.IsBubbleMember();
            if (isMember && !_hostIds.Contains(e.InstanceId)) return;
            _pendingBootstrapMemberships.Remove(e.InstanceId);
            _pendingCargoRequests.Remove(e.InstanceId);
            InvalidateAuthoritativeCargoAgeOnLocalMove(e);
            if (port >= 0)
            {
                _localHeld.Remove(item);
                e.DropWithoutProxyVelocity = false;
                RestoreHiddenVisualsOnly(item, restoreScale: false);
            }
            if (isMember && port < 0)
            {
                PrepareLocalWithdrawPickup(item);
                SyncHeldBoatMembership(item);
                if (item.held != null) SetPuppet(item, true);
                e.DropWithoutProxyVelocity = true;
            }
            else if (SessionGateway.IsBubbleLeader() && port < 0)
            {
                // У хоста ваниль отработала сама, но big-предмет она держит на смещении, захваченном
                // от «парковки+10 м» — пере-захватываем к руке (та же болячка, что у клиента).
                ResetPointerBigItemCapture(item);
            }
            long tick = _clock.ServerTick;
            if (isMember)
                SessionGateway.Send(BuildRequest(e, ItemAction.Cargo, tick), LiteNetLib.DeliveryMethod.ReliableOrdered);
            else
            {
                if (port >= 0) WakeSupportedItems(item);
                // Leader's own cart action must never inherit a stale member's AckRequester.
                e.AckRequester = 0;
                e.AckRequest = 0;
                var state = BuildState(e, tick);
                RecordHostSentPose(e, state, clearDeferredFar: true);
                SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
            Remember("out cargo #" + e.Index + " port=" + port);
        }

        /// <summary>
        /// A personal belt membership changed locally (item entered or left a slot 0..4). Belt items are
        /// PLAYER-LOCAL, so this drives the two transitions between the shared world and the local belt:
        /// <list type="bullet">
        /// <item>world/hand → belt (slot &gt;= 0): claim the item — the host drops its shared copy and we keep
        /// ours locally (<see cref="ClaimItemToBelt"/>).</item>
        /// <item>belt → hand (slot &lt; 0): re-author the item on the host so it becomes shared again
        /// (<see cref="NotifyClientAuthored"/> + deferred Pickup once the host id lands).</item>
        /// </list>
        /// On the host the same transitions are handled implicitly by the <see cref="RefreshItems"/> diff
        /// (excluded belt item → despawn; reappearing item → spawn), so the host just forces a refresh.
        /// </summary>
        public void OnLocalInventory(ShipItem item)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsConnectedSession || item == null) return;
            int slot = PersonalInventorySlotOf(item);
            if (slot >= 0)
            {
                _pendingPickupReassert.Remove(item);
                OnLocalInstrumentEnteredBelt(item);
            }
            else
            {
                OnLocalInstrumentLeftBelt(item);
            }

            int id = InstanceIdOf(item);
            // SaveablePrefab.PutInInventory can complete after catch-up. Do not
            // echo its native callback as a new claim for the same server slot.
            // A real pickup already cancels the projection in NotifyPickup.
            if (slot >= 0 && _pendingBeltProjections.TryGetValue(id, out var pendingBelt) &&
                pendingBelt.SlotKey == slot && pendingBelt.PrefabIndex == PrefabIndexOf(item) &&
                IsBeltProjectionPending(id)) return;
            _pendingBeltProjections.Remove(id);
            if (IsServerBeltIdentity(id) ||
                (SessionGateway.IsDedicatedPlaying && slot >= 0 && id > 0 && item.sold))
            {
                if (slot >= 0) ClaimItemToBelt(item, slot);
                else SyncServerBeltTransition(item, -1);
                return;
            }

            if (SessionGateway.IsBubbleLeader())
            {
                // Host belt items are player-local too; the RefreshItems diff broadcasts despawn (in) / spawn (out).
                // Into the belt nothing more is sent: the item has left the shared set, and a state for an
                // id the clients just despawned would only wait in their pending states.
                RefreshItems(force: true);
                if (slot < 0) _hostHeldFromBelt.Add(item);
                Remember("local host belt slot=" + slot);
                return;
            }

            // Client
            if (slot >= 0)
            {
                ClaimItemToBelt(item, slot);
                return;
            }

            // belt → hand: the item is player-local (host doesn't know it). Re-author it on the host so it
            // rejoins the shared world; mark it for a Pickup once the host id is remapped onto our copy.
            RefreshItems(force: true);
            PrepareLocalWithdrawPickup(item);
            _pendingHeldItem = item;
            _pendingBeltWithdrawals.Add(item);
            _droppedBeforeBind.Remove(item);
            NotifyClientAuthored(item);
            Remember("out belt->hand author '" + item.name + "'");
        }

        /// <summary>Client (or host) put a shared item into a personal belt slot: it becomes player-local.
        /// The client asks the host to drop its authoritative copy and ignores the resulting despawn echo for
        /// this id (so the local belt item survives). Idempotent per id.</summary>
        private void ClaimItemToBelt(ShipItem item, int slot)
        {
            OnLocalInstrumentEnteredBelt(item);
            if (item is ShipItemTotem totem)
            {
                totem.amount = 0f;
                ItemComponents.ApplyRemoteTotemCharge(totem, 0f);
                ItemComponents.ResetTotemCasting(totem);
            }
            if (_pendingHeldItem == item) _pendingHeldItem = null;
            _pendingPickupReassert.Remove(item);
            _pendingBeltWithdrawals.Remove(item);
            _droppedBeforeBind.Remove(item);
            if (SyncServerBeltTransition(item, slot))
                return;
            RefreshItems(force: true);

            if (SessionGateway.IsBubbleLeader())
            {
                // Host's own belt: the RefreshItems diff already despawned it for clients. Nothing to send.
                _localHeld.Remove(item);
                RestoreLocalInventoryVisual(item, inInventory: true);
                Remember("local host claim->belt slot=" + slot);
                return;
            }

            int id = InstanceIdOf(item);
            int prefab = PrefabIndexOf(item);
            if (id > 0 && prefab > 0 && _hostIds.Contains(id) && !_localClaimed.Contains(id))
            {
                _hostIds.Remove(id);
                _lastKnownSharedIds.Remove(id);
                _localClaimed.Add(id);
                SessionGateway.Send(new ItemRequestMsg { Action = ItemAction.Consume, InstanceId = id, PrefabIndex = prefab },
                               LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("out claim->belt id=" + id + " slot=" + slot);
            }
            _localHeld.Remove(item);
            RestoreLocalInventoryVisual(item, inInventory: true);
        }

        // A server-tracked belt item is a placement change, not destruction and re-authorship.
        // Classic P2P and locally-only belts retain their save-profile flow.
        private bool SyncServerBeltTransition(ShipItem item, int slot)
        {
            if (slot >= 0) _pendingPickupReassert.Remove(item);
            int id = InstanceIdOf(item);
            bool adoptDedicatedBelt = SessionGateway.IsDedicatedPlaying && slot >= 0 && id > 0 && item.sold;
            if (!SessionGateway.IsDedicatedPlaying || (!IsServerBeltIdentity(id) && !adoptDedicatedBelt))
                return false;
            if (slot < -1 || slot >= 5)
                return true;
            if (_pendingClientItems.Contains(item))
                return true;
            bool wasTracked = _byItem.ContainsKey(item);
            if (SessionGateway.IsBubbleMember() && !wasTracked && !_hostIds.Contains(id))
            {
                if (slot >= 0)
                    NotifyClientAuthored(item);
                return true;
            }
            if (slot >= 0)
            {
                var slots = GPButtonInventorySlot.inventorySlots;
                if (slots == null || slot >= slots.Length || slots[slot] == null || slots[slot].currentItem != item)
                    return true;
                _serverBeltIds.Add(id);
            }

            RefreshItems(force: true);
            if (!_byItem.TryGetValue(item, out var e) || e.InstanceId != id)
                return true;
            if (slot < 0 && e.InventorySlot < 0 && !_serverBeltIds.Contains(id))
                return true;
            uint actor = SessionGateway.LocalNetId();
            if (actor == 0 || (e.HolderNetId != 0 && e.HolderNetId != actor))
                return true;

            if (slot >= 0 && e.InventorySlot == slot && e.HolderNetId == actor)
                return true; // InsertItem and the vanilla drop callback describe the same transition.
            e.InventorySlot = slot;
            SetHolder(e, actor);
            if (slot >= 0) _localHeld.Remove(item);
            else _localHeld[item] = actor;
            RestoreLocalInventoryVisual(item, inInventory: slot >= 0);
            if (SessionGateway.IsBubbleLeader())
            {
                if (slot >= 0) WakeSupportedItems(item);
                e.Revision = Math.Max(e.Revision, GetTrackedRevision(id));
                if (slot >= 0 && !wasTracked)
                    BroadcastSpawn(e, snapshot: true);
                var state = BuildState(e, _clock.ServerTick);
                RecordHostSentPose(e, state, clearDeferredFar: true);
                SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                if (slot < 0)
                    BroadcastSpawn(e, snapshot: true);
            }
            else
            {
                RecordHostSharedId(id);
                SendRequest(e, ItemAction.Inventory, reliable: true);
            }
            if (slot < 0) _serverBeltIds.Remove(id);
            return true;
        }

        /// <summary>Client: a held item received a discrete OnAltActivate(GoPointer).</summary>
        public void NotifyAltActivate(ShipItem item)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsClientSession) return;
            if (item == null || item.held == null) return;
            // A crate's OnAltActivate only opens a LOCAL window (CrateSealUI / CrateInventory.OpenCrate) —
            // each player browses their own. Forwarding it would replay OnAltActivate on the host and pop
            // the window open on the HOST's screen instead of the client's. The crate's real state changes
            // (unseal, insert/withdraw) are mediated by their own relays (PreUnseal, OnLocalCrate), so the
            // UI-opening alt must stay local.
            if (item is ShipItemCrate || item is ShipItemFoldable || item is ShipItemChipLog || item is ShipItemFishingRod || item is ShipItemScroll) return;
            // Managed use is a separate, receipted transaction, not a second click on the host.
            if (IsConsumableItem(item, PrefabIndexOf(item))) return;
            ForwardHeldAction(item, ItemAction.AltActivate, reliable: true);
        }

        public void NotifyBroomActivated(ShipItemBroom broom)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsConnectedSession || broom == null) return;
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(broom, out var e)) return;

            if (SessionGateway.IsBubbleMember())
            {
                if (broom.held == null) return;
                _localHeld[broom] = SessionGateway.LocalNetId();
                SendRequest(e, ItemAction.AltActivate, reliable: true);
                Remember("out broom #" + e.Index + " '" + broom.name + "'");
                return;
            }

            if (SessionGateway.IsBubbleLeader())
            {
                BuildPose(e.Item, _clock.ServerTick, out CoordFrame frame, out ushort boatIndex,
                          out Vector3 pos, out Quaternion rot, out Vector3 vel);
                var msg = new ItemRequestMsg
                {
                    Action = ItemAction.AltActivate,
                    IsInteraction = false,
                    Index = e.Index,
                    InstanceId = e.InstanceId,
                    PrefabIndex = e.PrefabIndex,
                    Tick = _clock.ServerTick,
                    Frame = frame,
                    BoatIndex = boatIndex,
                    Pos = pos,
                    Rot = rot,
                    Vel = vel,
                    Amount = FoldableState.Capture(e.Item),
                    Health = e.Item.health,
                    Sold = e.Item.sold,
                    Nailed = e.Item.nailed,
                };
                SessionGateway.Send(msg, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("broom(host) #" + e.Index + " '" + broom.name + "'");
            }
        }

        public void NotifyLampHook(ShipItemLampHook hook, PickupableItem heldItem)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsClientSession) return;
            var item = heldItem as ShipItem;
            if (hook == null || item == null || item.GetComponent<HangableItem>() == null) return;
            // HooksHangMore can handle the exact same ShipItemLampHook via
            // Harmony, using an explicit holder bond instead of a native joint.
            if (HooksHangMoreCompat.IsAttached(item)) return;
            if (IsVanillaLampSocket(hook) && !HasVerifiedNativeLampHook(item, hook))
            {
                ClearUnbackedNativeLampClaim(item);
                ClearStaleHangFlags(item);
                return;
            }
            RefreshItems(force: true);
            if (!_byItem.TryGetValue(item, out var e)) return;
            int hookId = InstanceIdOf(hook);
            int hookPrefab = PrefabIndexOf(hook);
            if (hookId <= 0 || hookPrefab <= 0) return;
            if (!_hostIds.Contains(e.InstanceId) || !_hostIds.Contains(hookId)) return;

            bool exactLegacyHook = IsVanillaLampSocket(hook);
            CoordFrame supportFrame = CoordFrame.World;
            ushort supportBoat = BoatLocator.NoBoat;
            if (exactLegacyHook && !LegacyHookFrame(hook, out supportFrame, out supportBoat))
            {
                // The hook moved outside this authority while we had the item in hand.
                // Cancel only our verified joint; vanilla can perform the subsequent drop.
                if (LegacyLampBond(item, hook)) DisconnectHangable(item);
                return;
            }
            _suppressNextDrop.Add(item);
            _localHeld.Remove(item);
            SnapHangableToHook(item, hook);
            MoveProxyToItem(item, kinematic: true, Vector3.zero);
            SetProxyAttached(item, true);
            var msg = BuildRequest(e, ItemAction.LampHook, _clock.ServerTick);
            if (exactLegacyHook)
            {
                msg.Frame = supportFrame;
                msg.BoatIndex = supportBoat;
                EncodeLegacyHookPose(item, supportFrame, supportBoat, out msg.Pos, out msg.Rot);
            }
            msg.CrateId = hookId;
            msg.CargoIndex = hookPrefab;
            msg.Attached = true;
            msg.Vel = Vector3.zero;
            SessionGateway.Send(msg, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Remember("out lamp-hook #" + e.Index + " hook=" + hookId);
        }

        /// <summary>Client: vanilla changed scalars on the held item locally; make the host copy authoritative.</summary>
        public void NotifyHeldItemStateChanged(ShipItem item, string reason)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsClientSession) return;
            if (item == null || item.held == null) return;
            NotifyItemStateChanged(item, reason);
        }

        internal void MarkHostMoving(ShipItem item)
        {
            if (item != null && _byItem.TryGetValue(item, out var entry))
            {
                entry.HostMoving = true;
                entry.HostMovingUntil = Time.time + 0.25f;
                InvalidateLooseCache();
            }
        }

        /// <summary>Client: vanilla changed item scalar state locally; make the host copy authoritative.</summary>
        public void NotifyItemStateChanged(ShipItem item, string reason)
        {
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (!IsConnectedSession) return;
            if (item == null) return;
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(item, out var e)) return;
            bool isMember = SessionGateway.IsBubbleMember();
            if (SessionGateway.IsBubbleLeader())
            {
                var state = BuildState(e, _clock.ServerTick);
                RecordHostSentPose(e, state, clearDeferredFar: true);
                SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("state(host) #" + e.Index + " '" + item.name + "' " + reason);
                return;
            }
            if (!isMember) return;
            if (item.held != null)
            {
                _localHeld[item] = SessionGateway.LocalNetId();
                SetPuppet(item, true);
            }
            SendRequest(e, ItemAction.State, reliable: true);
            Remember("out state #" + e.Index + " '" + item.name + "' " + reason +
                     " amount=" + item.amount.ToString("0.##") + " health=" + item.health.ToString("0.##"));
        }

        private void ForwardHeldAction(ShipItem item, ItemAction action, bool reliable)
        {
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(item, out var e)) return;
            _localHeld[item] = SessionGateway.LocalNetId();
            SendRequest(e, action, reliable);
            if (action != ItemAction.AltHeld) Remember("out " + action + " #" + e.Index + " '" + item.name + "'");
        }

        private void ReplayHeldAction(ItemEntry e, ItemAction action, uint actor)
        {
            if (e == null || e.Item == null) return;
            if (IsConsumableItem(e.Item, e.PrefabIndex)) return;
            // Treat the actor as the holder so subsequent state carries the right owner.
            SetHolder(e, actor);
            _localHeld[e.Item] = actor;

            string method = action == ItemAction.AltActivate ? "OnAltActivate" : "OnAltHeld";
            var prevHeld = e.Item.held;
            try
            {
                e.Item.held = HostPointer();
                if (ShouldReplayNoArgHeldAction(e.Item, action))
                {
                    var noArg = e.Item.GetType().GetMethod(method,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (noArg != null) noArg.Invoke(e.Item, null);
                }
                var mi = e.Item.GetType().GetMethod(method,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(GoPointer) }, null);
                if (mi != null) mi.Invoke(e.Item, new object[] { HostPointer() });
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] Replay error " + method + " on '" +
                                         e.Item.GetType().Name + "': " + ex.Message);
            }
            finally
            {
                try { e.Item.held = prevHeld; } catch { }
            }
        }

        private static void DisconnectHangable(ShipItem item)
        {
            try
            {
                var hangable = item != null ? item.GetComponent<HangableItem>() : null;
                if (hangable != null && hangable.IsHanging() && !ClearUnbackedNativeLampClaim(item))
                    hangable.DisconnectJoint();
                SetProxyAttached(item, false);
                ClearStaleHangFlags(item);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] DisconnectHangable: " + ex.Message);
            }
        }

        /// <summary>HangableItem.ConnectJoint sets the proxy's attached, disableCol and inStove; only its
        /// own DisconnectJoint clears them, and that does nothing on a copy that never had the joint (the
        /// item was hung on another machine). inStove skips the proxy's physics and disableCol keeps its
        /// collider off, so such an item, taken off the hook and dropped, froze in the air. Clear the
        /// three for a hangable that does not hang, is not in a crate and is not fuel in a stove.</summary>
        private static void ClearStaleHangFlags(ShipItem item)
        {
            try
            {
                var hangable = item != null ? item.GetComponent<HangableItem>() : null;
                if (hangable == null || hangable.IsHanging() || CrateIdOf(item) != 0 || ItemComponents.InStove(item)) return;
                var irb = item.GetItemRigidbody();
                if (irb == null || item.GetCurrentInventorySlot() >= 0) return;
                irb.attached = false;
                irb.disableCol = false;
                irb.inStove = false;
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[ItemSync] ClearStaleHangFlags: " + ex.Message); }
        }

        private static bool ShouldReplayNoArgHeldAction(ShipItem item, ItemAction action)
        {
            if (item == null) return false;
            // Hammer target selection depends on the local player's GoPointer aim. The actual target result
            // is synced through ItemAction.Nail, so replaying no-arg hammer logic on the host would aim at
            // the wrong thing.
            if (item is ShipItemHammer || item is ShipItemChipLog || item is ShipItemFishingRod) return false;
            if (item is ShipItemBroom) return false;
            if (item is ShipItemFoldable || item is ShipItemScroll) return false;
            if (action == ItemAction.AltActivate && !item.sold) return false;
            // Food/elixir/bottle personal effects are handled by their own state/consume paths; do not apply
            // PlayerNeeds to the host while replaying a client's held action.
            if (item is ShipItemFood) return false;
            return true;
        }

        private readonly Dictionary<int, float> _remoteBroomSweepUntil = new Dictionary<int, float>();

        internal void ClearRemoteBroomState(ShipItem item)
        {
            if (ReferenceEquals(item, null)) return;
            _remoteBroomSweepUntil.Remove(item.GetInstanceID());
        }

        internal void ClearRemoteBroomStates()
        {
            _remoteBroomSweepUntil.Clear();
        }

        internal static bool IsRemoteBroomVisual(Cleaner cleaner)
            => Instance != null && cleaner != null && Instance.IsRemoteBroomVisual(cleaner, out _);

        internal bool IsRemoteBroomVisual(Cleaner cleaner, out bool sweepPulse)
        {
            sweepPulse = false;
            if (ReferenceEquals(cleaner, null) || !IsConnectedSession) return false;
            var broom = cleaner.GetComponentInParent<ShipItemBroom>();
            if (ReferenceEquals(broom, null)) return false;
            return IsRemoteBroomVisualItem(broom, out sweepPulse);
        }

        internal bool IsRemoteBroomVisualItem(ShipItem item, out bool sweepPulse)
        {
            sweepPulse = false;
            if (item == null || !IsConnectedSession || LocalHand(item)) return false;
            if (!IsRemoteInHand(item)) return false;
            int id = item.GetInstanceID();
            if (_remoteBroomSweepUntil.TryGetValue(id, out float until))
            {
                if (Time.unscaledTime <= until)
                    sweepPulse = true;
                else
                    _remoteBroomSweepUntil.Remove(id);
            }
            return true;
        }

        internal void PulseBroomFromSweep(uint actorNetId)
        {
            if (actorNetId == 0u || !IsConnectedSession) return;
            if (HeldItemOf(actorNetId) is ShipItemBroom broom && IsRemoteInHand(broom) && !LocalHand(broom))
                PulseBroom(broom);
        }

        private void PulseBroom(ShipItem item)
        {
            try
            {
                var cleaner = item != null ? item.GetComponentInChildren<Cleaner>(true) : null;
                if (cleaner != null)
                {
                    bool remote = IsRemoteHeld(item) || !SessionGateway.IsBubbleLeader();
                    if (remote)
                    {
                        if (!LocalHand(item)) item.held = null;
                        _remoteBroomSweepUntil[item.GetInstanceID()] = Time.unscaledTime + 0.70f;
                    }
                    else if (item.held == null)
                    {
                        item.held = HostPointer();
                    }
                    cleaner.activated = true;
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] PulseBroom: " + ex.Message);
            }
        }

        private static bool WireToWorld(CoordFrame frame, ushort boatIndex, Vector3 pos, Quaternion rot,
                                        out Vector3 worldPos, out Quaternion worldRot)
        {
            if (frame == CoordFrame.Boat)
            {
                Transform boat = BoatLocator.FindByIndex(boatIndex);
                if (boat == null)
                {
                    worldPos = Vector3.zero;
                    worldRot = Quaternion.identity;
                    return false;
                }

                worldPos = boat.TransformPoint(pos);
                worldRot = boat.rotation * rot;
                return true;
            }

            worldPos = CoordSpace.Ready ? CoordSpace.RealToLocal(pos) : pos;
            worldRot = rot;
            return true;
        }

        private GoPointer HostPointer()
        {
            if (_gp == null) _gp = UnityEngine.Object.FindObjectOfType<GoPointer>();
            return _gp;
        }

        private static Vector3 RealItemVelocity(ShipItem item)
        {
            try
            {
                var proxy = item != null ? item.GetItemRigidbody() : null;
                var body = proxy != null ? proxy.GetBody() : null;
                return body != null ? body.velocity : Vector3.zero;
            }
            catch { return Vector3.zero; }
        }

        // Key by object identity, including destroyed Unity objects awaiting their author response.
        private sealed class TradeIntent { internal bool Purchase, Sale; }
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShipItem, TradeIntent> _tradeIntent =
            new System.Runtime.CompilerServices.ConditionalWeakTable<ShipItem, TradeIntent>();

        internal void MarkWalletTrade(ShipItem item, bool sale)
        {
            if (ReferenceEquals(item, null)) return;
            var intent = _tradeIntent.GetValue(item, _ => new TradeIntent());
            if (sale) intent.Sale = true;
            else intent.Purchase = true;
        }

        private bool IsWalletTrade(ShipItem item, bool sale) =>
            !ReferenceEquals(item, null) && _tradeIntent.TryGetValue(item, out var intent) &&
            (sale ? intent.Sale : intent.Purchase);

        // Client-authored runtime items (fishing, shop buy). Such an item is created on the client
        // (RNG id) but must be host-authoritative. The client asks the host to create the real twin;
        // the host's SpawnObject then replicates it and the client remaps its local copy (ResolveClient
        // via _pendingClientItems). Sold goods take the inverse path: NotifySold tells the host to destroy.

        /// <summary>
        /// Client: a runtime item was just authored locally (a caught fish, or a good just bought with
        /// the player's own wallet); ask the host to author the authoritative twin so it becomes shared.
        /// </summary>
        public void NotifyClientAuthored(ShipItem item)
        {
            if (CargoTradeCapture.Active) return;
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (item == null) return;
            if (SessionGateway.IsDedicatedPlaying && SessionGateway.IsBubbleLeader())
            {
                RefreshItems(force: true);
                return;
            }
            if (!IsClientSession) return;
            if (_pendingClientItems.Contains(item)) return;
            int currentId = InstanceIdOf(item);
            if (_hostIds.Contains(currentId) && !_tombstones.Contains(currentId) && !_localClaimed.Contains(currentId)) return;
            uint requestId = ++_nextRequest;
            if (requestId == 0) requestId = ++_nextRequest;
            // Only tradeable goods can ever be sold through TradeSaleJournal (not fish or belt withdrawals).
            bool tradeableGood = (CanSendTradeSales || CanQueueCargoTrade) &&
                !_pendingBeltWithdrawals.Contains(item) && item.GetComponent<Good>() != null;
            Guid tradeAuthor = tradeableGood ? Guid.NewGuid() : Guid.Empty;
            _pendingClientItems.Add(requestId, item, PrefabIndexOf(item), tradeAuthor);
            SessionGateway.Send(BuildAuthorRequest(item, requestId, tradeAuthor), LiteNetLib.DeliveryMethod.ReliableOrdered);
            Remember("out client-authored prefab=" + PrefabIndexOf(item) + " '" + item.name + "'");
        }

        /// <summary>Asked the host for this item and have not had its id back.</summary>
        internal bool AwaitsServerItem(ShipItem item) => !ReferenceEquals(item, null) && _pendingClientItems.Contains(item);

        private FishCatchMsg BuildAuthorRequest(ShipItem item, uint requestId, Guid tradeAuthor)
        {
            bool held = LocalHand(item);
            if (held) LocalPlayerBoat(resolveNow: true);
            BuildPose(item, _clock.ServerTick, out CoordFrame frame, out ushort boatIndex,
                      out Vector3 pos, out Quaternion rot, out _);
            return new FishCatchMsg
            {
                RequestId = requestId,
                TradeAuthor = tradeAuthor == Guid.Empty ? "" : tradeAuthor.ToString("N"),
                PrefabIndex = PrefabIndexOf(item),
                Frame = frame,
                BoatIndex = boatIndex,
                Pos = pos,
                Rot = rot,
                Amount = FoldableState.Capture(item),
                Health = item.health,
                Sold = item.sold,
                MissionIndex = MissionIndexOf(item),
                Purchased = ItemOwnership.Purchased(item),
                WalletTrade = IsWalletTrade(item, false),
                CargoPurchase = EconomyOverhaulCompat.ReadPurchase(item),
                Held = held,
            };
        }

        // Client: items another mod put straight into a cart (Economy Overhaul's purchase into a hired
        // cart). Their cart membership can be sent only once the host has authored them and its id
        // has landed here; until then OnLocalCargo has nothing to name. Dropped after 30 s.
        private readonly Dictionary<ShipItem, float> _cargoAfterAuthor = new Dictionary<ShipItem, float>();
        private readonly List<ShipItem> _cargoAfterAuthorDone = new List<ShipItem>();

        internal void QueueCargoAfterAuthor(ShipItem item)
        {
            if (item != null && SessionGateway.IsBubbleMember()) _cargoAfterAuthor[item] = Time.unscaledTime + 30f;
        }

        private void SendCargoAfterAuthor()
        {
            float now = Time.unscaledTime;
            _cargoAfterAuthorDone.Clear();
            foreach (var pair in _cargoAfterAuthor)
            {
                var item = pair.Key;
                bool ready = TryGetAuthoredCargo(item, out _);
                if (ready || item == null || now > pair.Value) _cargoAfterAuthorDone.Add(item);
            }
            foreach (var item in _cargoAfterAuthorDone)
            {
                if (TryGetAuthoredCargo(item, out var e)) OnLocalCargo(item, e);
                _cargoAfterAuthor.Remove(item);
            }
            _cargoAfterAuthorDone.Clear();
        }

        private bool TryGetAuthoredCargo(ShipItem item, out ItemEntry entry)
        {
            entry = null;
            return item != null && _byItem.TryGetValue(item, out entry) && _hostIds.Contains(entry.InstanceId) &&
                !_pendingClientItems.Contains(item) && IsCurrentItemEntry(entry);
        }

        /// <summary>
        /// Client: a shared item was sold to a shopkeeper locally (own wallet credited by vanilla, item
        /// destroyed locally). Tell the host to destroy its authoritative copy so it despawns for everyone.
        /// Reuses the Consume action (host destroys its copy by id). Capture the ids before local destruction.
        /// </summary>
        public void NotifySold(int instanceId, int prefabIndex)
            => NotifySold(null, instanceId, prefabIndex);

        internal void NotifySold(ShipItem item, int instanceId, int prefabIndex, bool saveTradeSale = true,
            bool flushLeader = true)
        {
            if (CargoTradeCapture.Active) return;
            if (InteractionContext.Suppressed) return;
            if (ItemOperationCapture.Absorb()) return;
            if (SessionGateway.IsDedicatedPlaying && SessionGateway.IsBubbleLeader())
            {
                // Mark the leader's sold entry before refreshing so DespawnObjectMsg(WalletTrade=true)
                // is emitted in the same frame and survives demotion.
                ItemEntry entry = null;
                if (!ReferenceEquals(item, null)) _byItem.TryGetValue(item, out entry);
                if (entry == null && instanceId > 0) _byInstanceId.TryGetValue(instanceId, out entry);
                if (entry != null)
                {
                    entry.Disappearance = ItemDisappearance.NativeDestruction;
                    if (!ReferenceEquals(entry.Item, null)) _destroyingItems.Add(entry.Item);
                    if (flushLeader) RefreshItems(force: true);
                }
                return;
            }
            if (!IsClientSession) return;
            if (prefabIndex <= 0) return;
            // Check the object first: its temporary id can even match an unrelated host item.
            bool durable = !ReferenceEquals(item, null) && CanSendTradeSales;
            if (_pendingClientItems.MarkSoldBeforeBind(item, prefabIndex, durable, out var author))
            {
                if (durable && author != Guid.Empty) QueueTradeSale(0, prefabIndex, author, saveTradeSale, IsWalletTrade(item, true));
                return;
            }
            if (instanceId <= 0 || !_hostIds.Contains(instanceId)) return;
            if (durable)
            {
                QueueTradeSale(instanceId, prefabIndex, Guid.Empty, saveTradeSale, IsWalletTrade(item, true));
                return;
            }
            SendSold(instanceId, prefabIndex, IsWalletTrade(item, true));
        }

        internal void FlushLeaderSales()
        {
            if (SessionGateway.IsDedicatedPlaying && SessionGateway.IsBubbleLeader())
                RefreshItems(force: true);
        }

        private void SendSold(int instanceId, int prefabIndex, bool walletTrade)
        {
            TombstoneClientSoldInstance(instanceId);
            SessionGateway.Send(new ItemRequestMsg { Action = ItemAction.Consume, InstanceId = instanceId, PrefabIndex = prefabIndex, WalletTrade = walletTrade },
                           LiteNetLib.DeliveryMethod.ReliableOrdered);
            Remember("out sold(despawn) id=" + instanceId);
        }

        internal void BeginReceiveBatch() => _receivingBatch = true;

        internal void MarkRemoteConsume(ShipItem item)
        {
            // A foreign prefix may skip DestroyItem. Only the completed original marks an
            // object dead before Unity's end-of-frame destruction.
            if (ReferenceEquals(item, _consumingItem)) _destroyingItems.Add(item);
        }

        internal void BeforeReceive(MsgType type, INetMessage message)
        {
            _receivingClientLifecycle = _receivingBatch && SessionGateway.IsBubbleMember() &&
                (type == MsgType.SpawnObject || type == MsgType.DespawnObject);
            if (!_receivingClientLifecycle) FinishClientLifecycle();
            // Consecutive creations or removals can share one registry pass. Flush before
            // a different message can use their identities, even within the same poll.
            if ((_pendingAuthored.Count > 0 && type != MsgType.FishCatch) ||
                (_consumeRefresh && !(message is ItemRequestMsg request && request.Action == ItemAction.Consume && request.InstanceId != 0)))
                FlushReceivedItems();
        }

        internal void EndReceiveBatch()
        {
            _receivingBatch = false;
            _receivingClientLifecycle = false;
            FinishClientLifecycle();
            FlushReceivedItems();
            RetryAuthorSpawns();
        }

        private void FinishClientLifecycle()
        {
            _receiveBoatCaches = null;
            if (!_clientIndexDirty) return;
            _clientIndexDirty = false;
            _items.Sort((a, b) => a.InstanceId.CompareTo(b.InstanceId));
            for (int i = 0; i < _items.Count; i++) _items[i].Index = (ushort)i;
        }

        private void FlushReceivedItems()
        {
            if (!_consumeRefresh && _pendingAuthored.Count == 0) return;
            if (Time.unscaledTime < _batchRetryAt) return;
            try { RefreshItems(force: true); }
            catch (Exception e)
            {
                // Keep pending authors and removals for the next attempt. A failed registry
                // refresh must not consume the unrelated message that ended the batch.
                _batchRetryAt = Time.unscaledTime + .25f;
                Plugin.Logger.ReportError("[ItemSync] Receive batch refresh failed", e, ref _batchFailures);
                return;
            }
            _consumeRefresh = false;
            try
            {
                // Bind all results before sending, so a retry can replay its authoritative item.
                foreach (var pair in _pendingAuthored)
                {
                    if (!_byItem.TryGetValue(pair.Key, out var entry)) continue;
                    pair.Value.Add(entry.InstanceId);
                    _completedAuthors.Add(entry);
                }
                _pendingAuthored.Clear();
                // Publish even before the world baseline has settled: authors await their host ids.
                // Order containers before their contents so CanPlaceInCrate sees the parent first.
                for (int pass = 0; pass < 2; pass++)
                {
                    foreach (var entry in _completedAuthors)
                    {
                        bool inCrate = entry.Item != null && CrateIdOf(entry.Item) > 0;
                        if ((pass == 0) == inCrate) continue;
                        if (TryPublishAuthor(entry)) continue;
                        QueueAuthorSpawnRetry(entry);
                    }
                }
            }
            finally
            {
                _completedAuthors.Clear();
            }
        }

        private void QueueAuthorSpawnRetry(ItemEntry entry)
        {
            if (entry == null || entry.Item == null || _authorSpawnRetries.Contains(entry)) return;
            if (_authorSpawnRetries.Count == 0) _authorSpawnRetryAt = Time.unscaledTime + .25f;
            _authorSpawnRetries.Add(entry);
        }

        private bool TryPublishAuthor(ItemEntry entry)
        {
            try
            {
                if (BroadcastSpawn(entry)) return true;
                if (entry == null || entry.Item == null || _blockedDeckSpawns.ContainsKey(entry.InstanceId) ||
                    KnownServerItem(entry.InstanceId) || entry.HasHostSentSpawn ||
                    _destroyingItems.Contains(entry.Item) || IsOnForeignDedicatedBoat(entry.Item))
                    return true;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[ItemSync] Author spawn failed, will retry", e, ref _authorSpawnFailures);
                return false;
            }
        }

        private void RetryAuthorSpawns()
        {
            if (_authorSpawnRetries.Count == 0 || Time.unscaledTime < _authorSpawnRetryAt) return;
            _authorSpawnRetryAt = Time.unscaledTime + .25f;
            var remaining = new List<ItemEntry>(_authorSpawnRetries.Count);
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < _authorSpawnRetries.Count; i++)
                {
                    var entry = _authorSpawnRetries[i];
                    if (entry == null || entry.Item == null) continue;
                    bool inCrate = CrateIdOf(entry.Item) > 0;
                    if ((pass == 0) == inCrate) continue;
                    if (!IsCurrentItemEntry(entry) || !_byItem.TryGetValue(entry.Item, out var current) || current != entry ||
                        _tombstones.Contains(entry.InstanceId) || InPersonalInventory(entry.Item) ||
                        KnownServerItem(entry.InstanceId) || entry.HasHostSentSpawn ||
                        _blockedDeckSpawns.ContainsKey(entry.InstanceId) || TryPublishAuthor(entry)) continue;
                    remaining.Add(entry);
                }
            }
            _authorSpawnRetries.Clear();
            _authorSpawnRetries.AddRange(remaining);
        }

        /// <summary>Host: author the item the client created and publish it in this network poll.</summary>
        public void OnFishCatch(FishCatchMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!SessionGateway.IsBubbleLeader()) return;
            uint actor = SessionGateway.SenderNetId();
            if (actor == 0 || msg.RequestId == 0) return;
            try
            {
                var dir = PrefabsDirectory.instance;
                if (dir == null || dir.directory == null || msg.PrefabIndex <= 0 || msg.PrefabIndex >= dir.directory.Length)
                {
                    Remember("reject fish prefab=" + msg.PrefabIndex);
                    return;
                }
                var prefab = dir.directory[msg.PrefabIndex];
                if (prefab == null) return;

                Vector3 pos;
                Quaternion rot;
                Transform boat = null;
                if (msg.Frame == CoordFrame.Boat)
                {
                    boat = BoatLocator.FindByIndex(msg.BoatIndex);
                    if (boat == null) { Remember("reject fish boat=" + msg.BoatIndex); return; }
                    pos = boat.TransformPoint(msg.Pos);
                    rot = boat.rotation * msg.Rot;
                }
                else
                {
                    pos = CoordSpace.Ready ? CoordSpace.RealToLocal(msg.Pos) : msg.Pos;
                    rot = msg.Rot;
                }

                Guid.TryParseExact(msg.TradeAuthor, "N", out Guid tradeAuthor);
                Guid tradeWorld = tradeAuthor != Guid.Empty ? HostTradeWorld() : Guid.Empty;
                if (tradeAuthor != Guid.Empty && TradeSaleJournal.FindAuthor(GameState.modData, tradeWorld, tradeAuthor) < 0)
                    return; // The matching sale arrived on a reconnected peer before this author request.

                var retained = new List<int>();
                if (!_authoredResults.TryBegin(actor, msg.RequestId, retained, out var previous))
                {
                    if (previous.Count == 0) FlushReceivedItems();
                    foreach (int instanceId in previous)
                        if (_byInstanceId.TryGetValue(instanceId, out var entry))
                            BroadcastSpawn(entry, fromPeer, snapshot: true);
                    return;
                }
                Transform spawnParent = boat != null
                    ? boat
                    : (FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null);
                var go = spawnParent != null
                    ? UnityEngine.Object.Instantiate(prefab, pos, rot, spawnParent)
                    : UnityEngine.Object.Instantiate(prefab, pos, rot);
                var item = go.GetComponent<ShipItem>();
                var saveable = go.GetComponent<SaveablePrefab>();
                if (item == null || saveable == null) { UnityEngine.Object.Destroy(go); return; }
                DisableTemplateMeshCollider(item);
                _authoringItem = item;
                if (msg.Purchased) ItemOwnership.MarkPurchase(item);
                if (msg.WalletTrade) MarkWalletTrade(item, false);
                _authoredIdentity[item] = new KeyValuePair<uint, uint>(actor, msg.RequestId);
                item.sold = true;
                // As IslandMarket.SpawnGood does: a Good prefab carries a serialized mission slot
                // (usually 0), and a bought good is ordinary stock.
                var good = go.GetComponent<Good>();
                if (good != null) good.RegisterAsMissionless();
                saveable.prefabIndex = msg.PrefabIndex;
                saveable.RegisterToSave();   // assigns a fresh nonzero host id
                PowerfulOarCompat.OnSharedItemSpawned(msg.PrefabIndex, item);
                ApplyScalarState(item, msg.Amount, msg.Health, msg.Sold, item.nailed);
                // A mission good the client took from its belt keeps its mission: the game's own
                // registration, as for a good the mission handed out. A slot that is empty here or
                // names another product leaves it ordinary stock (set above).
                var missions = PlayerMissions.missions;
                if (good != null && msg.MissionIndex >= 0 && missions != null && msg.MissionIndex < missions.Length &&
                    missions[msg.MissionIndex] != null && MissionNamesProduct(item, msg.MissionIndex))
                {
                    good.RegisterToMission(msg.MissionIndex, missions[msg.MissionIndex].dueDay);
                    PostalExpansionCompat.DressParcel(missions[msg.MissionIndex], item);
                }
                if (msg.Held)
                {
                    _localHeld[item] = actor;
                    SetProxyAttached(item, false);
                    EnterRemoteHeldVisual(item, "host author held");
                }
                if (boat != null)
                    EnsureBoatParentState(item, msg.BoatIndex);
                EconomyOverhaulCompat.SeedPurchase(item, msg.CargoPurchase);
                _pendingAuthored.Add(item, retained);
                _authoringItem = null;
                if (tradeAuthor != Guid.Empty)
                    TradeSaleJournal.RecordAuthor(GameState.modData, tradeWorld, tradeAuthor, saveable.instanceId);
                if (!_receivingBatch) FlushReceivedItems();
                if (tradeAuthor != Guid.Empty) RetryPendingCargoPreparations();
                Remember("in fish catch prefab=" + msg.PrefabIndex + " id=" + saveable.instanceId);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ItemSync] OnFishCatch: " + e.Message);
            }
            finally { _authoringItem = null; }
        }
    }
}
