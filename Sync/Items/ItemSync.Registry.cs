using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // Lifecycle: spawn/despawn (host authoritative)

        private static readonly FieldInfo FarLodFlag = typeof(ShipItem).GetField("farLod");
        private static readonly FieldInfo FarLodTemplate = typeof(RefsDirectory).GetField("LODtemplateFar");

        private readonly HashSet<ShipItem> _debugSpawnItems = new HashSet<ShipItem>();

        /// <summary>F8 debug panel: let a dedicated member admin publish a new local item.</summary>
        internal void NotifyLocalDebugSpawn(ShipItem item)
        {
            if (item == null) return;
            if (SessionGateway.IsDedicatedPlaying && !SessionGateway.IsBubbleLeader())
                _debugSpawnItems.Add(item);
        }

        private struct BlockedDeckSpawn
        {
            public ShipItem Item;
            public ushort Boat;
            public Guid Vessel;
        }

        private readonly Dictionary<int, BlockedDeckSpawn> _blockedDeckSpawns = new Dictionary<int, BlockedDeckSpawn>();
        private float _nextDeckSpawnRetry;

        private bool KnownServerItem(int id) => SessionGateway.IsDedicatedActive &&
            (_seededServerRevisions.ContainsKey(id) || ItemDedicatedBridge.IsAuthoritativeLiveItem(id));

        private static Guid SpawnVessel(ushort boat)
        {
            var bubbles = Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles;
            return bubbles != null && bubbles.TryGetKnownVesselState(boat, out var state) && state != null
                ? state.VesselId : Guid.Empty;
        }

        private bool DeckSpawnPending(ushort boat) =>
            DeckAuthorityHeld(boat) || Runtime.CoopBehaviour.Instance?.Authority?.IsScopedLeasePending(boat) == true;

        private void FlushBlockedDeckSpawns()
        {
            if (_blockedDeckSpawns.Count == 0 || !SessionGateway.IsDedicatedPlaying ||
                Time.unscaledTime < _nextDeckSpawnRetry || !_baselineReady || GameState.currentlyLoading || !GameState.playing) return;
            _nextDeckSpawnRetry = Time.unscaledTime + .25f;
            var ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            var snapshot = new List<KeyValuePair<int, BlockedDeckSpawn>>(_blockedDeckSpawns);
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var pair in snapshot)
                {
                    if (!_blockedDeckSpawns.ContainsKey(pair.Key)) continue;
                    ushort boat = pair.Value.Boat;
                    if (DeckSpawnPending(boat)) continue;
                    if (!_byInstanceId.TryGetValue(pair.Key, out var entry) || !IsCurrentItemEntry(entry) ||
                        _tombstones.Contains(pair.Key) || _seededServerRevisions.ContainsKey(pair.Key) ||
                        InPersonalInventory(entry.Item) ||
                        pair.Value.Vessel != SpawnVessel(boat) ||
                        !DedicatedItemPolicy.MayResumeDeckSpawn(ledger, pair.Key, pair.Value.Item, entry.Item, boat,
                            SpawnSupportIndex(entry.Item), SessionGateway.SimulatesBoat(boat)))
                    {
                        _blockedDeckSpawns.Remove(pair.Key);
                        continue;
                    }
                    bool inCrate = CrateIdOf(entry.Item) > 0;
                    if ((pass == 0) == inCrate) continue;
                    if (entry.HasHostSentSpawn && !KnownServerItem(entry.InstanceId))
                    {
                        _blockedDeckSpawns.Remove(pair.Key);
                        continue;
                    }
                    // Rebuild the pose and attribution after the cut. Never replay a stale packet.
                    if (CanPublishPassiveSpawn(entry)) TryPublishAuthor(entry);
                }
            }
        }

        private static readonly Func<ShipItem, int> _crateIdLookup = CrateIdOf;
        private Func<int, ShipItem> _instanceItemLookup;

        private ushort SpawnSupportIndex(ShipItem item)
        {
            if (item == null) return BoatLocator.NoBoat;
            if (LocalHand(item))
            {
                var handBoat = LocalPlayerBoat();
                return handBoat != null ? BoatLocator.IndexOf(handBoat) : BoatLocator.NoBoat;
            }
            // Called for many items per send tick: the two lookups are cached to allocate nothing.
            var effective = DedicatedItemPolicy.ResolveCrateRoot(item, _crateIdLookup,
                _instanceItemLookup ?? (_instanceItemLookup =
                    id => _byInstanceId.TryGetValue(id, out var parent) && parent.Item != null ? parent.Item : null)); // a destroyed crate is no support
            if (LocalHand(effective))
            {
                var handBoat = LocalPlayerBoat();
                return handBoat != null ? BoatLocator.IndexOf(handBoat) : BoatLocator.NoBoat;
            }
            var boat = ItemSupportBoat(effective);
            ushort index = boat != null ? BoatLocator.IndexOf(boat) : BoatLocator.NoBoat;
            if (index == BoatLocator.NoBoat)
            {
                // On the frame BoatLocalItems.SpawnCachedItems() runs SaveablePrefab.Load,
                // currentActualBoat and transform.parent are still null until EnterBoat runs
                // two FixedUpdates later, while SaveablePrefab.parentObject already names the boat.
                var sv = effective.GetComponent<SaveablePrefab>();
                int parentObj = sv != null ? sv.GetParentObject() : 0;
                if (parentObj > 0 && parentObj < BoatLocator.NoBoat && BoatLocator.FindByIndex((ushort)parentObj) != null)
                    index = (ushort)parentObj;
            }
            return index;
        }

        private int _crateSpawnDepth;

        // A crate's amount otherwise follows on a later background pass, unreliably at first. A leader
        // who left in between had handed over the contents and a crate still full of them.
        private bool SendCrateBeforeContents(int crateId, out ushort blockedBoat)
        {
            blockedBoat = 0;
            if (_crateSpawnDepth >= 8 || !_byInstanceId.TryGetValue(crateId, out var crate) || crate.Item == null ||
                _destroyingItems.Contains(crate.Item))
                return false;
            if (!crate.HasHostSentSpawn && !KnownServerItem(crateId))
            {
                if (!CanPublishPassiveSpawn(crate) || _restoringItems.ContainsKey(crateId))
                    return false;
                _crateSpawnDepth++;
                bool sent;
                try { sent = BroadcastSpawn(crate); }
                finally { _crateSpawnDepth--; }
                if (!sent)
                {
                    if (_blockedDeckSpawns.TryGetValue(crateId, out var parentBlocked))
                        blockedBoat = parentBlocked.Boat;
                    return false;
                }
                crate.SentRevision = crate.Revision;
                crate.SemanticActive = false;
                return true;
            }
            var state = BuildState(crate, _clock.ServerTick);
            if (crate.Revision == crate.SentRevision && !crate.SemanticActive) return true;
            crate.SentRevision = crate.Revision;
            crate.SemanticActive = false;
            RecordHostSentPose(crate, state, clearDeferredFar: true);
            SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
            return true;
        }

        private bool IsOnForeignDedicatedBoat(ShipItem item)
        {
            if (item == null || !SessionGateway.IsDedicatedActive || LocalHand(item)) return false;
            return IsForeignDedicatedBoat(SpawnSupportIndex(item));
        }

        private static bool IsForeignDedicatedBoat(ushort boat)
            => !ItemDisappearancePolicy.CanAuthorPassiveBoatSpawn(SessionGateway.IsDedicatedActive, boat, BoatLocator.NoBoat,
                SessionGateway.IsDedicatedBubbleBoat(boat), SessionGateway.IsDedicatedKnownVessel(boat));

        // The boat's cache kept a copy of an item that is dead or lives elsewhere. Left in place it would
        // be given a new shared id as soon as its boat enters our bubble, which duplicates the item.
        private bool IsStaleForeignCopy(ShipItem item, int id)
            => !_operationApplying && item.held == null && !InPersonalInventory(item) && !_localHeld.ContainsKey(item) &&
               !_authoredIdentity.ContainsKey(item) && !_pendingBeltWithdrawals.Contains(item) &&
               !_localClaimed.Contains(id) && !_restoringItems.ContainsKey(id) && !IsOperationCreated(item);

        private void RemoveStaleForeignCopies(List<ShipItem> stale)
        {
            for (int i = 0; i < stale.Count; i++)
            {
                var item = stale[i];
                if (item == null) continue;
                int id = 0;
                try
                {
                    var saveable = item.GetComponent<SaveablePrefab>();
                    if (saveable != null) id = saveable.instanceId;
                    DetachFromContainersBeforeDestroy(item);
                    if (saveable != null) saveable.Unregister();
                }
                catch (Exception ex) { Plugin.Logger.LogWarning("[ItemSync] Stale boat copy cleanup id=" + id + ": " + ex.Message); }
                UnityEngine.Object.Destroy(item.gameObject);
                Plugin.Logger.LogInfo("[ItemSync] Removed a stale cached copy of item #" + id + " from a boat outside the bubble.");
            }
        }

        private bool BroadcastSpawn(ItemEntry e, LiteNetLib.NetPeer peer = null, bool snapshot = false)
        {
            if (e == null || e.Item == null || _operationApplying || e.Item == _authoringItem ||
                _pendingAuthored.ContainsKey(e.Item) || _destroyingItems.Contains(e.Item)) return false;
            if (snapshot && _blockedDeckSpawns.ContainsKey(e.InstanceId)) return false;
            // An unloaded island can remain absent for hours. Don't requeue the
            // entire manifest every frame because one placement is unresolved.
            if (PlacementPending(e) || IsBeltProjectionPending(e.InstanceId) || BlocksPendingBoatDropPublication(e)) return false;
            if (SessionGateway.IsDedicatedActive && SessionGateway.IsBubbleLeader())
            {
                ushort boat = SpawnSupportIndex(e.Item);
                if (peer == null && !snapshot && DeckSpawnPending(boat))
                {
                    if (!KnownServerItem(e.InstanceId))
                        _blockedDeckSpawns[e.InstanceId] = new BlockedDeckSpawn
                            { Item = e.Item, Boat = boat, Vessel = SpawnVessel(boat) };
                    QueueDeferredManifest();
                    return false;
                }
                if (!LocalHand(e.Item) && IsForeignDedicatedBoat(boat)) return false;
            }
            if (DeckAuthorityHeld(e))
            {
                QueueDeferredManifest();
                return false;
            }
            var state = BuildState(e, _clock.ServerTick);
            if (!snapshot && peer == null && state.CrateId > 0 && state.CrateId != e.InstanceId &&
                !KnownServerItem(e.InstanceId) && SessionGateway.IsBubbleLeader())
            {
                if (!SendCrateBeforeContents(state.CrateId, out ushort parentBlockedBoat))
                {
                    if (parentBlockedBoat != 0)
                        _blockedDeckSpawns[e.InstanceId] = new BlockedDeckSpawn
                            { Item = e.Item, Boat = parentBlockedBoat, Vessel = SpawnVessel(parentBlockedBoat) };
                    QueueDeferredManifest();
                    return false;
                }
            }
            CoordFrame frame = state.Frame; ushort boatIndex = state.BoatIndex;
            Vector3 pos = state.Pos, vel = state.Vel; Quaternion rot = state.Rot;
            Guid nativeFreight = MissionSync.Instance?.FreightFor(e.Item) ?? Guid.Empty;
            Guid freightId = !snapshot && peer == null ? nativeFreight : Guid.Empty;
            int cargoPort = state.CargoPort;
            if (_authoredPersonalCartPorts.TryGetValue(e.Item, out int authoredCartPort))
            {
                cargoPort = authoredCartPort;
                frame = CoordFrame.World;
                boatIndex = BoatLocator.NoBoat;
                vel = Vector3.zero;
            }
            var msg = new SpawnObjectMsg
            {
                AuthorRequester = e.AuthorRequester,
                AuthorRequestId = e.AuthorRequestId,
                Purchased = ItemOwnership.Purchased(e.Item),
                WalletTrade = !snapshot && IsWalletTrade(e.Item, false),
                StarterItem = ItemOwnership.Starter(e.Item),
                IsBaselineItem = NativeFreightBaseline.Includes(_baselineItems.Contains(e.Item), nativeFreight),
                FarLod = FarLodFlag?.GetValue(e.Item) is true,
                Kind = (byte)NetObjKind.Item,
                Revision = state.Revision, Tick = state.Tick,
                Requester = state.Requester, RequestId = state.RequestId,
                LightOn = state.LightOn, Extras = state.Extras, Details = state.Details, Attached = state.Attached,
                InstanceId = e.InstanceId,
                PrefabIndex = e.PrefabIndex,
                Frame = frame,
                BoatIndex = boatIndex,
                Pos = pos,
                Rot = rot,
                Vel = vel,
                HolderNetId = state.HolderNetId,
                Amount = state.Amount,
                Health = e.Item.health,
                Sold = e.Item.sold,
                Nailed = e.Item.nailed,
                CrateId = state.CrateId,
                CargoPort = cargoPort,
                InventorySlot = state.InventorySlot,
                IsSnapshot = snapshot,
                MissionIndex = freightId != Guid.Empty ? MissionSync.Instance.FreightSlotFor(e.Item) : MissionIndexOf(e.Item),
                FreightId = freightId,
            };
            if (Runtime.CoopBehaviour.Instance?.Dedicated?.CanPublishPrefab(msg.PrefabIndex) == false) return false;
            if (freightId != Guid.Empty)
            {
                if (!SessionGateway.IsGameplayConnected() ||
                    Runtime.CoopBehaviour.Instance.Dedicated.TrySendBoundFreightSpawn(msg) != true) return false;
                MissionSync.Instance.MarkFreightSent(e.Item);
            }
            else SessionGateway.Send(msg, LiteNetLib.DeliveryMethod.ReliableOrdered);
            if (!snapshot && peer == null)
            {
                e.HasHostSentSpawn = true;
                _blockedDeckSpawns.Remove(e.InstanceId);
            }
            if (peer == null || !e.HasHostSentPose || (!e.WasActive && e.HostSentFrame != state.Frame))
                RecordHostSentPose(e, state, clearDeferredFar: peer == null);
            return true;
        }

        private void BroadcastDespawn(ItemEntry e)
        {
            if (e == null || PlacementPending(e) || IsBeltProjectionPending(e.InstanceId)) return;
            _legacyDeck.Forget(e.InstanceId);
            _tombstones.Add(e.InstanceId);
            ForgetRetiredCargoAge(e.InstanceId);
            if (e.InstanceId > 0)
            {
                ItemOwnership.Forget((uint)e.InstanceId);
            }
            _registry.Remove(e.NetId);
            if (e.Item != null)
            {
                _localHeld.Remove(e.Item);
                _pendingPickupReassert.Remove(e.Item);
                _authoredIdentity.Remove(e.Item);
                _authoredPersonalCartPorts.Remove(e.Item);
                _baselineItems.Remove(e.Item);
                _hiddenVisuals.Remove(e.Item);
                _hostHeldFromBelt.Remove(e.Item);
                CancelPendingDynamic(e.Item);
            }
            // A re-entrant registry scan during native cleanup may retire the local
            // binding, but the complete cut's result owns the server removal.
            if (_operationApplying || ItemOperationCapture.IsQueuedLocalChopSource(e.InstanceId)) return;
            SessionGateway.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = e.InstanceId, WalletTrade = IsWalletTrade(e.Item, true) },
                           LiteNetLib.DeliveryMethod.ReliableOrdered);

        }

        // A far boat or house keeps its items in a cache: waiting for those is the normal case.
        private const string WaitsInCache = "in the cache of a boat or house that is not loaded here";

        /// <summary>
        /// Host items that still have no local counterpart: one line per cause, not per item — a far
        /// boat alone can hold dozens. Only a cause other than the cache is a warning.
        /// </summary>
        private void ReportSpawnWait(List<SpawnObjectMsg> waiting)
        {
            var cached = CachedLocalItemIds();
            var causes = new Dictionary<string, List<int>>();
            foreach (var spawn in waiting)
            {
                string cause = SpawnWaitReason(spawn, cached);
                if (!causes.TryGetValue(cause, out var ids)) causes[cause] = ids = new List<int>();
                ids.Add(spawn.InstanceId);
            }
            foreach (var pair in causes)
            {
                string text = "[ItemSync] role=Client " + pair.Value.Count + " host item(s) without a local counterpart after " +
                              SpawnWait.ReportAfter + " s, still waiting: " + pair.Key + " (ids " +
                              string.Join(", ", pair.Value.GetRange(0, Math.Min(8, pair.Value.Count))) +
                              (pair.Value.Count > 8 ? ", ..." : "") + ")";
                if (pair.Key == WaitsInCache) Plugin.Logger.LogInfo(text); else Plugin.Logger.LogWarning(text);
            }
        }

        private string SpawnWaitReason(SpawnObjectMsg msg, HashSet<int> cached)
        {
            bool local = _byInstanceId.TryGetValue(msg.InstanceId, out var entry) && entry.Item != null;
            if (local && entry.PrefabIndex != msg.PrefabIndex) return "the local item with the same id has another prefab";
            if (!local && cached.Contains(msg.InstanceId)) return WaitsInCache;
            if (_saveIdentity.Contains(msg.InstanceId, msg.PrefabIndex))
                return !local ? "in the save, but neither loaded nor cached on this machine"
                     : !ItemComponents.SaveLoaded(entry.Item) ? "saved state has not finished loading"
                     : "the local copy is still being created by this player";
            if (msg.AuthorRequester == SessionGateway.LocalNetId() && msg.AuthorRequestId != 0) return "the item this player created is gone";
            return "could not be created";
        }

        private static HashSet<int> CollectPersonalBeltIds()
        {
            var ids = new HashSet<int>();
            try
            {
                var slots = GPButtonInventorySlot.inventorySlots;
                if (slots == null) return ids;
                foreach (var slot in slots)
                {
                    var item = slot != null ? slot.currentItem : null;
                    int id = InstanceIdOf(item);
                    if (id > 0) ids.Add(id);
                }
            }
            catch { }
            return ids;
        }

        private void RecordCachedSaveIdentities(HashSet<int> beltIds)
        {
            try
            {
                if (_fBoatCachedItems == null)
                    _fBoatCachedItems = typeof(BoatLocalItems).GetField("cachedItems", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fBoatCachedItems == null) return;
                foreach (var localItems in UnityEngine.Object.FindObjectsOfType<BoatLocalItems>())
                {
                    var list = _fBoatCachedItems.GetValue(localItems) as List<SavePrefabData>;
                    if (list == null) continue;
                    foreach (var data in list)
                    {
                        if (data == null || data.instanceId <= 0 || data.prefabIndex <= 0) continue;
                        if (CoopProfile.IsPersonalBelt(data) || beltIds.Contains(data.instanceId) || _byInstanceId.ContainsKey(data.instanceId))
                            continue;
                        _saveIdentity.Add(data.instanceId, data.prefabIndex);
                        _lastLoadedSaveIdentity.Add(data.instanceId, data.prefabIndex);
                    }
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] Failed to index cached items for rejoin: " + e.Message); }
        }

        private static HashSet<int> CachedLocalItemIds(bool failClosed = false)
        {
            var ids = new HashSet<int>();
            try
            {
                if (_fBoatCachedItems == null)
                    _fBoatCachedItems = typeof(BoatLocalItems).GetField("cachedItems", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fBoatCachedItems == null) return failClosed ? null : ids;
                foreach (var localItems in UnityEngine.Object.FindObjectsOfType<BoatLocalItems>())
                {
                    var list = _fBoatCachedItems.GetValue(localItems) as List<SavePrefabData>;
                    if (list == null) continue;
                    foreach (var data in list) if (data != null) ids.Add(data.instanceId);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ItemSync] Failed to read cached items: " + e.Message);
                if (failClosed) return null;
            }
            return ids;
        }

        internal bool HasPendingQuarantineCustody(int id)=>_localClaimed.Contains(id) ||
            _byInstanceId.TryGetValue(id,out var e) && e.Item!=null && (LocalHand(e.Item)||InPersonalInventory(e.Item));
        private static bool QuarantineBlocks(int id,uint revision)=>id>0 &&
            Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger.BlocksAdminProjection((uint)id,revision)==true;
        public void OnSpawnObject(SpawnObjectMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if(QuarantineBlocks(msg.InstanceId,msg.Revision))return;
            if (OlderThanManagedCarrier(msg.InstanceId, msg.Revision) || BlocksNativeLampLegacyItem(msg.InstanceId) ||
                BlocksNativeLampLegacyItem(msg.CrateId)) return;
            NoteGivenItem(msg, fromPeer);
            if (TryApplyNearbyShoreSnapshot(msg, fromPeer)) return;
            if (ItemDedicatedBridge.IsDedicatedServerRestorePush(msg, fromPeer))
            {
                // Lure grants allocate fresh IDs; they are not explicit revocations of tombstones.
                if (BetterFishingSwapLureClient.StageReturnedGrant(msg)) return;
                if (!ItemDedicatedBridge.TryAcceptServerRestore(msg))
                    return;
                ReviveTombstone(msg.InstanceId);
                _serverEvicted.Remove(msg.InstanceId);
                if (msg.HolderNetId == 0 && msg.CargoPort < 0 &&
                    _byInstanceId.TryGetValue(msg.InstanceId, out var liveRestored) &&
                    IsCurrentItemEntry(liveRestored) && liveRestored.PrefabIndex == msg.PrefabIndex &&
                    liveRestored.HolderNetId != 0 && liveRestored.Revision >= msg.Revision)
                    return;
                if (!ApplyDedicatedConsumableSnapshot(msg)) QueueRestoredItem(msg);
                return;
            }
            if (_pendingSpawns.TryGetValue(msg.InstanceId, out var pendingProjection))
                NativeConsumptionWire.CarryPendingSpawnScalarFence(pendingProjection, msg);
            bool publicHand = PublicHandSnapshot.IsSnapshot(msg) && SessionGateway.IsDedicatedPlaying &&
                SessionGateway.IsServerPushInDedicated(fromPeer) &&
                (fromPeer != null || _pendingSpawns.TryGetValue(msg.InstanceId, out var savedHand) && ReferenceEquals(savedHand, msg));
            if ((!SessionGateway.IsBubbleMember() && !publicHand) || msg.Kind != (byte)NetObjKind.Item) return;
            if (publicHand)
            {
                var dedicated = Runtime.CoopBehaviour.Instance.Dedicated;
                if (msg.HolderNetId == dedicated.AssignedNetId || !dedicated.Bubbles.HasMember(msg.HolderNetId) ||
                    (msg.Frame == CoordFrame.Boat && !SessionGateway.IsDedicatedBubbleBoat(msg.BoatIndex)))
                {
                    _pendingSpawns.Remove(msg.InstanceId);
                    return;
                }
                // An admin move or vessel storage removed this item here, and another player now carries it.
                if (fromPeer != null && _serverEvicted.Contains(msg.InstanceId))
                {
                    if (!ItemDedicatedBridge.TryAcceptServerRestore(msg)) return;
                    ReviveTombstone(msg.InstanceId);
                    _serverEvicted.Remove(msg.InstanceId);
                }
                if (!CoordSpace.Ready)
                {
                    QueuePendingSpawn(msg);
                    return;
                }
                // A reliable identity is not a reply to this client's in-flight pickup/drop.
                if (_byInstanceId.TryGetValue(msg.InstanceId, out var live) && live.Item != null &&
                    (LocalHand(live.Item) || InPersonalInventory(live.Item)))
                {
                    _pendingSpawns.Remove(msg.InstanceId);
                    return;
                }
            }
            bool handForLeader = publicHand && SessionGateway.IsBubbleLeader();
            if (ItemDedicatedBridge.ShouldSuppressTombstonedSpawn(msg)) return;
            if (TryDeferCargoTradeSpawn(msg)) return;
            if (_tombstones.Contains(msg.InstanceId) || _localClaimed.Contains(msg.InstanceId)) return;
            uint myNetId = SessionGateway.LocalNetId();
            var tradeItem = _pendingClientItems.Resolve(msg.AuthorRequester, myNetId, msg.AuthorRequestId,
                msg.PrefabIndex, msg.InstanceId);
            if (!ReferenceEquals(tradeItem, null)) WalletSync.Instance?.BindTradeItem(tradeItem, msg.InstanceId);
            if (_pendingClientItems.TakeSoldBeforeBind(msg.AuthorRequester, myNetId, msg.AuthorRequestId,
                msg.PrefabIndex, msg.InstanceId, out bool durableSale, out Guid soldAuthor))
            {
                // This is the receipt for a purchase already sold locally. Suppress the echo before
                // binding or spawning. A journalled sale already names the original author.
                EconomyOverhaulCompat.ForgetCondition(msg.InstanceId);
                _tombstones.Add(msg.InstanceId);
                _pendingSpawns.Remove(msg.InstanceId);
                _pendingStates.Remove(msg.InstanceId);
                _spawnWait.Remove(msg.InstanceId);
                if (!durableSale) SendSold(msg.InstanceId, msg.PrefabIndex, IsWalletTrade(tradeItem, true));
                else if (_dedicatedTradeProfile?.BindWalletSale(soldAuthor, msg.PrefabIndex, msg.InstanceId, Time.unscaledTime) == true)
                {
                    _tradeProfileDirty = true;
                    _nextTradeRetry = 0f;
                }
                return;
            }
            bool sceneWasDeferred = _pendingDedicatedBootstrapSpawns.TryGet(msg.InstanceId, out var stored);
            var ancestryIssue = SailwindCoop.WorldServer.ItemAncestorIssue.None;
            if (sceneWasDeferred &&
                !MatchesDeferredBootstrapPlacement(stored, msg.PrefabIndex, msg.Revision, msg.CrateId,
                    msg.CargoPort, msg.Frame, msg.BoatIndex, out ancestryIssue)) return;
            if (sceneWasDeferred && NativeConsumptionWire.MaskReplicaScalars(stored.Record.NativeConsumeRevision,
                msg.Revision, stored.Record.Amount, stored.Record.Health, ref msg.Amount, ref msg.Health) &&
                NativeSoupSlice.IsPot(stored.Record.PrefabIndex))
                NativeSoupSlice.CopyRecipe(msg.Details, msg.Amount, msg.Health, stored.Record.ExtraValues);
            _legacyDeck.Forget(msg.InstanceId); // a new authority advertisement supersedes an old cache row
            ObserveProjectionSpawn(msg, fromPeer);
            if (!_baselineReady)
            {
                QueuePendingSpawn(msg);
                return;
            }
            CoordFrame spawnFrame = msg.Frame;
            ushort spawnBoat = msg.BoatIndex;
            Vector3 spawnPos = msg.Pos;
            Quaternion spawnRot = msg.Rot;
            int cargoPort = msg.CargoPort;
            if (SessionGateway.IsDedicatedActive && msg.CrateId == msg.InstanceId) return;
            bool storedCrate = SessionGateway.IsDedicatedActive && msg.CrateId > 0;
            if (storedCrate) cargoPort = -1;
            if (SessionGateway.IsDedicatedActive && (!BootstrapAttachmentReady(cargoPort, msg.CrateId) ||
                (storedCrate && !TryGetBootstrapCrateStage(msg.CrateId, ancestryIssue, out spawnFrame, out spawnBoat,
                    out spawnPos, out spawnRot))))
            {
                if (sceneWasDeferred && msg.Revision <= stored.Record.ItemRevision)
                    return; // the original durable record already waits for its scene
                QueuePendingSpawn(msg);
                return;
            }
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                var e = ResolveClient(msg.InstanceId, msg.PrefabIndex, spawnFrame, spawnBoat, spawnPos,
                    msg.Amount, msg.Health, msg.Sold, msg.Nailed, allowSpawn: true,
                    authorRequestId: msg.AuthorRequester == myNetId ? msg.AuthorRequestId : 0,
                    baseline: msg.IsBaselineItem && msg.AuthorRequestId == 0, projectionSpawn: msg,
                    confirmedGrant: handForLeader);
                if (_localClaimed.Contains(msg.InstanceId))
                {
                    _pendingSpawns.Remove(msg.InstanceId);
                    _pendingStates.Remove(msg.InstanceId);
                    _spawnWait.Remove(msg.InstanceId);
                    return;
                }
                if (e == null || e.Item == null)
                {
                    QueuePendingSpawn(msg);
                    return;
                }
                uint consumeRevision = msg.NativeConsumeRevision;
                if (sceneWasDeferred) consumeRevision = Math.Max(consumeRevision, stored.Record.NativeConsumeRevision);
                if (consumeRevision > e.NativeConsumeRevision && msg.Revision == consumeRevision &&
                    GetTrackedRevision(msg.InstanceId) <= consumeRevision)
                {
                    ApplyScalarState(e.Item, msg.Amount, msg.Health, e.Item.sold, e.Item.nailed);
                    ObserveConfirmedRodWear(e, msg.Revision, msg.Health);
                    if (e.Item is ShipItemSoup pot) ApplyProjectedSoup(pot, msg.Details);
                }
                e.NativeConsumeRevision = Math.Max(e.NativeConsumeRevision, consumeRevision);
                if (sceneWasDeferred)
                {
                    if (cargoPort >= 0)
                    {
                        e.Item.daysInStorage = Math.Max(0, stored.Record.DaysInStorage);
                        ApplyAuthoritativeCargoAge(e.Item);
                    }
                    SetRemoteInventoryVisual(e.Item, hidden: true);
                    _pendingDedicatedBootstrapSpawns.Remove(msg.InstanceId);
                }
                if (msg.FarLod) ApplyFarLod(e.Item);
                // Before the state: applying it rebuilds the look text, which reads the mission.
                ApplyMissionIndex(e.Item, msg.InstanceId, msg.MissionIndex);
                var state = new ItemStateMsg {
                    InstanceId = msg.InstanceId, PrefabIndex = msg.PrefabIndex,
                    Revision = msg.Revision, Tick = msg.Tick, Requester = msg.Requester, RequestId = msg.RequestId,
                    Frame = spawnFrame, BoatIndex = spawnBoat, Pos = spawnPos, Rot = spawnRot, Vel = storedCrate ? Vector3.zero : msg.Vel,
                    HolderNetId = msg.HolderNetId, Amount = msg.Amount, Health = msg.Health, Sold = msg.Sold,
                    Nailed = msg.Nailed, CrateId = msg.CrateId, CargoPort = cargoPort,
                    InventorySlot = msg.InventorySlot, Attached = msg.Attached, LightOn = msg.LightOn, Extras = msg.Extras, Details = msg.Details
                };
                if (publicHand)
                {
                    if (TryApplyItemState(state, acceptLeaderHandSnapshot: handForLeader) != ItemApplyStatus.Applied)
                    {
                        QueuePendingSpawn(msg);
                        return;
                    }
                    // Demotion deliberately discards the old leader's publisher sample.
                    // An unchanged hand may already have passed the revision/tick gate
                    // while this client was a member. Rebuild only its missing visual.
                    if (!handForLeader && !e.Net.HasData && !e.Gate.Pending && e.Revision <= state.Revision)
                    {
                        var gate = e.Gate.CaptureSnapshot();
                        var pose = gate.HaveState ? PublicHandSnapshot.CommittedObserverPose(state, e.RemotePose,
                            e.HolderNetId, e.InventorySlot, gate.Revision, gate.PoseTick) : null;
                        if (pose != null)
                        {
                            e.RemotePose = null; // rebind the coordinate frame of the empty playback buffer
                            PushRemoteItemPose(e, pose);
                            ApplyPendingDropPlacementFromState(e, pose, poseApplied: true, loose: false);
                        }
                    }
                }
                else OnItemState(state, fromPeer);
                ItemStateMsg waiting;
                if (_pendingStates.TryGetValue(msg.InstanceId, out waiting))
                    if (TryApplyItemState(waiting) == ItemApplyStatus.Applied) _pendingStates.Remove(msg.InstanceId);
                _pendingSpawns.Remove(msg.InstanceId);
                _spawnWait.Remove(msg.InstanceId);
                if (SessionGateway.IsDedicatedActive && ItemOwnership.HasRecord(msg.InstanceId))
                    ItemOwnership.Refresh();
            }
            // Lifecycle notices are emitted by the originating domain, never by manifests/echoes.
        }

        private void NoteGivenItem(SpawnObjectMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (msg.Given && !msg.Attached && msg.InstanceId > 0 &&
                ItemDedicatedBridge.IsDedicatedServerRestorePush(msg, fromPeer))
                _givenItems.Add(msg.InstanceId);
        }

        private void QueuePendingSpawn(SpawnObjectMsg msg)
        {
            if (_pendingSpawns.TryGetValue(msg.InstanceId, out var queued))
            {
                if (msg.Revision < queued.Revision || (msg.Revision == queued.Revision && msg.Tick < queued.Tick)) return;
                NativeConsumptionWire.CarryPendingSpawnScalarFence(queued, msg);
            }
            if (!_pendingSpawns.Enqueue(msg.InstanceId, msg))
                ReportItemQueueOverflow(msg.InstanceId, "pending spawn");
        }

        private static void ApplyFarLod(ShipItem item)
        {
            if (FarLodFlag == null || FarLodFlag.GetValue(item) is true) return;
            FarLodFlag.SetValue(item, true);
            // A new item's coroutine reads farLod when it creates the group. A matching item
            // from the world save may already have built its group with the standard template.
            var group = item.GetComponent<LODGroup>();
            var refs = RefsDirectory.instance;
            if (group == null || refs == null || !(FarLodTemplate?.GetValue(refs) is LODGroup template) || template == null) return;
            var levels = template.GetLODs();
            if (levels.Length == 0) return;
            levels[0].renderers = new[] { item.GetComponent<Renderer>() };
            group.SetLODs(levels);
        }

        public void OnDespawnObject(DespawnObjectMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            bool isDirectDedicatedDespawn = SessionGateway.IsDedicatedPlaying &&
                SessionGateway.IsServerPushInDedicated(fromPeer) && msg.InstanceId > 0;
            if (!SessionGateway.IsBubbleMember() && !isDirectDedicatedDespawn) return;
            if (msg.Kind != (byte)NetObjKind.Item || BlocksNativeLampLegacyItem(msg.InstanceId)) return;
            if (msg.InstanceId > 0)
            {
                // An admin move can revive the same ID before the next retry tick.
                CancelPendingDynamicById(msg.InstanceId);
                _deferredAcceptedRequests.RemoveForItem(msg.InstanceId);
                _itemUses.Remove(msg.InstanceId);
                _restoringItems.Remove(msg.InstanceId);
                _givenItems.Remove(msg.InstanceId);
                _legacyDeck.Forget(msg.InstanceId);
                _projectionLosses.Remove(msg.InstanceId);
                _pendingDedicatedBootstrapSpawns.Remove(msg.InstanceId);
                ItemOwnership.Forget((uint)msg.InstanceId);
                ItemDedicatedBridge.RecordDedicatedDespawn(msg.InstanceId);
            }
            // InstanceId == 0 is the end of the host's item manifest (see SendManifest), not an item.
            if (msg.InstanceId == 0)
            {
                // Only a packet from the host ends a manifest; an operation result replays despawns
                // through this method with no peer, and a zero id there must not clear the world.
                if (fromPeer == null) return;
                try { PruneUnsharedItems(); }
                catch (Exception ex) { Plugin.Logger.LogError("[ItemSync] role=Client removing leftover items failed: " + ex); }
                return;
            }
            EconomyOverhaulCompat.ForgetCondition(msg.InstanceId);
            _tombstones.Add(msg.InstanceId);
            if (isDirectDedicatedDespawn && fromPeer != null) _serverEvicted.Add(msg.InstanceId);
            else _serverEvicted.Remove(msg.InstanceId);
            ForgetRetiredCargoAge(msg.InstanceId);
            _saveIdentity.Remove(msg.InstanceId);
            _lastLoadedSaveIdentity.Remove(msg.InstanceId);
            _lastKnownSharedIds.Remove(msg.InstanceId);
            _pendingStates.Remove(msg.InstanceId);
            _pendingSpawns.Remove(msg.InstanceId);
            _spawnWait.Remove(msg.InstanceId);
            _pendingMissionGoods.Remove(msg.InstanceId);
            _pendingBootstrapMemberships.Remove(msg.InstanceId);
            // Our own copy may already sit in a BoatLocalItems cache (we left the boat's or house's range
            // before the host did). The host brings the item back under a NEW id, so a cached entry with
            // this one would respawn as a ghost next to it.
            RemoveCachedLocalItem(msg.InstanceId);
            // We claimed this item into our own belt — the despawn is the host dropping its shared copy in
            // response. Keep our local (now player-local) item; just untrack it. Other peers destroy theirs.
            if (_localClaimed.Remove(msg.InstanceId))
            {
                if (_byInstanceId.TryGetValue(msg.InstanceId, out var claimed))
                {
                    _items.Remove(claimed);
                    if (claimed.InHeldEntries) { claimed.InHeldEntries = false; RemoveHeldEntrySwapBack(claimed); }
                    if (claimed.InInstrumentEntries) { claimed.InInstrumentEntries = false; RemoveInstrumentEntrySwapBack(claimed); }
                    _byInstanceId.Remove(msg.InstanceId);
                    InvalidateLooseCache();
                    _registry.Remove(claimed.NetId);
                    if (msg.InstanceId > 0) ModApi.ModApiRuntime.NotifyItemDespawned((uint)msg.InstanceId);
                    if (claimed.Item != null)
                    {
                        _byItem.Remove(claimed.Item);
                        _localHeld.Remove(claimed.Item);
                        _pendingPickupReassert.Remove(claimed.Item);
                        _baselineItems.Remove(claimed.Item);
                        RestoreHiddenVisualsOnly(claimed.Item, restoreScale: false);
                        _solidCargo.Remove(claimed.Item);
                    }
                }

                return;
            }

            if (!_byInstanceId.TryGetValue(msg.InstanceId, out var e))
            {

                return;
            }
            if (isDirectDedicatedDespawn && Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsVanillaWarehouseCheckout == true)
                ItemOwnership.LeaveWarehouse(e.Item);
            DestroyClientEntry(e, msg.InstanceId);
        }

        /// <summary>
        /// Client: the host finished naming its items (manifest end). The host's set is the whole shared
        /// world, so a local item it did not name is a leftover — most visibly after a join from an
        /// already loaded world, where our old copies used to stay next to the host's. Items in the belt
        /// or without a stable identity are not in <c>_items</c> and are never touched.
        /// </summary>
        private void PruneUnsharedItems()
        {
            if (!_baselineReady) return;
            RefreshItems(force: true);
            var leftovers = new List<ItemEntry>();
            int protectedLedgerCount = 0;
            foreach (var e in _items)
            {
                if (e.Item == null || _hostIds.Contains(e.InstanceId)) continue;
                if (MissionSync.Instance?.ProtectNativeFreight(e.Item, KnownServerItem(e.InstanceId),
                    _tombstones.Contains(e.InstanceId)) == true) continue;
                // Still on its way to a host id: a spawn that could not be resolved yet, an item we are
                // authoring, or one in our hand.
                if (_pendingSpawns.ContainsKey(e.InstanceId) || _pendingStates.ContainsKey(e.InstanceId) ||
                    _localClaimed.Contains(e.InstanceId) || _pendingClientItems.Contains(e.Item) ||
                    IsOperationCreated(e.Item) || e.Item == _pendingHeldItem || e.Item.held != null ||
                    _localHeld.ContainsKey(e.Item) || IsInLocalCargoCart(e.Item)) continue;
                // On Dedicated, WorldServer's ItemLedger is the durable authority for live world items.
                // Never let an empty/partial peer-leader manifest wipe items the server confirmed alive.
                if (!_tombstones.Contains(e.InstanceId) && ItemDedicatedBridge.IsAuthoritativeLiveItem(e.InstanceId))
                {
                    _hostIds.Add(e.InstanceId);
                    protectedLedgerCount++;
                    continue;
                }
                leftovers.Add(e);
            }
            foreach (var e in leftovers)
            {
                _saveIdentity.Remove(e.InstanceId);
                _lastLoadedSaveIdentity.Remove(e.InstanceId);
                _lastKnownSharedIds.Remove(e.InstanceId);
                RemoveCachedLocalItem(e.InstanceId);
                // Destroy lands at the end of the frame; keep a rescan before that from finding it again.
                _destroyingItems.Add(e.Item);
                DestroyClientEntry(e, e.InstanceId);
            }
            // No host save was loaded in this session, so the world and its item caches are left over
            // from an earlier one. A cached item of a far boat or house would come back later under an
            // id the host no longer uses. After a normal join (or in-place rejoin) the caches hold
            // items from the host's world — those must stay.
            int cached = !_hasLoadedWorldBaseline && _saveIdentity.Count == 0 ? RemoveCachedItemsNotShared() : 0;
            Plugin.Logger.LogInfo("[ItemSync] role=Client host manifest complete: " + _hostIds.Count +
                                  " host items, removed " + leftovers.Count + " local and " + cached +
                                  " cached items the host does not have" +
                                  (protectedLedgerCount > 0 ? (" (protected " + protectedLedgerCount + " live ledger items)") : ""));
        }

        /// <summary>Client: drop every cached far-boat/house item whose id the host has not named.</summary>
        private int RemoveCachedItemsNotShared()
        {
            int removed = 0;
            try
            {
                if (_fBoatCachedItems == null)
                    _fBoatCachedItems = typeof(BoatLocalItems).GetField("cachedItems", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fBoatCachedItems == null) return 0;
                foreach (var localItems in UnityEngine.Object.FindObjectsOfType<BoatLocalItems>())
                {
                    var list = _fBoatCachedItems.GetValue(localItems) as List<SavePrefabData>;
                    if (list == null) continue;
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (list[i] != null && _hostIds.Contains(list[i].instanceId)) continue;
                        list.RemoveAt(i);
                        removed++;
                    }
                    if (list.Count == 0) ClearEmptyBoatItemsCache(localItems);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ItemSync] role=Client failed to clear stale cached items: " + e.Message);
            }
            return removed;
        }

        private void DestroyClientEntry(ItemEntry e, int instanceId)
        {
            var item = e.Item;
            if (item != null) ItemComponents.RemoveBindings(item);
            _registry.Remove(e.NetId);
            _items.Remove(e);
            if (e.InHeldEntries) { e.InHeldEntries = false; RemoveHeldEntrySwapBack(e); }
            if (e.InInstrumentEntries) { e.InInstrumentEntries = false; RemoveInstrumentEntrySwapBack(e); }
            _byInstanceId.Remove(instanceId);
            if (instanceId > 0) _deferredAcceptedRequests.RemoveForItem(instanceId);
            InvalidateLooseCache();
            if (instanceId > 0) ModApi.ModApiRuntime.NotifyItemDespawned((uint)instanceId);
            if (item != null)
            {
                if (item.held != null && item.held.GetHeldItem() == item)
                {
                    try
                    {
                        using (InteractionContext.Begin(InteractionSource.RemoteApply))
                            item.held.DropItem();
                    }
                    catch { }
                }
                _destroyingItems.Add(item);
                _byItem.Remove(item);
                _localHeld.Remove(item);
                _pendingPickupReassert.Remove(item);
                _authoredIdentity.Remove(item);
                _authoredPersonalCartPorts.Remove(item);
                _baselineItems.Remove(item);
                _hiddenVisuals.Remove(item);
                _pendingBeltWithdrawals.Remove(item);
                _droppedBeforeBind.Remove(item);
                _solidCargo.Remove(item);
                _puppetAwaitingStart.Remove(item);
                CancelPendingDynamic(item);
                if (_pendingHeldItem == item) _pendingHeldItem = null;
                DetachFromContainersBeforeDestroy(item);
                // Like vanilla DestroyItem: a destroyed prefab left in SaveLoadManager.currentPrefabs makes
                // BoatLocalItems.CacheCurrentItems throw on it every frame once we leave its boat or house.
                try { item.GetComponent<SaveablePrefab>()?.Unregister(); }
                catch (Exception ex) { Plugin.Logger.LogWarning("[ItemSync] Despawn unregister id=" + instanceId + ": " + ex.Message); }
                UnityEngine.Object.Destroy(item.gameObject);
            }

        }

        private static readonly FieldInfo CrateUiLocalPosTrackerField =
            typeof(CrateInventoryUI).GetField("localPosTracker", BindingFlags.Instance | BindingFlags.NonPublic);

        private void DetachFromContainersBeforeDestroy(ShipItem item)
        {
            if (item == null) return;
            if (item is ShipItemCrate selfCrate)
            {
                for (int i = _unsealedCrates.Count - 1; i >= 0; i--)
                    if (_unsealedCrates[i].Crate == null || _unsealedCrates[i].Crate == selfCrate)
                        _unsealedCrates.RemoveAt(i);
                try
                {
                    var sealUi = CrateSealUI.instance;
                    if (sealUi != null && sealUi.currentCrate == selfCrate)
                    {
                        if (sealUi.showingUI) sealUi.HideUI(false);
                        sealUi.currentCrate = null;
                    }
                }
                catch { }
            }

            bool removedFromCrate = false;
            ApplyingCrate = true;
            try
            {
                var selfInv = item.GetComponent<CrateInventory>();
                if (selfInv != null)
                {
                    try
                    {
                        var crateUi = CrateInventoryUI.instance;
                        if (crateUi != null)
                        {
                            if (crateUi.currentCrate == selfInv)
                            {
                                if (crateUi.showingUI) crateUi.HideInventory(false);
                                crateUi.currentCrate = null;
                            }
                            if (CrateUiLocalPosTrackerField?.GetValue(crateUi) is Transform tracker &&
                                tracker != null && tracker.IsChildOf(item.transform))
                                tracker.SetParent(null, false);
                        }
                    }
                    catch { }

                    if (selfInv.containedItems != null && selfInv.containedItems.Count > 0)
                    {
                        var containedSnapshot = new List<ShipItem>(selfInv.containedItems);
                        bool selfCrateReady = item.itemRigidbodyC?.GetBody() != null;
                        foreach (var child in containedSnapshot)
                        {
                            if (child == null)
                            {
                                selfInv.containedItems.Remove(child);
                                continue;
                            }
                            var childIrb = child.GetItemRigidbody();
                            if (selfCrateReady && childIrb?.GetBody() != null)
                            {
                                try
                                {
                                    selfInv.WithdrawItem(child);
                                    if (_byItem.TryGetValue(child, out var childEntry)) ReleaseNativeContainerReplica(childEntry);
                                    else SetRootCollider(child, true);
                                    continue;
                                }
                                catch { }
                            }
                            selfInv.containedItems.Remove(child);
                            var childSv = child.GetComponent<SaveablePrefab>();
                            if (childSv != null) childSv.currentCrateId = 0;
                            if (childIrb != null)
                            {
                                childIrb.attached = false;
                                childIrb.disableCol = false;
                                childIrb.inStove = false;
                                try { childIrb.UpdateMass(); } catch { }
                            }
                            child.transform.localScale = Vector3.one;
                            child.gameObject.layer = 2;
                            foreach (var t in child.GetComponentsInChildren<Transform>(true))
                                if (t != null) t.gameObject.layer = 2;
                            if (_byItem.TryGetValue(child, out var fallbackChildEntry)) ReleaseNativeContainerReplica(fallbackChildEntry);
                            else SetRootCollider(child, true);
                        }
                    }
                }

                var childItems = item.GetComponentsInChildren<ShipItem>(true);
                if (childItems != null)
                {
                    Transform worldRoot = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null;
                    foreach (var child in childItems)
                    {
                        if (child == null || ReferenceEquals(child, item)) continue;
                        try { ItemComponents.RemoveBindings(child); } catch { }
                        var childProxy = child.GetItemRigidbody();
                        if (childProxy != null)
                        {
                            childProxy.inStove = false;
                            if (!childProxy.gameObject.activeSelf) childProxy.gameObject.SetActive(true);
                        }
                        SetRootCollider(child, true);
                        child.forceDisableRedOutline = false;
                        Transform fallbackParent = child.currentActualBoat != null ? child.currentActualBoat : worldRoot;
                        if (fallbackParent != null)
                            child.transform.SetParent(fallbackParent, true);
                        else
                            child.transform.SetParent(null, true);
                    }
                }

                var sv = item.GetComponent<SaveablePrefab>();
                if (sv != null && sv.currentCrateId != 0 &&
                    _byInstanceId.TryGetValue(sv.currentCrateId, out var crateEntry) &&
                    crateEntry?.Item != null)
                {
                    var byIdInv = crateEntry.Item.GetComponent<CrateInventory>();
                    if (byIdInv?.containedItems != null && byIdInv.containedItems.Remove(item))
                    {
                        removedFromCrate = true;
                        try { crateEntry.Item.itemRigidbodyC?.UpdateMass(); } catch { }
                    }
                }
                foreach (var inv in CrateInventories())
                {
                    if (inv?.containedItems == null || !inv.containedItems.Remove(item)) continue;
                    removedFromCrate = true;
                    try { inv.GetComponent<ShipItem>()?.itemRigidbodyC?.UpdateMass(); } catch { }
                }
                foreach (var inv in UnityEngine.Object.FindObjectsOfType<CrateInventory>())
                {
                    if (inv?.containedItems == null || !inv.containedItems.Remove(item)) continue;
                    removedFromCrate = true;
                    try { inv.GetComponent<ShipItem>()?.itemRigidbodyC?.UpdateMass(); } catch { }
                }
                if (sv != null) sv.currentCrateId = 0;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] DetachFromContainers crate: " + ex.Message);
            }
            finally { ApplyingCrate = false; }
            if (removedFromCrate) RefreshCrateWindow();

            bool removedFromCargo = false;
            ApplyingCargo = true;
            try
            {
                var carriers = CargoCarrier.carriers;
                if (carriers != null)
                    foreach (var carrier in carriers)
                        if (carrier?.cargo != null && carrier.cargo.Remove(item))
                            removedFromCargo = true;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] DetachFromContainers cargo: " + ex.Message);
            }
            finally { ApplyingCargo = false; }
            if (removedFromCargo)
            {
                try
                {
                    var cargoUi = CargoStorageUI.instance;
                    if (cargoUi != null && cargoUi.UIParent != null && cargoUi.UIParent.activeSelf &&
                        cargoUi.currentCarrier != null)
                        cargoUi.ChangePage(0);
                }
                catch { }
            }

            try
            {
                if (LocalHand(item))
                {
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                        ReleaseHeldFromPointer(item.held, item);
                }
                else if (item.held != null)
                {
                    item.held = null;
                }
            }
            catch { }

            DisconnectHangable(item);
            if (item is ShipItemLampHook lampHook)
            {
                try
                {
                    var hookIrb = lampHook.GetItemRigidbody();
                    var joint = hookIrb != null ? hookIrb.GetComponent<ConfigurableJoint>() : null;
                    var hung = joint != null && joint.connectedBody != null
                        ? joint.connectedBody.GetComponent<ItemRigidbody>()?.GetShipItem()
                        : null;
                    if (hung != null) DisconnectHangable(hung);
                    if (hookIrb != null && hookIrb.GetComponent<ConfigurableJoint>() != null)
                        lampHook.RemoveJoint();
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogWarning("[ItemSync] DetachFromContainers lamp hook: " + ex.Message);
                }
            }

            try
            {
                var cookTriggers = item.GetComponentsInChildren<StoveCookTrigger>(true);
                if (cookTriggers != null)
                {
                    foreach (var trigger in cookTriggers)
                    {
                        if (trigger?.currentFood == null) continue;
                        try { trigger.currentFood.TakeOutOfCooker(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] DetachFromContainers cook triggers: " + ex.Message);
            }

            EnsureWorldParentState(item);
        }

        internal void RefreshNow() => RefreshItems(force: true);

        private void RefreshItems(float dt)
        {
            _refreshTimer += dt;
            if (_refreshTimer < 2f && _items.Count > 0) return;
            _refreshTimer = 0f;
            RefreshItems(force: true);
        }

        /// <summary>Collections of one <see cref="RefreshItems(bool)"/> pass, kept between passes so a pass
        /// allocates nothing new. A nested pass (a broadcast inside the pass calling back) gets its own.</summary>
        private sealed class RefreshBuffers
        {
            public readonly Dictionary<int, ItemEntry> Prev = new Dictionary<int, ItemEntry>();
            public readonly Dictionary<int, ShipItem> Alive = new Dictionary<int, ShipItem>();
            public readonly List<OrderedItem> Ordered = new List<OrderedItem>();
            public readonly List<ItemEntry> NewlyAdded = new List<ItemEntry>();
            public readonly List<ShipItem> Scene = new List<ShipItem>();
            public readonly List<ShipItem> Stale = new List<ShipItem>();

            public void Clear() { Prev.Clear(); Alive.Clear(); Ordered.Clear(); NewlyAdded.Clear(); Scene.Clear(); Stale.Clear(); }
        }

        /// <summary>An item of the pass with its save identity read once.</summary>
        private struct OrderedItem
        {
            public ShipItem Item;
            public int InstanceId;
            public int PrefabIndex;
        }

        private readonly RefreshBuffers _refreshBuffers = new RefreshBuffers();
        private int _refreshDepth;

        private void RefreshItems(bool force)
        {
            var buffers = _refreshDepth == 0 ? _refreshBuffers : new RefreshBuffers();
            buffers.Clear();
            _refreshDepth++;
            try { RefreshItems(buffers); }
            finally { _refreshDepth--; buffers.Clear(); }
        }

        private static void PruneDestroyedKeys<TValue>(Dictionary<ShipItem, TValue> map)
        {
            if (map.Count == 0) return;
            List<ShipItem> dead = null;
            foreach (var key in map.Keys)
                if (key == null) (dead ?? (dead = new List<ShipItem>())).Add(key);
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) map.Remove(dead[i]);
        }

        private void RefreshItems(RefreshBuffers buffers)
        {
            // Previously-known entries (carry live ShipItem refs; a destroyed item reads Unity-null).
            var prev = buffers.Prev;
            foreach (var kv in _byInstanceId) prev.Add(kv.Key, kv.Value);
            _pendingClientItems.Prune(item => item != null);
            _destroyingItems.RemoveWhere(IsNullShipItem);
            if (_debugSpawnItems.Count > 0) _debugSpawnItems.RemoveWhere(IsNullShipItem);
            if (_baselineItems.Count > 0) _baselineItems.RemoveWhere(IsNullShipItem);
            if (_hostHeldFromBelt.Count > 0) _hostHeldFromBelt.RemoveWhere(IsNullShipItem);
            if (_pendingBeltWithdrawals.Count > 0) _pendingBeltWithdrawals.RemoveWhere(IsNullShipItem);
            if (_droppedBeforeBind.Count > 0) _droppedBeforeBind.RemoveWhere(IsNullShipItem);
            PruneDestroyedKeys(_localHeld);
            PruneDestroyedKeys(_authoredIdentity);
            PruneDestroyedKeys(_authoredPersonalCartPorts);
            PruneDestroyedKeys(_hiddenVisuals);

            // Alive set = previously-known still-alive (covers items that went temporarily inactive,
            // e.g. inside a crate, which FindObjectsOfType skips) + everything found this scan.
            var alive = buffers.Alive;
            foreach (var kv in prev)
                if (kv.Value.Item != null && !_destroyingItems.Contains(kv.Value.Item) && HasStableIdentity(kv.Value.Item)) alive[kv.Key] = kv.Value.Item;   // Unity-null filters destroyed
            bool isLeader = SessionGateway.IsBubbleLeader();
            bool isMember = SessionGateway.IsBubbleMember();
            ShipItemRegistry.Snapshot(buffers.Scene);
            foreach (var item in buffers.Scene)
            {
                if (item == null || _destroyingItems.Contains(item) || _unpublishedNativeWood?.Contains(item) == true ||
                    ItemOperationCapture.IsProvisionalChopProduct(item)) continue;
                var saveable = item.GetComponent<SaveablePrefab>();
                // 0.41.1 registers floating finds during spawn. Older or modded spawners can still leave them without an id.
                if (isLeader && item.sold && saveable != null && saveable.prefabIndex > 0 &&
                    saveable.instanceId == 0 && FarLodFlag?.GetValue(item) is true && !InPersonalInventory(item))
                    saveable.RegisterToSave();
                if (!HasStableIdentity(item, saveable)) continue;
                int id = saveable.instanceId;
                bool tombstoned = isLeader && _tombstones.Contains(id);
                ShipItem other = null;
                bool hasOther = isLeader && alive.TryGetValue(id, out other) && other != item;
                if (tombstoned || hasOther)
                {
                    if (IsOnForeignDedicatedBoat(item))
                    {
                        // Never mint a fresh shared ID for a stale or colliding replica cached on a foreign boat.
                        if (IsStaleForeignCopy(item, id))
                        {
                            _destroyingItems.Add(item);
                            buffers.Stale.Add(item);
                            if (alive.TryGetValue(id, out var tracked) && ReferenceEquals(tracked, item)) alive.Remove(id);
                        }
                        continue;
                    }
                    if (!tombstoned && hasOther && IsOnForeignDedicatedBoat(other))
                    {
                        // A simulated-bubble item keeps the real shared ID over a stale foreign-boat cache copy.
                        alive[id] = item;
                        continue;
                    }
                    do { id = UnityEngine.Random.Range(1, int.MaxValue); }
                    while (_tombstones.Contains(id) || alive.ContainsKey(id) || prev.ContainsKey(id));
                    saveable.instanceId = id;
                    // A new id is a new shared item (it came back from the host's belt): the client
                    // that once authored this object no longer waits for it, and a spawn still naming
                    // that client's request would never be created there.
                    _authoredIdentity.Remove(item);
                    _authoredPersonalCartPorts.Remove(item);
                }
                alive[id] = item;
            }

            // Establish the baseline once the local item set stops growing (save load finished).
            // Before that we never broadcast spawn/despawn or create copies — both peers are still
            // loading the same save and any "new" item is just a late-loaded shared one.
            if (alive.Count != _baselineCount)
            {
                _baselineCount = alive.Count;
                _baselineChangedAt = Time.unscaledTime;
            }
            bool awaitingWorldSync = Runtime.CoopBehaviour.Instance?.ClientAwaitingWorldSync == true;
            if (!_baselineReady && (awaitingWorldSync || !GameState.playing || GameState.currentlyLoading))
                _baselineChangedAt = Time.unscaledTime;
            if (!_baselineReady && !awaitingWorldSync && ItemBaseline.Ready(GameState.playing, GameState.currentlyLoading,
                _baselineCount, Time.unscaledTime - _baselineChangedAt, SettleSeconds))
            {
                _baselineReady = true;
                foreach (var item in alive.Values)
                    if (!_pendingClientItems.Contains(item) && !IsOperationCreated(item) &&
                        NativeFreightBaseline.Includes(true, MissionSync.Instance?.FreightFor(item) ?? Guid.Empty))
                        _baselineItems.Add(item);
                // Client just finished loading its own world — ask the host for its full item set so we
                // can match/remap our copies to host ids (and spawn whatever we're missing).
                if (isMember) SendReadyPing();
            }

            // A scene diff is evidence about the local replica, not the world's
            // lifecycle. Only an observed native/Classic game action retires an ID.
            if (_baselineReady && (isLeader || isMember))
                foreach (var kv in prev)
                    if (!alive.ContainsKey(kv.Key)) ObserveItemLeavingRegistry(kv.Value, isLeader);

            // Ordered by instance id: the index is the item's address in messages. The ids are read
            // once per item here, not on every comparison.
            var ordered = buffers.Ordered;
            int lastId = 0;
            bool ascending = true;
            foreach (var item in alive.Values)
            {
                var s = item.GetComponent<SaveablePrefab>();
                int id = s != null ? s.instanceId : 0;
                // Do not assume dictionary ordering. Only strictly increasing positive ids
                // can skip the full comparator (including its tie and zero-id handling).
                if (id <= lastId) ascending = false;
                lastId = id;
                ordered.Add(new OrderedItem { Item = item, InstanceId = id, PrefabIndex = s != null ? s.prefabIndex : 0 });
            }
            if (!ascending) ordered.Sort(CompareOrdered);

            InvalidateLooseCache();
            for (int i = 0; i < _heldEntries.Count; i++) _heldEntries[i].InHeldEntries = false;
            _heldEntries.Clear();
            for (int i = 0; i < _instrumentEntries.Count; i++) _instrumentEntries[i].InInstrumentEntries = false;
            _instrumentEntries.Clear();
            _items.Clear();
            _byItem.Clear();
            _byInstanceId.Clear();

            var newlyAdded = buffers.NewlyAdded;
            for (int i = 0; i < ordered.Count && i <= ushort.MaxValue; i++)
            {
                var item = ordered[i].Item;
                int instanceId = ordered[i].InstanceId;
                int prefabIndex = ordered[i].PrefabIndex;
                prev.TryGetValue(instanceId, out var e);
                bool isNew = e == null;
                bool materialized = isNew || !ReferenceEquals(e.Item, item);
                if (isNew) e = NewItemEntry(item, instanceId, prefabIndex);
                if (materialized || e.PrefabIndex != prefabIndex) e.ConfirmedRodWearRevision = 0;
                e.Index = (ushort)i;
                e.InstanceId = instanceId;
                e.PrefabIndex = prefabIndex;
                bool restoredLegacyCargo = materialized && BindMaterializedLegacy(e, item);
                if (e.Item != item)
                {
                    e.ReleasedCargoRevision = 0;
                    e.FuelResolved = false;
                    e.ComponentsResolved = false;
                    e.Saveable = null;
                    e.Food = null;
                    e.Cook = null;
                    e.Fuel = null;
                    e.CrateInv = null;
                    e.Mug = null;
                    e.Light = null;
                    e.Floater = null;
                    e.NetBoatIndex = BoatLocator.NoBoat;
                    e.NetBoat = null;
                    e.NetBoatEpoch = -1;
                    e.FloaterResolved = false;
                    e.LampResolved = false;
                    e.CargoResolved = false;
                    e.PuppetApplied = false;
                    e.PuppetSettled = false;
                    e.AppliedRemoteState = null;
                    e.RemotePose = null;
                    ResetItemPose(e);
                }
                if (isNew || e.Item != item) e.IsInstrument = HasInstrument(item);
                if (!ReferenceEquals(e.Item, item))
                {
                    e.Disappearance = ItemDisappearance.Unknown;
                    e.HasEvictionPosition = false;
                }
                e.Item = item;
                if (_projectionLosses.Count != 0) _projectionLosses.Remove(instanceId);
                if (e.HolderNetId != 0 && !e.InHeldEntries) { e.InHeldEntries = true; _heldEntries.Add(e); }
                if (e.IsInstrument && !e.InInstrumentEntries) { e.InInstrumentEntries = true; _instrumentEntries.Add(e); }
                if (isLeader && _authoredIdentity.TryGetValue(item, out var author))
                { e.AuthorRequester = author.Key; e.AuthorRequestId = author.Value; }
                e.Net.InterpDelayMs = InterpDelayMs;
                _items.Add(e);
                _byItem[item] = e;
                _byInstanceId[instanceId] = e;
                MissionSync.Instance?.ProtectNativeFreight(item, KnownServerItem(instanceId), _tombstones.Contains(instanceId));
                // Ownership/journal may have arrived while this object was still a cached boat item.
                // Don't erase a newly authored vanilla good before its native spawn is published.
                if (materialized && SessionGateway.IsDedicatedActive &&
                    (restoredLegacyCargo || ItemOwnership.HasMissionAttribution(instanceId)))
                    RefreshMissionBinding(instanceId);
                _registry.RegisterFixed(e.NetId, NetObjKind.Item, NetRegistry.HostAuthority, item);
                if (isNew)
                {
                    if (instanceId > 0 && item != null)
                        ModApi.ModApiRuntime.NotifyItemRegistered((uint)instanceId, e.PrefabIndex, item.gameObject);
                    if ((isLeader || isMember && MissionSync.Instance?.HasUnpublishedFreight(item) == true) &&
                        _baselineReady && !InPersonalInventory(item)) newlyAdded.Add(e);
                    else if (isMember && _baselineReady && _debugSpawnItems.Contains(item) && !InPersonalInventory(item))
                    {
                        _debugSpawnItems.Remove(item);
                        newlyAdded.Add(e);
                    }
                    if (isMember) _nextPendingStateRetry = 0f;
                }
                else if ((isMember || isLeader) && _baselineReady && MissionSync.Instance?.HasUnpublishedFreight(item) == true &&
                    !KnownServerItem(e.InstanceId) && !_tombstones.Contains(e.InstanceId) && !InPersonalInventory(item))
                    newlyAdded.Add(e);
                else if (isMember && _baselineReady && _debugSpawnItems.Contains(item) && !InPersonalInventory(item))
                {
                    // The item was first seen while the baseline was still settling; publish it now.
                    _debugSpawnItems.Remove(item);
                    newlyAdded.Add(e);
                }
            }

            if (buffers.Stale.Count != 0) RemoveStaleForeignCopies(buffers.Stale);

            // Host: items that appeared after load (caught fish, cooked food, crate contents) -> spawn.
            // Publish containers before items inside them so the server's CanPlaceInCrate
            // never rejects a freshly unsealed item arriving ahead of its parent crate.
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var e in newlyAdded)
                {
                    bool inCrate = e.Item != null && CrateIdOf(e.Item) > 0;
                    if ((pass == 0) == inCrate) continue;
                    bool known = KnownServerItem(e.InstanceId);
                    if (!known && e.HasHostSentSpawn) continue;
                    if (known && IsInLocalCargoCart(e.Item)) continue;
                    if (e.Item != null && e.HolderNetId == 0 && !LocalHand(e.Item) && e.Item.currentActualBoat == null)
                        e.HostMovingUntil = Mathf.Max(e.HostMovingUntil, Time.time + 0.75f);
                    // Cached replicas may need advertising to peers, but their old
                    // pose must never overwrite a server-owned row as a new spawn.
                    if (CanPublishPassiveSpawn(e) && !_restoringItems.ContainsKey(e.InstanceId))
                    {
                        if (!BroadcastSpawn(e, snapshot: known) && !known && !e.HasHostSentSpawn &&
                            !_blockedDeckSpawns.ContainsKey(e.InstanceId) &&
                            !PlacementPending(e) && !IsBeltProjectionPending(e.InstanceId) &&
                            !IsOnForeignDedicatedBoat(e.Item))
                            QueueAuthorSpawnRetry(e);
                    }
                }
            }
        }

        private ItemEntry NewItemEntry(ShipItem item, int instanceId, int prefabIndex)
        {
            var entry = new ItemEntry
            {
                InstanceId = instanceId,
                PrefabIndex = prefabIndex,
                NetId = NetIdFor(instanceId),
                Revision = SessionGateway.IsDedicatedActive ? GetTrackedRevision(instanceId) : 0u,
            };
            if (_localHeld.TryGetValue(item, out var holder)) SetHolder(entry, holder);
            return entry;
        }

        /// <summary>Client: host id of an item the local player carries.</summary>
        public bool TryGetLocallyHeldKey(ShipItem item, out int instanceId, out int prefabIndex)
        {
            instanceId = 0;
            prefabIndex = 0;
            if (!SessionGateway.IsBubbleMember() || item == null) return false;
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(item, out var e) || e.HolderNetId != SessionGateway.LocalNetId()) return false;
            if (!_hostIds.Contains(e.InstanceId)) return false;
            instanceId = e.InstanceId;
            prefabIndex = e.PrefabIndex;
            return true;
        }

        /// <summary>Host: find own item by id, null if gone.</summary>
        public ShipItem HostFindItem(int instanceId, int prefabIndex)
        {
            if (!SessionGateway.IsBubbleLeader()) return null;
            if (_restoringItems.ContainsKey(instanceId)) { _nextRestoreCheck = 0f; FlushRestoredItems(); }
            RefreshItems(force: true);
            var e = HostLookup(instanceId, prefabIndex);
            return e != null ? e.Item : null;
        }
        internal bool TryDedicatedLeaderHandInIdentity(ShipItem item, out int id, out int prefab, out bool remoteHolder)
        {
            id = prefab = 0;
            remoteHolder = false;
            if (item == null || !SessionGateway.IsDedicatedPlaying || !SessionGateway.IsBubbleLeader()) return false;
            RefreshItems(force: false);
            if (!_byItem.TryGetValue(item, out var entry) || entry.InstanceId <= 0) return false;
            remoteHolder = entry.HolderNetId != 0 && entry.HolderNetId != SessionGateway.LocalNetId();
            if (remoteHolder) return false;
            id = entry.InstanceId;
            prefab = entry.PrefabIndex;
            return true;
        }

        internal bool TryReleasedCargoWitness(ShipItem item, int port, out MissionDeliverMsg witness)
        {
            witness = null;
            if (item == null || !SessionGateway.IsDedicatedPlaying || !SessionGateway.IsBubbleLeader() ||
                !_byItem.TryGetValue(item, out var e) || e.Item != item || e.HolderNetId != 0 ||
                e.InventorySlot >= 0 || e.AckRequester == 0 || e.AckRequest == 0 ||
                e.ReleasedCargoRevision == 0 || e.ReleasedCargoRevision != e.Revision ||
                Time.realtimeSinceStartup >= e.ReleasedCargoUntil || !IsCurrentItemEntry(e) || DeckAuthorityHeld(e) ||
                LocalHand(item) || item.nailed || IsProxyAttached(item)) return false;
            witness = new MissionDeliverMsg { InstanceId = e.InstanceId, PrefabIndex = e.PrefabIndex, PortIndex = port,
                ReleaseActor = e.AckRequester, RequestId = e.AckRequest, ReleaseRevision = e.Revision };
            return true;
        }

        internal bool TrySharedIdentity(ShipItem item, out int id, out int prefab)
        {
            id = prefab = 0;
            if (!_byItem.TryGetValue(item, out var entry)) return false;
            if (SessionGateway.IsBubbleMember() && !_hostIds.Contains(entry.InstanceId)) return false;
            id = entry.InstanceId; prefab = entry.PrefabIndex; return true;
        }
        internal ShipItem FindSharedItem(int id, int prefab)
        {
            if (SessionGateway.IsBubbleMember() && !_hostIds.Contains(id)) return null;
            return HostLookup(id, prefab)?.Item;
        }
        internal void CollectSharedMaps(List<MapChart> into)
        {
            into.Clear();
            for (int i = 0; i < _items.Count; i++)
            {
                var entry = _items[i];
                if (entry.Item is ShipItemFoldable foldable && foldable.mapChart != null &&
                    (SessionGateway.IsBubbleLeader() || _hostIds.Contains(entry.InstanceId)))
                    into.Add(foldable.mapChart);
            }
        }

        /// <summary>Host: rescan on the next Tick (Destroy is deferred to end of frame).</summary>
        public void HostRefreshNextTick()
        {
            if (SessionGateway.IsBubbleLeader()) _refreshTimer = 2f;
        }

        /// <summary>Host: look up one of its own items by id (host is the id authority — no matching).</summary>
        private ItemEntry HostLookup(int instanceId, int prefabIndex)
        {
            if (instanceId <= 0 || prefabIndex <= 0) return null;
            if (_byInstanceId.TryGetValue(instanceId, out var e) && e.PrefabIndex == prefabIndex) return e;
            return null;
        }

        private static ShipItem FindLiveItem(int instanceId, int prefabIndex)
        {
            if (instanceId <= 0 || prefabIndex <= 0) return null;
            foreach (var item in ShipItemRegistry.Active())
            {
                if (item == null) continue;
                var saveable = item.GetComponent<SaveablePrefab>();
                if (saveable != null && saveable.instanceId == instanceId && saveable.prefabIndex == prefabIndex)
                    return item;
            }
            return null;
        }

        /// <summary>
        /// Client: resolve a host item id to a local entry. If we already track it, return it. Otherwise
        /// (once our own world has loaded) match it to one of our still-loaded items by prefab + position
        /// and adopt the host's id (RemapLocalItem); if there's no local candidate, spawn it. This is the
        /// host-authoritative identity bridge — no destroy, and only genuinely-missing items are created.
        /// </summary>
        private ItemEntry ResolveClient(int instanceId, int prefabIndex, CoordFrame frame, ushort boatIndex,
                                         Vector3 wirePos, float amount, float health, bool sold, bool nailed,
                                         bool allowSpawn, uint authorRequestId = 0, bool baseline = false,
                                         SpawnObjectMsg projectionSpawn = null, bool confirmedGrant = false)
        {
            if (instanceId <= 0 || prefabIndex <= 0 || _tombstones.Contains(instanceId)) return null;
            bool shared = _hostIds.Contains(instanceId);
            if (shared && _byInstanceId.TryGetValue(instanceId, out var known))
            {
                if (known.PrefabIndex != prefabIndex)
                {
                    Plugin.Logger.LogWarning("[ItemSync] id=" + instanceId + " prefab mismatch local=" +
                                             known.PrefabIndex + ", wire=" + prefabIndex);
                    return null;
                }
                return known;
            }

            if (!_baselineReady) return null;   // wait until our own save items are loaded

            bool lostProjection = _projectionLosses.TryGet(instanceId, out var loss);
            if (allowSpawn && lostProjection && !MayRecreateLostProjection(instanceId, prefabIndex, loss, projectionSpawn)) return null;
            if (_saveIdentity.Contains(instanceId, prefabIndex) &&
                !_pendingDedicatedBootstrapSpawns.TryGet(instanceId, out _) && !lostProjection)
            {
                if (!_byInstanceId.TryGetValue(instanceId, out var saved) || saved.PrefabIndex != prefabIndex ||
                    saved.Item == null || _pendingClientItems.Contains(saved.Item) || IsOperationCreated(saved.Item)) return null;
                if (!ItemComponents.SaveLoaded(saved.Item)) return null;
                _baselineItems.Remove(saved.Item);
                RecordHostSharedId(instanceId);
                return saved;
            }

            uint myNetId = SessionGateway.LocalNetId();
            var pending = _pendingClientItems.Resolve(myNetId, myNetId, authorRequestId, prefabIndex, instanceId);
            if (pending != null)
            {
                bool wasPendingHeld = pending == _pendingHeldItem;
                bool wasBeltWithdrawal = _pendingBeltWithdrawals.Contains(pending);
                bool wasDroppedBeforeBind = _droppedBeforeBind.Contains(pending);

                if (InPersonalInventory(pending))
                {
                    // Re-belted before host SpawnObject arrived: immediately claim/consume the new host id
                    // so the local belt item survives without spawning a shared duplicate.
                    if (wasPendingHeld) _pendingHeldItem = null;
                    _pendingPickupReassert.Remove(pending);
                    _pendingBeltWithdrawals.Remove(pending);
                    _droppedBeforeBind.Remove(pending);
                    RemapLocalItem(pending, instanceId);
                    _pendingClientItems.Bind(authorRequestId, instanceId);
                    if (SessionGateway.IsDedicatedPlaying || IsServerBeltIdentity(instanceId))
                    {
                        _serverBeltIds.Add(instanceId);
                        RecordHostSharedId(instanceId);
                        var boundBelt = BindClientSpawn(pending, instanceId, prefabIndex);
                        if (boundBelt != null)
                        {
                            SendRequest(boundBelt, ItemAction.Pickup, reliable: true);
                            ClaimItemToBelt(pending, PersonalInventorySlotOf(pending));
                        }
                        return boundBelt;
                    }
                    _hostIds.Remove(instanceId);
                    _lastKnownSharedIds.Remove(instanceId);
                    _localClaimed.Add(instanceId);
                    _localHeld.Remove(pending);
                    SessionGateway.Send(new ItemRequestMsg { Action = ItemAction.Consume, InstanceId = instanceId, PrefabIndex = prefabIndex },
                                   LiteNetLib.DeliveryMethod.ReliableOrdered);
                    Remember("out claim->belt (re-belted before bind) id=" + instanceId);
                    return null;
                }

                bool oldIdCollision = _byInstanceId.TryGetValue(InstanceIdOf(pending), out var previous) && previous.Item != pending;
                RemapLocalItem(pending, instanceId);
                RecordHostSharedId(instanceId);
                var fr = BindClientSpawn(pending, instanceId, prefabIndex, allowIncremental: !oldIdCollision);
                if (fr != null && fr.Item == pending) _pendingClientItems.Bind(authorRequestId, instanceId);
                if (fr != null && fr.Item != null)
                {
                    if (wasPendingHeld) _pendingHeldItem = null;
                    _pendingPickupReassert.Remove(pending);
                    _pendingBeltWithdrawals.Remove(pending);
                    _droppedBeforeBind.Remove(pending);
                    if (LocalHand(pending))
                    {
                        SetHolder(fr, myNetId);
                        _localHeld[fr.Item] = myNetId;
                        SetPuppet(fr.Item, true);
                        SendRequest(fr, ItemAction.Pickup, reliable: true);
                        if (wasBeltWithdrawal)
                            SendRequest(fr, ItemAction.State, reliable: true);
                    }
                    else if (wasDroppedBeforeBind || wasPendingHeld)
                    {
                        _localHeld.Remove(fr.Item);
                        fr.InventorySlot = -1;
                        if (wasBeltWithdrawal)
                            SendRequest(fr, ItemAction.State, reliable: true);
                        // It was put into a crate before the host knew it: the host has not heard of that yet.
                        if (InCrate(fr.Item)) SendRequest(fr, ItemAction.Crate, reliable: true);
                        bool placedAttach = IsProxyAttached(fr.Item);
                        if (placedAttach) MoveItemToProxy(fr.Item);
                        if (LocalPlayerBoat(resolveNow: true) == null)
                            EnsureWorldParentState(fr.Item);
                        if (placedAttach) SetProxyAttached(fr.Item, true);
                        var dropMsg = BuildRequest(fr, ItemAction.Drop, _clock.ServerTick);
                        dropMsg.Attached = placedAttach;
                        if (placedAttach) dropMsg.Vel = Vector3.zero;
                        SessionGateway.Send(dropMsg, LiteNetLib.DeliveryMethod.ReliableOrdered);
                        SetHolder(fr, myNetId);  // keep ApplyRemote off until the host sends the free state
                        ResetItemPose(fr);
                        SetPuppet(fr.Item, true);
                        Remember("out drop (before bind) #" + fr.Index + " '" + fr.Item.name + "'");
                    }
                }
                return fr;
            }

            // Our own request: wait for the item it created, but only while that request and its item
            // still exist here. A request we no longer hold (an older author mark) or whose item is
            // gone leaves an ordinary host item, created below like any other.
            if (authorRequestId != 0 && _pendingClientItems.Awaits(authorRequestId, item => item != null)) return null;

            // A local item already carries this host id and prefab: we joined from a loaded world (a
            // rejoin without going through the main menu), where our copies kept the ids the host gave
            // them last time. Take it as the host's item instead of spawning a second one beside it.
            if (_byInstanceId.TryGetValue(instanceId, out var same) && same.PrefabIndex == prefabIndex &&
                same.Item != null && !_pendingClientItems.Contains(same.Item) && !IsOperationCreated(same.Item))
            {
                _baselineItems.Remove(same.Item);
                RecordHostSharedId(instanceId);
                return same;
            }

            // No local match. Only spawn for FREE items (allowSpawn): a held item's pose is the holder's
            // hand, so position matching can't work — defer; once it's dropped we match/spawn at rest.
            if (!allowSpawn) return null;

            // The host's copy is the one we create now; a copy of the same id waiting in a far boat's
            // or house's cache would otherwise load beside it later.
            RemoveCachedLocalItem(instanceId);
            var rotation = PublicHandSnapshot.IsSnapshot(projectionSpawn) ? projectionSpawn.Rot : Quaternion.identity;
            var spawned = SpawnClientItem(instanceId, prefabIndex, frame, boatIndex, wirePos,
                                          rotation, amount, health, sold, nailed);
            if (spawned == null) return null;
            RecordHostSharedId(instanceId);
            var bound = BindClientSpawn(spawned, instanceId, prefabIndex, confirmedGrant: confirmedGrant);
            return bound != null && bound.PrefabIndex == prefabIndex ? bound : null;
        }

        private ItemEntry BindClientSpawn(ShipItem item, int id, int prefab, bool allowIncremental = true, bool confirmedGrant = false)
        {
            // Bind the identity now so the next packet can reference it. The batch only delays
            // sorting the local index, which does not identify the item on the wire.
            if ((_receivingClientLifecycle || confirmedGrant) && allowIncremental && _items.Count <= ushort.MaxValue &&
                item.gameObject.activeInHierarchy && !_destroyingItems.Contains(item) &&
                !_byInstanceId.ContainsKey(id) && !_byItem.ContainsKey(item))
            {
                var save = item.GetComponent<SaveablePrefab>();
                if (HasStableIdentity(item, save) && save.instanceId == id && save.prefabIndex == prefab)
                {
                    var entry = NewItemEntry(item, id, prefab);
                    entry.Item = item;
                    bool restoredLegacyCargo = BindMaterializedLegacy(entry, item);
                    entry.Index = (ushort)_items.Count;
                    entry.Net.InterpDelayMs = InterpDelayMs;
                    _items.Add(entry);
                    entry.IsInstrument = HasInstrument(item);
                    if (entry.HolderNetId != 0 && !entry.InHeldEntries) { entry.InHeldEntries = true; _heldEntries.Add(entry); }
                    if (entry.IsInstrument && !entry.InInstrumentEntries) { entry.InInstrumentEntries = true; _instrumentEntries.Add(entry); }
                    InvalidateLooseCache();
                    _byItem.Add(item, entry);
                    _byInstanceId.Add(id, entry);
                    if (SessionGateway.IsDedicatedActive &&
                        (restoredLegacyCargo || ItemOwnership.HasMissionAttribution(id)))
                        RefreshMissionBinding(id);
                    _registry.RegisterFixed(entry.NetId, NetObjKind.Item, NetRegistry.HostAuthority, item);
                    _nextPendingStateRetry = 0f;
                    _clientIndexDirty = true;
                    return entry;
                }
            }
            RefreshItems(force: true);
            return _byInstanceId.TryGetValue(id, out var found) ? found : null;
        }

        /// <summary>Reassign a live local item's instanceId to the host's, keeping engine dedup/caches sane.</summary>
        private void RemapLocalItem(ShipItem local, int hostId)
        {
            var saveable = local != null ? local.GetComponent<SaveablePrefab>() : null;
            if (saveable == null) return;
            ReleaseUnsharedCollision(hostId, local);
            int oldId = saveable.instanceId;
            if (oldId == hostId) return;

            try
            {
                if (SaveablePrefab.existingInstanceIds != null)
                {
                    SaveablePrefab.existingInstanceIds.Remove(oldId);
                    if (!SaveablePrefab.existingInstanceIds.Contains(hostId))
                        SaveablePrefab.existingInstanceIds.Add(hostId);
                }
            }
            catch { }

            RemoveCachedLocalItem(oldId);   // drop stale BoatLocalItems cache entry so streaming won't re-add old id
            saveable.instanceId = hostId;
            RetargetCrateContents(local, oldId, hostId);

            if (_byInstanceId.TryGetValue(oldId, out var old))
            {
                _items.Remove(old);
                if (old.InHeldEntries) { old.InHeldEntries = false; RemoveHeldEntrySwapBack(old); }
                if (old.InInstrumentEntries) { old.InInstrumentEntries = false; RemoveInstrumentEntrySwapBack(old); }
                _byInstanceId.Remove(oldId);
                InvalidateLooseCache();
                if (old.Item != null) _byItem.Remove(old.Item);
                _registry.Remove(old.NetId);
            }
        }

        /// <summary>Contents name their crate by its instanceId (<c>SaveablePrefab.currentCrateId</c>).
        /// When a crate takes the host's id, items already inside still carry the old one, and a
        /// crate action from this client would then name a crate the host does not have.</summary>
        private void RetargetCrateContents(ShipItem crate, int oldId, int newId)
        {
            if (oldId == 0 || oldId == newId) return;
            var inventory = crate != null ? crate.GetComponent<CrateInventory>() : null;
            if (inventory == null) return;
            try
            {
                foreach (var entry in _items)
                {
                    var sv = entry.Item != null ? entry.Item.GetComponent<SaveablePrefab>() : null;
                    if (sv != null && sv.currentCrateId == oldId) sv.currentCrateId = newId;
                }
                if (inventory.containedItems != null)
                    foreach (var item in inventory.containedItems)
                    {
                        var sv = item != null ? item.GetComponent<SaveablePrefab>() : null;
                        if (sv != null && sv.currentCrateId == oldId) sv.currentCrateId = newId;
                    }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] RetargetCrateContents: " + e.Message); }
        }

        private void ReleaseUnsharedCollision(int hostId, ShipItem target)
        {
            if (_hostIds.Contains(hostId) || !_byInstanceId.TryGetValue(hostId, out var collision) || collision.Item == target) return;
            var beltIds = CollectPersonalBeltIds();
            int replacement;
            do { replacement = UnityEngine.Random.Range(1, int.MaxValue); }
            while (_hostIds.Contains(replacement) || _byInstanceId.ContainsKey(replacement) || _tombstones.Contains(replacement) || beltIds.Contains(replacement));
            RemapLocalItem(collision.Item, replacement);
            RefreshItems(force: true);
        }

        private bool IsLeaderManifestReady()
            => _baselineReady && GameState.playing && !GameState.currentlyLoading && !HandoverManifestHeld() &&
               Runtime.CoopBehaviour.Instance?.ClientAwaitingWorldSync != true &&
               (!SessionGateway.IsDedicatedActive || SessionGateway.IsDedicatedPlaying);

        private void QueueDeferredManifest()
        {
            if (SessionGateway.IsDedicatedActive) _pendingDedicatedManifest = true;
        }

        private void FlushDeferredManifests()
        {
            if (!_pendingDedicatedManifest) return;
            if (!SessionGateway.IsBubbleLeader() || !IsLeaderManifestReady()) return;

            RefreshItems(force: true);
            if (!IsLeaderManifestReady()) return;

            _pendingDedicatedManifest = false;
            SendManifest(null, allowDedicatedBroadcast: true);
        }

        /// <summary>Host: send a SpawnObject for every replicated item so a freshly-ready client can match/spawn.</summary>
        private void SendManifest(LiteNetLib.NetPeer peer, bool allowDedicatedBroadcast = false)
        {
            if (!SessionGateway.IsBubbleLeader()) return;
            if (HandoverManifestHeld())
            {
                QueueDeferredManifest();
                return;
            }
            if (peer == null)
            {
                if (!allowDedicatedBroadcast || !SessionGateway.IsDedicatedPlaying) return;
            }
            else if (!allowDedicatedBroadcast && SessionGateway.SenderNetId() == 0)
            {
                return;
            }
            int n = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var e in _items)
                {
                    if (e.Item == null || e.ParkedRemoteHand || e.InventorySlot >= 0 || InPersonalInventory(e.Item) ||
                        IsInLocalCargoCart(e.Item) || _authoredPersonalCartPorts.ContainsKey(e.Item) ||
                        !ShouldReplicate(e.Item)) continue;
                    bool inCrate = CrateIdOf(e.Item) > 0;
                    if ((pass == 0) == inCrate) continue;
                    if (!CanPublishPassiveSpawn(e) || IsOnForeignDedicatedBoat(e.Item)) continue;
                    if (BroadcastSpawn(e, peer, snapshot: true)) n++;
                }
            }
            int tombstonesSent = 0;
            foreach (int deadId in _tombstones)
            {
                if (deadId <= 0 || _serverEvicted.Contains(deadId)) continue;
                var despawn = new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = deadId };
                SessionGateway.Send(despawn, LiteNetLib.DeliveryMethod.ReliableOrdered);
                tombstonesSent++;
            }
            // Manifest end (InstanceId == 0, same sentinel idea as the ready ping): the client now knows
            // the whole host set and drops local items that are not in it.
            var manifestEnd = new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 0 };
            SessionGateway.Send(manifestEnd, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogInfo("[ItemSync] Item manifest sent: " + n + " items, " + tombstonesSent + " tombstones");
        }

        /// <summary>Client: ask the host for the full item set (InstanceId == 0 sentinel) once we're loaded.</summary>
        private void SendReadyPing()
        {
            if (!SessionGateway.IsBubbleMember()) return;
            SessionGateway.Send(new ItemRequestMsg { Action = ItemAction.Pose, InstanceId = 0, PrefabIndex = 0 },
                           LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        private bool IsInLocalCargoCart(ShipItem item)
        {
            if (item == null) return false;
            ShipItem cur = item;
            for (int depth = 0; depth < 8 && cur != null; depth++)
            {
                if (CargoPortOf(cur) >= 0) return true;
                int crateId = CrateIdOf(cur);
                if (crateId <= 0 || !_byInstanceId.TryGetValue(crateId, out var parent) || parent == null ||
                    ReferenceEquals(parent.Item, cur))
                    break;
                cur = parent.Item;
            }
            return false;
        }

        private static bool ShouldReplicate(ShipItem item)
        {
            if (item == null) return false;
            return HasStableIdentity(item);
        }

        private bool IsCurrentItemEntry(ItemEntry entry)
        {
            if (entry == null || entry.Item == null || _destroyingItems.Contains(entry.Item)) return false;
            var saveable = entry.Item.GetComponent<SaveablePrefab>();
            return HasStableIdentity(entry.Item, saveable) &&
                saveable.instanceId == entry.InstanceId && saveable.prefabIndex == entry.PrefabIndex;
        }

        private static bool HasStableIdentity(ShipItem item)
            => item != null && HasStableIdentity(item, item.GetComponent<SaveablePrefab>());

        private static bool HasStableIdentity(ShipItem item, SaveablePrefab saveable)
        {
            // Legacy belts are player-local; a server-backed item keeps its durable identity.
            // Manifests still omit the private belt copy.
            return saveable != null && saveable.instanceId > 0 && saveable.prefabIndex > 0 && item.sold
                   && (!InPersonalInventory(item) || IsServerBeltIdentity(saveable.instanceId));
        }

        private static int CompareOrdered(OrderedItem a, OrderedItem b)
        {
            int ai = a.InstanceId;
            int bi = b.InstanceId;
            if (ai != 0 && bi != 0 && ai != bi) return ai.CompareTo(bi);
            if (ai != bi) return bi.CompareTo(ai);
            return string.CompareOrdinal(BoatLocator.PathOf(a.Item.transform), BoatLocator.PathOf(b.Item.transform));
        }

        internal ShipItemStove FindTrackedStove(int id)
        {
            if (_byInstanceId.TryGetValue(id, out var entry) && entry.Item is ShipItemStove stove &&
                stove != null && stove.gameObject.activeInHierarchy && InstanceIdOf(stove) == id)
                return stove;
            return null;
        }

        private static int InstanceIdOf(ShipItem item)
        {
            var s = item != null ? item.GetComponent<SaveablePrefab>() : null;
            return s != null ? s.instanceId : 0;
        }

        private static int MissionIndexOf(ShipItem item)
        {
            var good = item != null ? item.GetComponent<Good>() : null;
            if (good == null) return -1;
            if (MissionSync.Instance != null)
            {
                int iid = InstanceIdOf(item);
                if (ItemOwnership.TryMissionAttribution(iid, out int savedSlot, out _)) return Math.Max(-1, savedSlot);
            }
            int index = good.GetMissionIndex();
            if (index < 0 || MissionNamesProduct(item, index)) return index;
            // A Good made without IslandMarket.SpawnGood (a mod's purchase, for one) keeps the prefab's
            // serialized slot, usually 0. A slot whose mission carries another product cannot be this
            // item's mission: the item is ordinary stock, here and on every machine it goes to.
            good.RegisterAsMissionless();
            try { item.UpdateLookText(); } catch { }
            return -1;
        }

        /// <summary>False only when the mission in <paramref name="index"/> is known and carries a
        /// different product; an unknown slot is left to the journal (<see cref="ApplyMissionIndex"/>).</summary>
        private static bool MissionNamesProduct(ShipItem item, int index)
        {
            var missions = PlayerMissions.missions;
            var mission = missions != null && index < missions.Length ? missions[index] : null;
            var expected = mission != null && mission.goodPrefab != null ? mission.goodPrefab.GetComponent<SaveablePrefab>() : null;
            var actual = item != null ? item.GetComponent<SaveablePrefab>() : null;
            return expected == null || actual == null || expected.prefabIndex == actual.prefabIndex;
        }

        /// <summary>Client: give a good the mission slot the host's copy has. A Good prefab carries slot 0,
        /// so without this every good created during the session reads as cargo of mission 0.</summary>
        private void ApplyMissionIndex(ShipItem item, int instanceId, int missionIndex, bool advertised = true)
        {
            var good = item != null ? item.GetComponent<Good>() : null;
            if (good == null) return;
            try
            {
                _pendingMissionGoods.Remove(instanceId);
                if (SessionGateway.IsDedicatedActive)
                {
                    _byInstanceId.TryGetValue(instanceId, out var entry);
                    if (entry != null && !ReferenceEquals(entry.Item, item)) entry = null;
                    if (advertised && _legacyDeck.Count != 0) _legacyDeck.Forget(instanceId);
                    var scope = LegacyScope();
                    var hint = entry != null && scope.Matches(entry.LegacyScope) ? entry.LegacyMission : null;
                    var sync = MissionSync.Instance;
                    missionIndex = sync == null ? -1 : sync.ResolveDedicatedMissionSlot(instanceId,
                        advertised ? (int?)missionIndex : null, entry?.PrefabIndex ?? PrefabIndexOf(item), ref hint);
                    if (entry != null)
                    {
                        entry.LegacyScope = scope;
                        entry.LegacyMission = hint;
                        if (hint != null) _hasLegacyMissionHints = true;
                    }
                }
                if (missionIndex < 0)
                {
                    ClearMissionLabel(item, good);
                    return;
                }
                var missions = PlayerMissions.missions;
                var mission = missions != null && missionIndex < missions.Length ? missions[missionIndex] : null;
                if (mission == null)
                {
                    // The journal has not brought this mission yet. ShipItem.UpdateLookText dereferences
                    // the slot, so the good stays plain until the mission is there (same as a vanilla load).
                    ClearMissionLabel(item, good);
                    _pendingMissionGoods[instanceId] = missionIndex;
                    return;
                }
                if (!MissionNamesProduct(item, missionIndex))
                {
                    ClearMissionLabel(item, good);
                    return;
                }
                bool changed = good.GetMissionIndex() != missionIndex;
                if (changed) ItemComponents.Set(good, "missionIndex", missionIndex);
                ItemComponents.Set(good, "dueDay", mission.dueDay);
                if (changed) item.UpdateLookText();
                PostalExpansionCompat.DressParcel(mission, item);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] role=Client mission slot " + missionIndex + " for item id=" +
                                         instanceId + " not applied: " + ex.Message);
            }
        }

        private static void ClearMissionLabel(ShipItem item, Good good)
        {
            if (good.GetMissionIndex() < 0) return;
            good.RegisterAsMissionless();
            item.UpdateLookText();
        }

        internal void RefreshMissionBinding(int id)
        {
            if (_legacyDeck.Count != 0 && ItemOwnership.HasMissionAttribution(id)) _legacyDeck.Forget(id);
            if (!_byInstanceId.TryGetValue(id, out var entry) || entry.Item == null) return;
            ApplyMissionIndex(entry.Item, id, -1, advertised: false);
        }

        internal void RefreshLegacyMissionBindings()
        {
            if (_legacyDeck.Count != 0) _legacyDeck.Refresh(LegacyScope(), LegacyCargoStillBound);
            if (!_hasLegacyMissionHints) return;
            _hasLegacyMissionHints = false; // re-armed by each still-valid legacy hint
            for (int i = 0; i < _items.Count; i++)
                if (_items[i].LegacyMission != null) RefreshMissionBinding(_items[i].InstanceId);
        }

        private void RetryMissionGoods()
        {
            var missions = PlayerMissions.missions;
            if (missions == null) return;
            List<int> ready = null;
            foreach (var pair in _pendingMissionGoods)
            {
                bool gone = !_byInstanceId.TryGetValue(pair.Key, out var e) || e.Item == null;
                if (gone || (pair.Value < missions.Length && missions[pair.Value] != null))
                    (ready ?? (ready = new List<int>())).Add(pair.Key);
            }
            if (ready == null) return;
            foreach (int id in ready)
            {
                int slot = _pendingMissionGoods[id];
                _pendingMissionGoods.Remove(id);
                if (_byInstanceId.TryGetValue(id, out var e) && e.Item != null) ApplyMissionIndex(e.Item, id, slot, advertised: false);
            }
        }

        private static int CrateIdOf(ItemEntry e)
            => e != null && e.Saveable != null ? e.Saveable.currentCrateId : 0;

        private static int CrateIdOf(ShipItem item)
        {
            var s = item != null ? item.GetComponent<SaveablePrefab>() : null;
            return s != null ? s.currentCrateId : 0;
        }

        // GetCurrentInventorySlot() returns portIndex+100 while the item is stored in a port cargo carrier
        // (currentCargoCarrier is private); other inventory slots are < 100. So slot >= 100 → cargo.
        private static int CargoPortOf(ShipItem item)
        {
            ReadInventoryAndCargo(item, out _, out int cargoPort);
            return cargoPort;
        }

        private static int PrefabIndexOf(ShipItem item)
        {
            var s = item != null ? item.GetComponent<SaveablePrefab>() : null;
            return s != null ? s.prefabIndex : 0;
        }

        private static string PoseLabel(CoordFrame frame, ushort boatIndex, Vector3 pos)
        {
            return "frame=" + frame + " boat=" + boatIndex + " pos=" + pos.ToString("F2");
        }

        private ShipItem SpawnClientItem(int instanceId, int prefabIndex, CoordFrame frame, ushort boatIndex,
                                         Vector3 wirePos, Quaternion wireRot, float amount, float health, bool sold, bool nailed)
        {
            try
            {
                if (!_baselineReady) return null;   // don't create until our own save items are loaded
                if (instanceId <= 0 || prefabIndex <= 0) return null;
                if (_hostIds.Contains(instanceId) && _byInstanceId.ContainsKey(instanceId)) return _byInstanceId[instanceId].Item;
                ReleaseUnsharedCollision(instanceId, null);
                var dir = PrefabsDirectory.instance;
                if (dir == null || dir.directory == null || prefabIndex <= 0 || prefabIndex >= dir.directory.Length)
                    return null;
                var prefab = dir.directory[prefabIndex];
                if (prefab == null) return null;

                Vector3 pos;
                Quaternion rot;
                Transform boatParent = null;
                if (frame == CoordFrame.Boat)
                {
                    boatParent = BoatLocator.FindByIndex(boatIndex);
                    if (boatParent == null) return null;
                    pos = boatParent.TransformPoint(wirePos);
                    rot = boatParent.rotation * wireRot;
                }
                else
                {
                    pos = CoordSpace.Ready ? CoordSpace.RealToLocal(wirePos) : wirePos;
                    rot = wireRot;
                }

                Transform spawnParent = boatParent != null
                    ? boatParent
                    : (FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null);
                var go = spawnParent != null
                    ? UnityEngine.Object.Instantiate(prefab, pos, rot, spawnParent)
                    : UnityEngine.Object.Instantiate(prefab, pos, rot);
                var saveable = go.GetComponent<SaveablePrefab>();
                var item = go.GetComponent<ShipItem>();
                if (saveable == null || item == null)
                {
                    UnityEngine.Object.Destroy(go);
                    return null;
                }
                DisableTemplateMeshCollider(item);
                saveable.instanceId = instanceId;
                saveable.prefabIndex = prefabIndex;
                item.sold = sold;
                item.nailed = nailed;
                item.amount = amount;
                item.health = health;
                SailorsKeepsakesCompat.OnScalarStateApplied(item);
                PowerfulOarCompat.OnSharedItemSpawned(prefabIndex, item);
                if (boatParent != null && item.transform.parent != boatParent) item.transform.parent = boatParent;
                RemoveCachedLocalItem(instanceId);
                return item;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ItemSync] Failed to create client item id=" +
                                         instanceId + ": " + e.Message);
                return null;
            }
        }

        private void RemoveCachedLocalItem(int instanceId) => TryRemoveCachedLocalItem(instanceId, -1, out _);

        private bool TryRemoveCachedLocalItem(int instanceId, int prefabIndex, out bool removed)
        {
            removed = false;
            if (instanceId <= 0) return false;
            try
            {
                if (_fBoatCachedItems == null)
                    _fBoatCachedItems = typeof(BoatLocalItems).GetField("cachedItems", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fBoatCachedItems == null) return false;

                var caches = _receivingClientLifecycle
                    ? _receiveBoatCaches ?? (_receiveBoatCaches = UnityEngine.Object.FindObjectsOfType<BoatLocalItems>())
                    : UnityEngine.Object.FindObjectsOfType<BoatLocalItems>();
                foreach (var localItems in caches)
                {
                    if (localItems == null) continue;
                    var list = _fBoatCachedItems.GetValue(localItems) as List<SavePrefabData>;
                    if (list == null) continue;
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (list[i] != null && list[i].instanceId == instanceId &&
                            (prefabIndex < 0 || list[i].prefabIndex == prefabIndex))
                        {
                            list.RemoveAt(i);
                            _legacyDeck.Forget(instanceId);
                            removed = true;
                        }
                    }
                    if (list.Count == 0) ClearEmptyBoatItemsCache(localItems);
                }
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ItemSync] Failed to remove cached item id=" + instanceId + ": " + e.Message);
            }
            return false;
        }

        private static void ClearEmptyBoatItemsCache(BoatLocalItems localItems)
        {
            if (localItems == null || _fBoatCachedItems == null) return;
            _fBoatCachedItems.SetValue(localItems, null);
            // Clearing cachedItems while itemsLoaded is false stops BoatLocalItems.Update from ever
            // setting itemsLoaded=true, which would keep SafeToEnableBoatPhysics() permanently false.
            localItems.SetItemsLoaded(true);
        }

        private static uint NetIdFor(int instanceId)
        {
            unchecked
            {
                return 0x40000000u | ((uint)instanceId & 0x3fffffffu);
            }
        }

        private static Transform ParentBoat(Transform t)
        {
            while (t != null)
            {
                if (t.GetComponent<BoatEmbarkCollider>() != null && t.parent != null)
                    return t.parent;
                t = t.parent;
            }
            return null;
        }

        private void Remember(string text)
        {
            _last = text;
            _lastEventTick = _clock.ServerTick;
            if (text != null &&
                text.IndexOf("Pose", StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("held ", StringComparison.OrdinalIgnoreCase) < 0)
                Plugin.Logger.LogInfo("[ItemSync] " + text);
        }
    }
}
