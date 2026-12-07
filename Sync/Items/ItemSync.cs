using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// P3 foundation: host-authoritative replication for existing save-loaded ShipItem objects.
    /// Spawn/despawn and containers are later P3 passes; this layer gives pickup/drop/held-pose
    /// sync for items that exist in both peers' copies of the same save.
    /// </summary>
    public sealed partial class ItemSync
    {
        public static ItemSync Instance { get; private set; }
        internal bool IsClientSession =>
            _net.Role == Role.Client &&
            _net.State == LinkState.Connected &&
            Runtime.CoopBehaviour.Instance?.ClientAwaitingWorldSync != true;
        internal bool IsHostSession => _net.Role == Role.Host && _net.State == LinkState.Connected;
        internal bool IsConnectedSession => IsHostSession || IsClientSession;

        /// <summary>Host: the item is in another player's hand. Its boat membership then follows the
        /// frame of that player's poses (<see cref="ApplyWirePose"/>), not the game's embark trigger:
        /// the copy's root collider is off, so the game never sees it inside the boat and would take
        /// it out of the boat two physics steps after every boat-frame pose.</summary>
        internal bool HeldByRemotePlayer(ShipItem item, uint actor = 0)
            => item != null && _byItem.TryGetValue(item, out var entry) &&
                entry.HolderNetId != 0 && entry.HolderNetId != _net.MyNetId &&
                (actor == 0 || entry.HolderNetId == actor);

        internal ShipItem HeldItemOf(uint holderNetId)
        {
            if (holderNetId == 0) return null;
            ShipItem best = null;
            long bestTick = long.MinValue;
            foreach (var pair in _byItem)
            {
                ItemEntry e = pair.Value;
                ShipItem item = pair.Key;
                if (e.HolderNetId != holderNetId || e.InventorySlot >= 0 || item == null) continue;
                if (!item.gameObject.activeInHierarchy || _destroyingItems.Contains(item) || _hiddenVisuals.ContainsKey(item)) continue;
                if (InPersonalInventory(item) || CrateIdOf(item) != 0 || CargoPortOf(item) >= 0) continue;
                if (InStove(e) || IsHanging(item)) continue;
                var irb = item.GetItemRigidbody();
                if (irb != null && (irb.attached || irb.inStove || irb.GetCurrentBox() != null || irb.GetCurrentInventorySlot() != null))
                    continue;

                long tick = e.HeldSample != null ? e.HeldSample.Tick : (e.RemotePose != null ? e.RemotePose.SampleTick : e.LastTick);
                if (best == null || tick >= bestTick)
                {
                    best = item;
                    bestTick = tick;
                }
            }
            return best;
        }

        /// <summary>Client: the item's pose and boat membership are driven by the host stream
        /// (not locally held). Suppresses vanilla <c>ShipItem.ExtraFixedUpdate</c> so embark-trigger
        /// enter/exit cannot fight <see cref="ApplyRemote"/> or detach settled puppets.</summary>
        internal bool IsRemotePuppetItem(ShipItem item)
            => item != null && IsClientSession && _byItem.TryGetValue(item, out var entry) &&
                entry.HolderNetId != _net.MyNetId &&
                (ReferenceEquals(item.held, null) || !LocalHand(item)) &&
                entry.Net.HasData;

        private sealed class ItemEntry
        {
            public ushort Index;
            public int InstanceId;
            public int PrefabIndex;
            public uint NetId;
            public ShipItem Item;
            public NetTransform Net = new NetTransform { SmoothUnderruns = true };
            private SupportPoseBuffer _heldPose;
            public SupportPoseBuffer HeldPose => _heldPose ?? (_heldPose = new SupportPoseBuffer());
            public void ClearHeldPose() => _heldPose?.Clear();
            public PlayerPlaybackClock FreePlayback;
            /// <summary>Host: the last pose sample of the client holding this item, as it came. The
            /// host shows the item from <see cref="Net"/> (delayed like the holder's avatar), but
            /// what it sends on is this sample, or every client would get the delay twice.</summary>
            public ItemRequestMsg HeldSample;
            public uint HolderNetId;
            public Vector3 LastPos;
            public long LastTick;
            public bool HaveLast;
            public CoordFrame LastFrame;
            public ushort LastBoatIndex;
            public bool WasActive;   // host: was streaming this item last tick (to send a final resting pose)
            public bool HasHostSentPose;
            public CoordFrame HostSentFrame;
            public ushort HostSentBoatIndex;
            public Vector3 HostSentPos;
            public Quaternion HostSentRot;
            public uint HostSentHolder;
            public bool HostMoving;  // host: recently moving or dropped (watched by PlayerKnockdown)
            public float HostMovingUntil; // host: keeps knockdown watch alive across ThrowItemAfterDelay / release
            public int InventorySlot = -1;
            public bool DropWithoutProxyVelocity;
            public bool ForceWorldPoseUntilDrop;
            public uint Revision, LastLocalRequest, AckRequester, AckRequest;
            public InstrumentRequestEpoch InstrumentEpoch;
            public uint AuthorRequester, AuthorRequestId;
            public bool SemanticActive;
            public uint SentRevision;
            public readonly ChangeStream PoseStream = new ChangeStream();
            public ItemRequestMsg SentPose;
            public ItemStateMsg LastSemantic;
            public ItemStateMsg RemotePose;
            public ItemStateMsg AppliedRemoteState;
            public uint AppliedLocalRequest;
            public readonly ItemStateGate Gate = new ItemStateGate();
            public readonly ItemRequestOrder Requests = new ItemRequestOrder();
            public ItemContentEpoch ContentEpoch;
            public StoveFuel Fuel;
            public bool FuelResolved;
            public SaveablePrefab Saveable;
            public FoodState Food;
            public CookableFood Cook;
            public CrateInventory CrateInv;
            public Mug Mug;
            public bool ComponentsResolved;
            public float LampFull;
            public bool LampResolved;
            public bool Cargo;
            public bool CargoResolved;
            public bool PuppetApplied;
            public bool PuppetSettled;
            public bool PuppetSettledWorld;
            public int SettledOriginEpoch;
            public bool PuppetSolid;
            public bool PuppetProbed;
            public bool PuppetWallAttachDriver;
            /// <summary>Client: the last report of this item from the local hand (SendHolderReport).</summary>
            public uint HolderReport;
        }

        /// <summary>
        /// Host, for a drop and for a report from a hand (SendHolderReport). Drying, spoiling, the
        /// heat left after the stove and the fuel of a burning lamp or log are moved by the host's
        /// world alone; a guest's copy gets them by steps (<see cref="ItemAgeing"/>) and neither a
        /// drop nor a hand report changes them. So these requests do not carry them: the host
        /// keeps its own, otherwise every sip from a pot would take its cooling a step back.
        /// A soup's spoiling is the host's as well, lowered by what left the pot
        /// (<see cref="ItemDetails.TakeWorldOwned"/>).
        /// Returns the health to apply.
        /// </summary>
        private static float KeepWorldOwned(ShipItem item, ItemDetails incoming, float health)
        {
            if (item == null || incoming == null) return health;
            try
            {
                incoming.TakeWorldOwned(ItemComponents.Capture(item));
                if (item is ShipItemLight light && LightSync.IsOn(light)) return item.health;
                var fuel = item.GetComponent<StoveFuel>();
                if (fuel != null && ItemComponents.Read<bool>(fuel, "lit")) return item.health;
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[ItemSync] KeepWorldOwned: " + error.Message); }
            return health;
        }

        /// <summary>Client, for the item in the local hand that this hand reports
        /// (<see cref="KeepWorldOwned"/> is the host's side): of a host state only the values of
        /// the host's world are taken; the rest is the hand's own and newer than any echo.</summary>
        private static void ApplyWorldOwned(ShipItem item, ItemDetails state)
        {
            if (item == null || state == null) return;
            try
            {
                // The fields of ItemDetails.TakeWorldOwned, written to the game's components.
                var food = item.GetComponent<FoodState>();
                if (food != null && state.HasFood) { food.dried = state.Dried; food.spoiled = state.Spoiled; }
                var cook = item.GetComponent<CookableFood>();
                if (cook != null && state.HasCookable) ItemComponents.Set(cook, "currentHeat", state.CookHeat);
                if (state.HasStove && item is ShipItemStove stove) ItemComponents.Set(stove, "currentHeat", state.StoveHeat);
                if (state.HasMug) ItemComponents.ApplyMugHeat(item, state.MugHeat);
                VittlesCompat.ApplyState(item, state.Vittles);
                BetterStovesDoorCompat.Apply(item, state.OvenDoor);
                if (item is ShipItemSoup soup && state.RecipeKind == 1) soup.currentSpoiled = state.SoupSpoiled;
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[ItemSync] ApplyWorldOwned: " + error.Message); }
        }
        /// <summary>The full fuel of a lamp (private <c>ShipItemLight.initialHealth</c>), 0 for any
        /// other item or when the game no longer has the field.</summary>
        private static float LampFull(ItemEntry e)
        {
            if (e.LampResolved) return e.LampFull;
            e.LampResolved = true; e.LampFull = 0f;
            if (e.Item is ShipItemLight light)
            {
                try { e.LampFull = ItemComponents.Read<float>(light, "initialHealth"); }
                catch (Exception error) { Plugin.Logger.LogWarning("[ItemSync] ShipItemLight.initialHealth: " + error.Message); }
            }
            return e.LampFull;
        }

        /// <summary>A log burning in a stove is the stove's child with its physics switched off
        /// (vanilla InsertFuel, <see cref="ItemComponents"/>): it has no pose of its own to apply.
        /// The same test as <see cref="ItemComponents.InStove"/>; the entry only remembers whether
        /// the item is a log at all, for the paths that ask every frame.</summary>
        private static bool InStove(ItemEntry e)
        {
            if (!e.FuelResolved) { e.Fuel = e.Item.GetComponent<StoveFuel>(); e.FuelResolved = true; }
            return e.Fuel != null && ItemComponents.InStove(e.Item);
        }

        private sealed class PendingDynamicRelease
        {
            public ShipItem Item;
            public CoordFrame Frame;
            public Vector3 Vel;
            public float ReleaseAt;
            public string Reason;
        }

        private uint _nextRequest;
        private readonly HashSet<int> _tombstones = new HashSet<int>();
        private readonly ItemMembership<ShipItem> _crateMembership = new ItemMembership<ShipItem>();
        private readonly ItemMembership<ShipItem> _cargoMembership = new ItemMembership<ShipItem>();
        private readonly Dictionary<int, ItemStateMsg> _pendingStates = new Dictionary<int, ItemStateMsg>();
        private readonly List<ItemStateMsg> _pendingStateBuffer = new List<ItemStateMsg>();
        private float _nextPendingStateRetry;
        private int _pendingStateCursor;
        private readonly Dictionary<int, SpawnObjectMsg> _pendingSpawns = new Dictionary<int, SpawnObjectMsg>();
        private readonly SpawnWait _spawnWait = new SpawnWait();
        // Client: mission goods whose mission slot is not in our journal yet (item id -> slot).
        private readonly Dictionary<int, int> _pendingMissionGoods = new Dictionary<int, int>();
        private readonly CoopNet _net;
        private readonly List<ItemEntry> _items = new List<ItemEntry>();
        private readonly Dictionary<ShipItem, ItemEntry> _byItem = new Dictionary<ShipItem, ItemEntry>();
        private readonly Dictionary<int, ItemEntry> _byInstanceId = new Dictionary<int, ItemEntry>();
        internal ShipItem FindByInstanceId(int instanceId)
        {
            if (instanceId == 0) return null;
            return _byInstanceId.TryGetValue(instanceId, out var entry) ? entry.Item : null;
        }

        internal bool IsTombstoned(int instanceId) => instanceId != 0 && _tombstones.Contains(instanceId);

        internal ShipItem ResolveHostItem(int instanceId)
        {
            if (instanceId == 0) return null;
            if (_byInstanceId.TryGetValue(instanceId, out var entry) && IsCurrentItemEntry(entry))
                return entry.Item;
            if (_consumeRefresh) FlushReceivedItems();
            else RefreshItems(force: true);
            return _byInstanceId.TryGetValue(instanceId, out entry) && IsCurrentItemEntry(entry) ? entry.Item : null;
        }

        internal void BroadcastCurrentState(int instanceId)
        {
            if (_net.Role != Role.Host || instanceId == 0) return;
            if (_byInstanceId.TryGetValue(instanceId, out var entry) && entry.Item != null)
                _net.Broadcast(BuildState(entry, _net.Clock.ServerTick), LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        internal bool IsRemoteHeld(ShipItem item)
        {
            if (item == null || !_byItem.TryGetValue(item, out var entry)) return false;
            return entry.HolderNetId != 0 && entry.HolderNetId != _net.MyNetId;
        }

        private readonly Dictionary<ShipItem, uint> _localHeld = new Dictionary<ShipItem, uint>();
        private readonly List<ShipItem> _poseScratch = new List<ShipItem>();
        private readonly List<PendingDynamicRelease> _pendingDynamic = new List<PendingDynamicRelease>();
        private readonly HashSet<ShipItem> _suppressNextDrop = new HashSet<ShipItem>();

        // Client: host item ids we've "claimed" into our own belt. When the host's despawn (from our claim
        // request) echoes back, we keep the local item (it's now player-local) instead of destroying it.
        private readonly HashSet<int> _localClaimed = new HashSet<int>();
        // Client: a player-local belt item just withdrawn to hand and re-authored on the host; once the host
        // assigns it an id (remap), we send a Pickup so the host marks it held by us.
        private ShipItem _pendingHeldItem;
        // Client: items withdrawn from the personal belt awaiting host SpawnObject binding (need interactive
        // ItemAction.State to preserve ItemDetails/LightOn and must not record TradeAuthor).
        private readonly HashSet<ShipItem> _pendingBeltWithdrawals = new HashSet<ShipItem>();
        // Client: pending client-authored items dropped before host SpawnObject arrived (send Drop on bind).
        private readonly HashSet<ShipItem> _droppedBeforeBind = new HashSet<ShipItem>();

        private GoPointer _gp;
        private readonly HashSet<int> _rejectedPoseLogged = new HashSet<int>();
        private static FieldInfo _fBoatCachedItems;
        private static FieldInfo _fShipItemCurrentBoatCollider;
        private static FieldInfo _fShipItemCurrentlyStayedEmbarkCol;
        private static FieldInfo _fItemRigidbodyOnBoat;
        private static FieldInfo _fColCheckerCollidedCols;
        private static MethodInfo _mShipItemExitBoat;
        private float _refreshTimer;
        private float _sendTimer;
        private float _heldPoseTimer;
        private float _extraTimer;
        // SendExtraState goes through the item list in ExtraSlices parts, one part per tick at
        // ExtraSlices times the rate: every item is still looked at ExtraStateHz times a second, and the
        // work and garbage of a full hold are not built in one frame.
        private const int ExtraSlices = 4;
        private int _extraCursor;
        private bool _baselineReady;     // local world finished loading its save items
        private int _baselineCount = -1;
        private float _baselineChangedAt;
        private string _last = "—";
        private long _lastEventTick;

        // Save items stream in gradually (ShipItem delayed load). Until the local item set has been
        // stable for this long we treat everything as part of the shared baseline and create nothing:
        // otherwise a save item that loads a bit later on the host looks "new" and gets spawned onto a
        // client that is about to load the very same item itself -> duplicates.
        public const float SettleSeconds = 4f;

        // Host-authoritative identity via id-remap. SaveablePrefab.instanceId is NOT a stable
        // cross-machine identity: items created at runtime get Random.Range ids that differ per machine
        // (AssignRandomInstanceId), so the host's and client's copies of the same logical item have
        // different ids. Fix: when the host streams an unknown id, the client matches it to one of its
        // own still-loaded items by prefab + boat-local position and reassigns that item's instanceId
        // to the host's (RemapLocalItem) — single source of identity (host id), no destroy, no dup.
        // Only items the client has no match for are spawned. _hostIds = every id the host has named,
        // used both to mark items already claimed and to pick match candidates (id not in the set).
        private readonly HashSet<int> _hostIds = new HashSet<int>();
        private readonly HashSet<int> _lastKnownSharedIds = new HashSet<int>();
        public const float MatchRadius = 0.5f;   // metres; items at rest match near-exactly

        private readonly ItemAuthoring<ShipItem> _pendingClientItems = new ItemAuthoring<ShipItem>();
        private readonly HashSet<ShipItem> _baselineItems = new HashSet<ShipItem>();
        private readonly ItemSaveIdentity _saveIdentity = new ItemSaveIdentity();
        private readonly ItemSaveIdentity _lastLoadedSaveIdentity = new ItemSaveIdentity();
        private bool _hasLoadedWorldBaseline;
        private readonly OperationLedger<List<int>> _authoredResults = new OperationLedger<List<int>>();
        private ShipItem _authoringItem;
        private ShipItem _consumingItem;
        private readonly Dictionary<ShipItem, List<int>> _pendingAuthored = new Dictionary<ShipItem, List<int>>();
        private readonly List<ItemEntry> _completedAuthors = new List<ItemEntry>();
        private readonly List<ItemEntry> _authorSpawnRetries = new List<ItemEntry>();
        private bool _receivingBatch, _consumeRefresh;
        private float _batchRetryAt, _authorSpawnRetryAt;
        private Runtime.CoopLog.Repeat _batchFailures, _authorSpawnFailures;
        private bool _receivingClientLifecycle, _clientIndexDirty;
        private BoatLocalItems[] _receiveBoatCaches;
        private readonly Dictionary<ShipItem, KeyValuePair<uint, uint>> _authoredIdentity = new Dictionary<ShipItem, KeyValuePair<uint, uint>>();
        // Host: items just taken from the host's belt into its hand. The game empties the belt slot inside
        // GoPointer.PickUpItem (ShipItem.OnPickup -> GPButtonInventorySlot.WithdrawItem), before the
        // pointer holds the item, so the spawn the belt hook sends says nobody holds it. One reliable state
        // the next frame, when LocalHand already reads true, tells the clients whose hand it is in.
        private readonly HashSet<ShipItem> _hostHeldFromBelt = new HashSet<ShipItem>();

        public float SnapshotHz = 5f;
        public float HeldPoseHz = 15f;
        public float InterpDelayMs = 100f;
        public float ExtraStateHz = 2f;
        public int ItemCount => _items.Count;
        public int HeldCount => _localHeld.Count;
        public string ItemText
        {
            get
            {
                string last = "—";
                if (_lastEventTick != 0)
                {
                    long age = _net.Clock.ServerTick - _lastEventTick;
                    if (age < 0) age = 0;
                    last = _last + " " + age + "ms";
                }
                return _items.Count + " pcs, held " + _localHeld.Count + " · " + last;
            }
        }

        public ItemSync(CoopNet net)
        {
            _net = net;
            Instance = this;
        }

        /// <summary>The item in the local hand, or null.</summary>
        internal ShipItem LocalHeldItem => HeldItem() as ShipItem;
        internal bool HasLocalHeldPickupable => HeldItem() != null;

        /// <summary>Synced items no player holds or carries in a slot: the ones that can fly
        /// (<see cref="PlayerKnockdown"/>).</summary>
        internal void CollectLoose(List<ShipItem> into)
        {
            into.Clear();
            bool isClient = _net.Role == Role.Client;
            bool isHost = _net.Role == Role.Host;
            float now = isHost ? Time.time : 0f;
            for (int i = 0; i < _items.Count; i++)
            {
                var e = _items[i];
                if (e.HolderNetId != 0 || e.InventorySlot >= 0) continue;
                if (isClient && e.PuppetSettled) continue;
                if (isHost && !e.HostMoving && now >= e.HostMovingUntil) continue;
                if (e.Item == null || !ReferenceEquals(e.Item.held, null)) continue;
                if (!e.Item.gameObject.activeInHierarchy) continue;
                into.Add(e.Item);
            }
        }

        internal void SetSaveBaseline(IEnumerable<SavePrefabData> saved)
        {
            _saveIdentity.Clear();
            _lastLoadedSaveIdentity.Clear();
            _lastKnownSharedIds.Clear();
            _hasLoadedWorldBaseline = true;
            if (saved == null) return;
            foreach (var data in saved)
                if (data != null && !(data.itemParentObject <= 0 && data.inventorySlot >= 0 && data.inventorySlot < 100))
                {
                    _saveIdentity.Add(data.instanceId, data.prefabIndex);
                    _lastLoadedSaveIdentity.Add(data.instanceId, data.prefabIndex);
                    if (data.instanceId > 0) _lastKnownSharedIds.Add(data.instanceId);
                }
        }

        public void ResetLoadedWorldBaseline()
        {
            _lastLoadedSaveIdentity.Clear();
            _lastKnownSharedIds.Clear();
            _hasLoadedWorldBaseline = false;
            _saveIdentity.Clear();
        }

        internal void RecordHostSharedId(int id)
        {
            if (id <= 0) return;
            _hostIds.Add(id);
            if (!_localClaimed.Contains(id) && !_tombstones.Contains(id))
                _lastKnownSharedIds.Add(id);
        }

        private void PreserveHostIdsForOfflineRejoin()
        {
            foreach (int id in _hostIds)
                if (id > 0 && !_localClaimed.Contains(id) && !_tombstones.Contains(id))
                    _lastKnownSharedIds.Add(id);
        }

        public void PrepareInPlaceRejoin()
        {
            if (_net.Role != Role.Client) return;
            ReleaseClientHandsAndControlsForRejoin();

            PreserveHostIdsForOfflineRejoin();
            _tombstones.Clear();
            _hostIds.Clear();
            _pendingSpawns.Clear();
            _pendingSpawnScratch.Clear();
            _nextPendingSpawnCheck = 0f;
            _pendingStates.Clear();
            _pendingStateBuffer.Clear();
            _pendingStateCursor = 0;
            _nextPendingStateRetry = 0f;
            _spawnWait.Clear();
            _pendingClientItems.Clear();
            _localClaimed.Clear();
            _pendingBeltWithdrawals.Clear();
            _droppedBeforeBind.Clear();
            _baselineItems.Clear();
            _pendingHeldItem = null;
            SharedPrefabSessionProblem = null;
            _saveIdentity.Clear();
            _baselineReady = false;

            RefreshItems(force: true);
            ReassignBeltIdsAndReconcileShared();

            var beltIds = CollectPersonalBeltIds();
            foreach (var pair in _lastLoadedSaveIdentity.Entries)
            {
                if (beltIds.Contains(pair.Key)) continue;
                if (!_byInstanceId.TryGetValue(pair.Key, out var live) || live.Item == null || ItemComponents.SaveLoaded(live.Item))
                    _saveIdentity.Add(pair.Key, pair.Value);
            }
            RecordCachedSaveIdentities(beltIds);

            _hasLoadedWorldBaseline = true;
            _baselineReady = true;
            _baselineCount = _items.Count;
            _baselineChangedAt = Time.unscaledTime - SettleSeconds;
            SendReadyPing();
            Plugin.Logger.LogInfo("[ItemSync] Prepared in-place rejoin (" + _items.Count + " live items, " +
                                  _saveIdentity.Count + " baseline identities)");
        }

        private static readonly FieldInfo PointerThrowPowerField =
            typeof(GoPointer).GetField("currentThrowPower", BindingFlags.Instance | BindingFlags.NonPublic);

        private static void ReleaseHeldFromPointer(GoPointer pointer, PickupableItem held)
        {
            if (pointer == null || held == null || pointer.GetHeldItem() != held) return;
            try { PointerThrowPowerField?.SetValue(pointer, 0f); } catch { }
            try { held.OnDrop(); }
            catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] ReleaseHeldFromPointer OnDrop: " + e.Message); }
            pointer.DropItem();
        }

        private void ReleaseClientHandsAndControlsForRejoin()
        {
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                try
                {
                    var held = HeldItem();
                    if (held != null && !(held is ShipItem si && InPersonalInventory(si)) && held.held != null)
                        ReleaseHeldFromPointer(held.held, held);
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[ItemSync] PrepareInPlaceRejoin release hand: " + e.Message);
                }

                try
                {
                    foreach (var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
                    {
                        if (pointer == null) continue;
                        var pHeld = pointer.GetHeldItem();
                        if (pHeld != null && !(pHeld is ShipItem psi && InPersonalInventory(psi)) && pHeld.held != null)
                            SailwindCoop.Runtime.PatchGuard.Run(() => ReleaseHeldFromPointer(pointer, pHeld),
                                e => Plugin.Logger.LogWarning("[ItemSync] PrepareInPlaceRejoin release pointer hand: " + e.Message));

                        foreach (string name in new[] { "clickedButton", "stickyClickedButton" })
                        {
                            var button = ItemComponents.Read<GoPointerButton>(pointer, name);
                            if (button == null) continue;
                            SailwindCoop.Runtime.PatchGuard.Run(() =>
                            {
                                button.OnUnactivate();
                                button.OnUnactivate(pointer);
                                button.Unclick();
                                button.UnStickyClick();
                                ItemComponents.Set(pointer, name, null);
                            }, e => Plugin.Logger.LogWarning("[ItemSync] PrepareInPlaceRejoin release control: " + e.Message));
                        }
                    }
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[ItemSync] PrepareInPlaceRejoin scan pointers: " + e.Message);
                }
            }
        }

        private void ReassignBeltIdsAndReconcileShared()
        {
            var reserved = CachedLocalItemIds();
            foreach (var pair in _lastLoadedSaveIdentity.Entries)
                if (pair.Key > 0) reserved.Add(pair.Key);
            foreach (var entry in _items)
                if (entry != null && entry.InstanceId > 0) reserved.Add(entry.InstanceId);
            foreach (int id in _lastKnownSharedIds)
                if (id > 0) reserved.Add(id);

            try
            {
                var slots = GPButtonInventorySlot.inventorySlots;
                if (slots == null) return;

                foreach (var slot in slots)
                {
                    var sv = slot?.currentItem != null ? slot.currentItem.GetComponent<SaveablePrefab>() : null;
                    if (sv != null && sv.instanceId > 0) reserved.Add(sv.instanceId);
                }

                int maxId = 10000;
                foreach (int id in reserved)
                    if (id > maxId && id < int.MaxValue - 10000) maxId = id;
                int nextBeltId = maxId + 1000;

                foreach (var slot in slots)
                {
                    var item = slot != null ? slot.currentItem : null;
                    if (item == null) continue;
                    var sv = item.GetComponent<SaveablePrefab>();
                    if (sv == null) continue;

                    int oldId = sv.instanceId;
                    int prefab = sv.prefabIndex;
                    if (oldId > 0 && prefab > 0 && _lastKnownSharedIds.Remove(oldId))
                    {
                        _lastLoadedSaveIdentity.Remove(oldId);
                        _localClaimed.Add(oldId);
                        _net.Broadcast(new ItemRequestMsg { Action = ItemAction.Consume, InstanceId = oldId, PrefabIndex = prefab },
                                       LiteNetLib.DeliveryMethod.ReliableOrdered);
                    }

                    while (nextBeltId <= 0 || nextBeltId >= int.MaxValue || reserved.Contains(nextBeltId) || _localClaimed.Contains(nextBeltId) ||
                           (SaveablePrefab.existingInstanceIds != null && SaveablePrefab.existingInstanceIds.Contains(nextBeltId)))
                    {
                        nextBeltId = nextBeltId >= int.MaxValue - 1 ? 10000 : nextBeltId + 1;
                    }
                    int newId = nextBeltId++;
                    reserved.Add(newId);
                    sv.instanceId = newId;
                    if (SaveablePrefab.existingInstanceIds != null)
                    {
                        if (oldId > 0 && !_byInstanceId.ContainsKey(oldId) && !AnyBeltSlotHasId(slots, oldId))
                            SaveablePrefab.existingInstanceIds.Remove(oldId);
                        if (!SaveablePrefab.existingInstanceIds.Contains(newId))
                            SaveablePrefab.existingInstanceIds.Add(newId);
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ItemSync] ReassignBeltIdsAndReconcileShared: " + e.Message);
            }
        }

        private static bool AnyBeltSlotHasId(GPButtonInventorySlot[] slots, int id)
        {
            if (slots == null || id <= 0) return false;
            foreach (var slot in slots)
            {
                var sv = slot?.currentItem != null ? slot.currentItem.GetComponent<SaveablePrefab>() : null;
                if (sv != null && sv.instanceId == id) return true;
            }
            return false;
        }

        private readonly List<SpawnObjectMsg> _pendingSpawnScratch = new List<SpawnObjectMsg>();
        private float _nextPendingSpawnCheck;

        public void Tick(float dt)
        {
            TickTradeSales();
            if (_net.State != LinkState.Connected) return;
            RefreshItems(dt);
            if (_net.Role == Role.Client && _baselineReady && _pendingSpawns.Count != 0)
            {
                float now = Time.unscaledTime;
                if (now >= _nextPendingSpawnCheck)
                {
                    _nextPendingSpawnCheck = now + 0.1f;
                    _pendingSpawnScratch.Clear();
                    foreach (var v in _pendingSpawns.Values) _pendingSpawnScratch.Add(v);
                    List<SpawnObjectMsg> reported = null;
                    for (int i = 0; i < _pendingSpawnScratch.Count; i++)
                    {
                        var spawn = _pendingSpawnScratch[i];
                        bool due = _spawnWait.Due(spawn.InstanceId, now, out bool report);
                        if (report) (reported ?? (reported = new List<SpawnObjectMsg>())).Add(spawn);
                        if (due) OnSpawnObject(spawn, null);
                    }
                    _pendingSpawnScratch.Clear();
                    if (reported != null) ReportSpawnWait(reported);
                }
            }
            if (_net.Role == Role.Client) RetryPendingItemStates();
            if (_net.Role == Role.Client && _cargoAfterAuthor.Count != 0) SendCargoAfterAuthor();
            if (_net.Role == Role.Client && _pendingMissionGoods.Count != 0) RetryMissionGoods();
            TickUnsealedCrate();
            if (_rowingOar != null && Time.frameCount - _lastRowFrame > 1) FlushOarStroke();
            SendLocalHeldPose(dt);
            // Only a synced item is a puppet in the hand; any other is the game's own.
            if (_net.Role == Role.Client)
            {
                var hand = HeldItem() as ShipItem;
                HeldProbe.Tick(hand != null && _byItem.ContainsKey(hand) ? hand : null);
            }
            TickInstruments(dt);
            TickOperations(dt);
            TickPuppetsAwaitingStart();

            if (_net.Role != Role.Host) return;
            RetryCrateRequests();
            SendCancelledCrateResults();
            ProcessPendingDynamic();
            SendHeldFromBelt();
            SendExtraState(dt);

            // Host is the sole simulator; clients are kinematic puppets (see ApplyRemote). Stream an item
            // only while it is "active" — physically in the host's hand, or free and still moving. When it
            // settles we send one last pose and stop, so a resting item costs no bandwidth and the client
            // just holds the last boat-local pose (riding the boat). Client-held items are relayed via
            // OnItemRequest(Pose), not here.
            float interval = 1f / Mathf.Max(1f, HeldPoseHz);
            _sendTimer += dt;
            if (_sendTimer < interval) return;
            _sendTimer %= interval;

            const float HeldPosEpsSq = 1e-6f;       // 1 mm
            const float HeldRotEpsDeg = 0.1f;
            const float FreePosEpsSq = 2.5e-5f;     // 5 mm — suppresses PhysX stacked-cargo contact micro-jitter
            const float FreeRotEpsDeg = 0.5f;

            long tick = _net.Clock.ServerTick;
            for (int i = 0; i < _items.Count; i++)
            {
                var e = _items[i];
                if (e.Item == null) continue;
                ResolveComponents(e);
                if (!HasStableIdentity(e.Item, e.Saveable)) continue;
                bool hostHeld = LocalHand(e.Item);
                bool freeCandidate = !hostHeld && e.HolderNetId == 0 && e.InventorySlot < 0 && IsMoving(e.Item);
                bool activeMove = false;
                if (hostHeld || freeCandidate)
                {
                    PeekWirePose(e, e.Item, hostHeld, out CoordFrame frame, out ushort boatIndex, out Vector3 pos, out Quaternion rot);
                    uint holder = hostHeld ? _net.MyNetId : 0u;
                    float posEpsSq = hostHeld ? HeldPosEpsSq : FreePosEpsSq;
                    float rotEpsDeg = hostHeld ? HeldRotEpsDeg : FreeRotEpsDeg;
                    activeMove = !e.HasHostSentPose ||
                        holder != e.HostSentHolder ||
                        frame != e.HostSentFrame ||
                        boatIndex != e.HostSentBoatIndex ||
                        (pos - e.HostSentPos).sqrMagnitude > posEpsSq ||
                        Quaternion.Angle(rot, e.HostSentRot) > rotEpsDeg;
                }
                else if (!e.HasHostSentPose && e.HolderNetId == 0 && e.InventorySlot < 0)
                {
                    PeekWirePose(e, e.Item, false, out CoordFrame frame, out ushort boatIndex, out Vector3 pos, out Quaternion rot);
                    if (frame == CoordFrame.Boat || CoordSpace.Ready)
                    {
                        e.HasHostSentPose = true;
                        e.HostSentFrame = frame;
                        e.HostSentBoatIndex = boatIndex;
                        e.HostSentPos = pos;
                        e.HostSentRot = rot;
                        e.HostSentHolder = 0u;
                    }
                }
                e.HostMoving = hostHeld || activeMove;
                if (activeMove)
                {
                    var state = BuildStateReusable(e, tick);
                    RecordHostSentPose(e, state);
                    _net.Broadcast(state, LiteNetLib.DeliveryMethod.Unreliable);
                    e.WasActive = true;
                }
                else if (!hostHeld && e.HolderNetId != 0)
                {
                    e.WasActive = false;
                }
                else if (e.WasActive)
                {
                    var state = BuildStateReusable(e, tick);
                    RecordHostSentPose(e, state);
                    _net.Broadcast(state, LiteNetLib.DeliveryMethod.ReliableOrdered);   // final resting pose
                    e.WasActive = false;
                }
            }
        }

        private void RetryPendingItemStates()
        {
            if (_pendingStateBuffer.Count == 0)
            {
                if (_pendingStates.Count == 0 || Time.unscaledTime < _nextPendingStateRetry) return;
                _pendingStateBuffer.AddRange(_pendingStates.Values);
            }

            // Spread retries across frames. A newer packet or despawn can supersede a queued retry.
            int end = Math.Min(_pendingStateCursor + 32, _pendingStateBuffer.Count);
            while (_pendingStateCursor < end)
            {
                var state = _pendingStateBuffer[_pendingStateCursor++];
                if (_pendingStates.TryGetValue(state.InstanceId, out var current) && current == state &&
                    TryApplyItemState(state) == ItemApplyStatus.Applied)
                    _pendingStates.Remove(state.InstanceId);
            }
            if (_pendingStateCursor < _pendingStateBuffer.Count) return;

            _pendingStateBuffer.Clear();
            _pendingStateCursor = 0;
            _nextPendingStateRetry = Time.unscaledTime + 0.1f;
        }

        private void CancelPendingDynamic(ShipItem item)
        {
            if (item == null || _pendingDynamic.Count == 0) return;
            for (int i = _pendingDynamic.Count - 1; i >= 0; i--)
            {
                var p = _pendingDynamic[i];
                if (p == null || p.Item == null || p.Item == item)
                    _pendingDynamic.RemoveAt(i);
            }
        }

        private static bool IsHanging(ShipItem item)
        {
            try
            {
                var hangable = item != null ? item.GetComponent<HangableItem>() : null;
                return hangable != null && hangable.IsHanging();
            }
            catch { return false; }
        }

        private bool CanEnterPendingDynamic(ShipItem item)
        {
            if (item == null || _destroyingItems.Contains(item)) return false;
            if (item.held != null) return false;
            if (_byItem.TryGetValue(item, out var e) && (e.HolderNetId != 0 || e.InventorySlot >= 0)) return false;
            if (InPersonalInventory(item) || CrateIdOf(item) != 0 || CargoPortOf(item) >= 0) return false;
            if (ItemComponents.InStove(item) || IsHanging(item)) return false;
            var irb = item.GetItemRigidbody();
            if (irb != null && (irb.attached || irb.inStove || irb.GetCurrentBox() != null || irb.GetCurrentInventorySlot() != null))
                return false;
            return true;
        }

        private void ProcessPendingDynamic()
        {
            if (_pendingDynamic.Count == 0) return;
            for (int i = _pendingDynamic.Count - 1; i >= 0; i--)
            {
                var p = _pendingDynamic[i];
                if (p == null || p.Item == null)
                {
                    _pendingDynamic.RemoveAt(i);
                    continue;
                }
                if (Time.time < p.ReleaseAt) continue;

                _pendingDynamic.RemoveAt(i);
                if (!CanEnterPendingDynamic(p.Item)) continue;
                EnterFreeDynamic(p.Item, p.Frame, p.Vel, p.Reason);
            }
        }

        private static bool IsMoving(ShipItem item)
        {
            if (item == null || item.nailed || !item.gameObject.activeInHierarchy) return false;
            try
            {
                var irb = item.GetItemRigidbody();
                if (irb == null || irb.attached || irb.inStove) return false;
                var body = irb.GetBody();
                return body != null && !body.isKinematic && body.velocity.sqrMagnitude > 0.0025f;   // > 0.05 m/s
            }
            catch { return false; }
        }

        private Vector3 _lastOriginOffset;
        private int _originEpoch = 1;

        public void ApplyRemote()
        {
            if (_net.Role == Role.Host)
            {
                ApplyClientHeldOnHost();
                HangingHammocksCompat.RetryPending(this);
                return;
            }
            if (_net.Role != Role.Client) return;
            if (!CoordSpace.Ready) return;
            if (Time.timeScale <= 0.0001f) return;
            ItemComponents.RetryBindings();
            double localNow = _net.Clock.LocalTimeMs;
            double serverNow = localNow + _net.Clock.OffsetMs;
            if (Time.frameCount % 600 == 0 && _solidCargo.Count > 0) _solidCargo.RemoveWhere(IsNullShipItem);
            Vector3 originOffset = CoordSpace.RealToLocal(Vector3.zero);
            if (CoordSpace.ShiftingThisFrame || (originOffset - _lastOriginOffset).sqrMagnitude > 1e-10f)
            {
                _lastOriginOffset = originOffset;
                _originEpoch++;
            }

            int frame = Time.frameCount;
            var boats = Runtime.CoopBehaviour.Instance?.Boats;
            Transform worldRoot = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null;
            for (int i = 0; i < _items.Count; i++)
            {
                var e = _items[i];
                if (e.HolderNetId == _net.MyNetId) { e.PuppetSettled = false; continue; }   // I hold it → the game drives it locally
                if (!e.Net.HasData) continue;
                // Settled boat-local puppets ride their boat via Unity's parent hierarchy; settled world
                // puppets stay fixed until FloatingOriginManager shifts (_originEpoch). Revalidate 1/64th
                // per frame (~once per 0.6s) as a safety net against external edits or destroyed items.
                if (e.PuppetSettled &&
                    (!e.PuppetSettledWorld || e.SettledOriginEpoch == _originEpoch) &&
                    ((i + frame) & 63) != 0 &&
                    !ReferenceEquals(e.Item, null) &&
                    ReferenceEquals(e.Item.held, null))
                    continue;
                if (e.Item == null) continue;
                if (InStove(e)) { e.PuppetSettled = false; continue; }   // rides its stove

                // Every other item (free OR held by a remote player) is a kinematic PUPPET driven purely
                // by the host's stream. We disable the game's own ItemRigidbody so it can't fight the
                // network transform (the old jitter) or drift/destroy the item; the client never
                // simulates item physics, so piles can't diverge and a placed item can't end up inside
                // another collider and vanish. The last received pose is boat-local, so a settled item
                // keeps riding the boat after the host stops streaming it.
                bool held = e.HolderNetId != 0;
                ItemRigidbody irb = e.Item.GetItemRigidbody();
                UpdateSolidCargo(e, held, irb);
                PrepareForRemotePose(e.Item, held);   // layer 2 while in a hand, else 0
                SetPuppet(e, true, irb);
                bool poseSettled = ApplyItemPose(e, boats, worldRoot, localNow, serverNow, out Transform settledBoat, out bool settledWorld);
                MoveProxyToItem(e.Item, kinematic: true, Vector3.zero, irb);
                if (!held && poseSettled && e.PuppetApplied && settledBoat != null && e.Item.transform.parent == settledBoat)
                {
                    e.PuppetSettled = true;
                    e.PuppetSettledWorld = false;
                }
                else if (!held && poseSettled && e.PuppetApplied && settledWorld && !CoordSpace.ShiftingThisFrame)
                {
                    e.PuppetSettled = true;
                    e.PuppetSettledWorld = true;
                    e.SettledOriginEpoch = _originEpoch;
                }
                else
                {
                    e.PuppetSettled = false;
                }
            }
            HangingHammocksCompat.RetryPending(this);
        }

        /// <summary>
        /// Host: an item in a client's hand is shown from the buffer of that client's pose stream,
        /// at the same delay as the client's avatar. Put down packet by packet it moved in 15 Hz
        /// steps and ran ahead of the avatar's hand by the interpolation delay.
        /// </summary>
        private void ApplyClientHeldOnHost()
        {
            if (!CoordSpace.Ready || Time.timeScale <= 0.0001f) return;
            double localNow = _net.Clock.LocalTimeMs;
            double serverNow = localNow + _net.Clock.OffsetMs;
            var boats = Runtime.CoopBehaviour.Instance?.Boats;
            Transform worldRoot = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null;
            for (int i = 0; i < _items.Count; i++)
            {
                var e = _items[i];
                if (e.Item == null || e.HeldSample == null || !e.Net.HasData) continue;
                if (e.HolderNetId == 0 || e.HolderNetId == _net.MyNetId) continue;
                if (InStove(e)) continue;
                ApplyItemPose(e, boats, worldRoot, localNow, serverNow, out _, out _);
                MoveProxyToItem(e.Item, kinematic: true, Vector3.zero);
            }
        }

        private bool ApplyItemPose(ItemEntry e, BoatSync boats, Transform worldRoot, double localNow, double serverNow, out Transform settledBoat, out bool settledWorld)
        {
            settledBoat = null;
            settledWorld = false;
            var target = e.Item.transform;
            if (e.HolderNetId != 0)
            {
                e.HeldPose.InterpDelayMs = e.Net.InterpDelayMs;
                PlayerSync.ApplyCarriedPose(e.HeldPose, target, e.HolderNetId, localNow, serverNow);
                return false;
            }
            bool freeRemote = e.InventorySlot < 0 && e.RemotePose != null &&
                e.RemotePose.CrateId == 0 && e.RemotePose.CargoPort < 0 && !e.RemotePose.Attached &&
                e.Item.gameObject.activeInHierarchy;
            if (e.RemotePose?.Frame == CoordFrame.Boat)
            {
                ushort boatIdx = e.RemotePose.BoatIndex;
                Transform boat = BoatLocator.FindByIndex(boatIdx);
                double tick = boats != null && boats.TryGetRenderTick(boatIdx, out double hullTick)
                    ? hullTick : serverNow - e.Net.InterpDelayMs;
                Transform parent = target.parent;
                if (boat != null && freeRemote &&
                    (parent == null || parent == worldRoot || (parent == e.Item.currentActualBoat && parent != boat)))
                    EnsureBoatParentState(e.Item, boatIdx);
                if (boat != null && target.parent == boat)
                {
                    if (e.Net.ApplyLocalAt(target, tick, out bool settled) && settled)
                    {
                        settledBoat = boat;
                        return true;
                    }
                    return false;
                }
                e.Net.ApplyAt(target, tick);
                return false;
            }
            if (freeRemote && e.Item.currentActualBoat != null && target.parent == e.Item.currentActualBoat)
                EnsureWorldParentState(e.Item);
            double worldTick = e.FreePlayback != null
                ? e.FreePlayback.AdvanceExact(serverNow, localNow, InterpDelayMs)
                : serverNow - e.Net.InterpDelayMs;
            e.Net.ApplyAt(target, worldTick);
            Transform worldParent = target.parent;
            if ((worldParent == null || worldParent == worldRoot) && e.Net.IsSettledAt(worldTick))
            {
                settledWorld = true;
                return true;
            }
            return false;
        }

        private static void ResetItemPose(ItemEntry e)
        {
            e.PuppetSettled = false;
            e.Net.Clear();
            e.ClearHeldPose();
            e.FreePlayback = null;
        }

        /// <summary>Host: one pose sample of the client holding the item goes into the buffer
        /// <see cref="ApplyClientHeldOnHost"/> plays. A change of frame starts the buffer again.</summary>
        private void BufferClientHeldPose(ItemEntry e, ItemRequestMsg msg)
        {
            if (ItemComponents.InStove(e.Item)) return;
            var last = e.HeldSample;
            if (last == null || !e.Net.HasData || last.Frame != msg.Frame || last.BoatIndex != msg.BoatIndex)
            {
                if (last == null) ResetItemPose(e);
                else e.Net.Clear();
                ConfigureNetFrame(e, msg.Frame, msg.BoatIndex);
                if (msg.Frame == CoordFrame.Boat) EnsureBoatParentState(e.Item, msg.BoatIndex);
                else EnsureWorldParentState(e.Item);
            }
            e.HeldSample = msg;
            e.HeldPose.Push(msg.Tick, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, msg.Vel);
            e.Net.Push(msg.Tick, msg.Pos, msg.Rot, msg.Vel);
        }

        /// <summary>Host: forget the buffered hand of a client — any action but a pose sample ends it.</summary>
        private static void ClearClientHeldPose(ItemEntry e)
        {
            e.HeldSample = null;
            ResetItemPose(e);
        }

        // -----------------------------------------------------------------
        // Per-type state (cooking / consumption)
        // -----------------------------------------------------------------

        private readonly List<ShipItem> _heldFromBeltScratch = new List<ShipItem>();

        /// <summary>Host: the reliable state of an item taken from the host's belt (see
        /// <see cref="_hostHeldFromBelt"/>). Sent only once the hand holds it, from the entry as it is:
        /// BuildState reads the holder from the hand, so nothing is overridden and the holder is not kept
        /// past the drop.</summary>
        private void SendHeldFromBelt()
        {
            if (_hostHeldFromBelt.Count == 0) return;
            // One look per item: the belt hook runs inside PickUpItem, so by this tick the hand holds it.
            // An item that is not in the hand by then was not taken to it, and nothing is sent.
            _heldFromBeltScratch.Clear();
            foreach (var item in _hostHeldFromBelt) _heldFromBeltScratch.Add(item);
            _hostHeldFromBelt.Clear();
            for (int i = 0; i < _heldFromBeltScratch.Count; i++)
            {
                var item = _heldFromBeltScratch[i];
                if (item == null || !LocalHand(item) || !_byItem.TryGetValue(item, out var e)) continue;
                var state = BuildState(e, _net.Clock.ServerTick);
                RecordHostSentPose(e, state);
                _net.Broadcast(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Remember("out held from belt #" + e.Index + " '" + item.name + "'");
            }
            _heldFromBeltScratch.Clear();
        }

        private void SendExtraState(float dt)
        {
            _extraTimer += dt;
            float interval = 1f / (Mathf.Max(0.5f, ExtraStateHz) * ExtraSlices);
            if (_extraTimer < interval) return;
            _extraTimer %= interval;
            int count = _items.Count;
            if (count == 0) { _extraCursor = 0; return; }
            // The list is rebuilt by RefreshItems; the cursor carries on (an item moved by the rebuild is
            // at worst looked at one part late or early), so items at the end are never starved.
            if (_extraCursor >= count) _extraCursor = 0;
            int end = Mathf.Min(count, _extraCursor + (count + ExtraSlices - 1) / ExtraSlices);
            int from = _extraCursor;
            _extraCursor = end >= count ? 0 : end;
            // BuildState advances the revision exactly when the item's semantic state differs from the
            // last one built. Unchanged items send nothing; a run of changes ends with one reliable state.
            long tick = _net.Clock.ServerTick;
            for (int i = from; i < end; i++)
            {
                var e = _items[i];
                if (e.Item == null) continue;
                // Other callers of BuildState (operation capture, pose stream) advance the revision too,
                // so compare with the revision this pass last sent rather than with the value before the call.
                // Probe semantic state without BuildPose first; compute wire pose only when broadcasting.
                var state = BuildSemanticProbe(e, tick);
                if (e.Revision != e.SentRevision)
                {
                    e.SentRevision = e.Revision;
                    PopulateStatePose(e, tick, state);
                    RecordHostSentPose(e, state);
                    _net.Broadcast(state, LiteNetLib.DeliveryMethod.Unreliable);
                    e.SemanticActive = true;
                }
                else if (e.SemanticActive)
                {
                    PopulateStatePose(e, tick, state);
                    RecordHostSentPose(e, state);
                    _net.Broadcast(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    e.SemanticActive = false;
                }
            }
        }
        // The former positional-only ItemExtra packet has no ordering; active senders use full ItemState.
        public void OnItemExtraState(ItemExtraStateMsg msg, LiteNetLib.NetPeer fromPeer) { }

        private PickupableItem HeldItem()
        {
            try
            {
                var vrPointer = HelmVRCompat.HoldingPointer();
                if (vrPointer != null) return vrPointer.GetHeldItem();
                if (_gp == null) _gp = UnityEngine.Object.FindObjectOfType<GoPointer>();
                if (_gp == null) return null;
                return _gp.GetHeldItem();
            }
            catch { return null; }
        }

        // -----------------------------------------------------------------
        // Рыбалка: косметика заброса. Леска/боббер — локальная физика держащего; остальные машины
        // видели удочку «без лески» (боббер висит у удилища на min-длине). Держащий (rod.held != null —
        // поле ставит только машина реального держателя) стримит позицию боббера (real-space) + длину
        // лески + изгиб ~10 Гц; хост ретранслирует. Получатель делает боббер кинематическим и ведёт его
        // к цели, а длину подставляет в currentTargetLength — ванильный ExtraLateUpdate сам лерпит
        // linearLimit и рисует леску (UpdateRope). Поток пропал (дроп/дисконнект) → таймаут, физика
        // боббера возвращается.
        // -----------------------------------------------------------------

        // Protocol 75 retires the legacy unclocked RodState stream; keep its wire slot reserved.
        public void OnRodState(RodStateMsg msg, LiteNetLib.NetPeer fromPeer) { }

        public void Clear()
        {
            HeldProbe.Reset();
            _solidCargo.Clear();
            foreach (var e in _items)
                if (e != null && e.Item != null)
                    RestoreTeardownItem(e);
            if (_hiddenVisuals.Count > 0)
            {
                var leftoverHidden = new List<ShipItem>(_hiddenVisuals.Keys);
                for (int i = 0; i < leftoverHidden.Count; i++)
                    RestoreHiddenVisualsOnly(leftoverHidden[i], restoreScale: !InPersonalInventory(leftoverHidden[i]));
                _hiddenVisuals.Clear();
            }

            ClearInstruments();

            _items.Clear();
            _byItem.Clear();
            _byInstanceId.Clear();
            _localHeld.Clear();
            _poseScratch.Clear();
            _pendingDynamic.Clear();
            _suppressNextDrop.Clear();
            ClearOperations();
            PreserveHostIdsForOfflineRejoin();
            _hostIds.Clear();
            _tombstones.Clear();
            _pendingStates.Clear();
            _lastOriginOffset = Vector3.zero;
            _originEpoch = 1;
#if DEBUG
            _nextPendingReport = 0f;
            _pendingAttemptsByReason.Clear();
#endif
            _pendingStateBuffer.Clear();
            _pendingStateCursor = 0;
            _nextPendingStateRetry = 0f;
            _crateMembership.Clear();
            _pendingCrateRequests.Clear();
            _cancelledCrateRequests.Clear();
            _crateRequestScratch.Clear();
            _crateScan.Clear();
            _crateScanFrame = -1;
            _crateScanCount = -1;
            _remoteUnsealed.Clear();
            _remoteUnsealedLast = 0;
            _unsealedCrates.Clear();
            _cargoMembership.Clear();
            _pendingSpawns.Clear();
            _pendingSpawnScratch.Clear();
            _nextPendingSpawnCheck = 0f;
            _extraScratch = null;
            _spawnWait.Clear();
            _pendingMissionGoods.Clear();
            _nextRequest = 0;
            ClearTradeSaleSession();
            _puppetAwaitingStart.Clear();
            _puppetStartScratch.Clear();
            ItemComponents.Clear();
            HangingHammocksCompat.Clear();
            _localClaimed.Clear();
            _pendingBeltWithdrawals.Clear();
            _droppedBeforeBind.Clear();
            _pendingClientItems.Clear();
            _hostPrefabCatalog = null;
            _verifiedPrefabs.Clear();
            SharedPrefabSessionProblem = null;
            _cargoAfterAuthor.Clear();
            _cargoAfterAuthorDone.Clear();
            _baselineItems.Clear();
            _saveIdentity.Clear();
            _authoredResults.Clear();
            _authoredIdentity.Clear();
            _hostHeldFromBelt.Clear();
            _authoringItem = null;
            _consumingItem = null;
            _pendingAuthored.Clear();
            _completedAuthors.Clear();
            _authorSpawnRetries.Clear();
            _batchRetryAt = _authorSpawnRetryAt = 0f;
            _receiveBoatCaches = null;
            _receivingClientLifecycle = _clientIndexDirty = false;
            _receivingBatch = _consumeRefresh = false;
            _pendingHeldItem = null;
            _seenHeld = null;
            _seenHeldFrame = -1;
            _visualPointer = null;
            _gp = null;
            _rejectedPoseLogged.Clear();
            _refreshTimer = 0f;
            _sendTimer = 0f;
            _heldPoseTimer = 0f;
            _extraTimer = 0f; _extraCursor = 0;
            ClearOarStroke();
            _baselineReady = false;
            _baselineCount = -1;
            _baselineChangedAt = 0f;
            _last = "—";
            _lastEventTick = 0L;
        }
    }
}
