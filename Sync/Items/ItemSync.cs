using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Replicates item lifetime, ownership and pose. Peers use network IDs to track the same item
    /// through pickups, drops and transfers between containers.
    /// </summary>
    public sealed partial class ItemSync : IVesselLifecycleObserver
    {
        public static ItemSync Instance { get; private set; }
        internal bool IsClientSession => SessionGateway.IsBubbleMember() && SessionGateway.IsGameplayConnected();
        internal bool IsHostSession => SessionGateway.IsBubbleLeader() && SessionGateway.IsGameplayConnected();
        internal bool IsConnectedSession => IsHostSession || IsClientSession;

        /// <summary>Host: the item is in another player's hand. Its boat membership then follows the
        /// frame of that player's poses (<see cref="ApplyWirePose"/>), not the game's embark trigger:
        /// the copy's root collider is off, so the game never sees it inside the boat and would take
        /// it out of the boat two physics steps after every boat-frame pose.</summary>
        internal bool HeldByRemotePlayer(ShipItem item, uint actor = 0)
            => item != null && _byItem.TryGetValue(item, out var entry) &&
                ((entry.HolderNetId != 0 && entry.HolderNetId != SessionGateway.LocalNetId() &&
                    (actor == 0 || entry.HolderNetId == actor)) ||
                 (actor == 0 && SessionGateway.IsDedicatedActive && entry.InventorySlot >= 0 && !InPersonalInventory(item)));

        internal static bool KeepsakeJarCustodyAccepted(bool follower, bool shared, bool tracked, bool confirmed, bool localHolder)
            => !follower || !shared || (tracked && confirmed && localHolder);

        internal bool HasConfirmedKeepsakeHand(ShipItem item)
        {
            if (item == null || !LocalHand(item)) return false;
            int id = InstanceIdOf(item);
            bool shared = _hostIds.Contains(id) && !_localClaimed.Contains(id);
            if (shared && DeckAuthorityHeld(item)) return false;
            if (!IsClientSession) return IsHostSession && !HeldByRemotePlayer(item);
            // A private local-native item has no competing shared custody. For a shared
            // jar, require the applied leader state, not the optimistic pickup or a pending
            // request number (ordinary chained State reports must not interrupt this hand).
            // A withdrawn local belt item awaiting authoring is also private.
            bool tracked = _byItem.TryGetValue(item, out var entry) && IsCurrentItemEntry(entry);
            return KeepsakeJarCustodyAccepted(true, shared, tracked,
                tracked && entry.ConfirmedLocalHand, tracked && entry.HolderNetId == SessionGateway.LocalNetId());
        }

        internal bool IsPotentialDeckChart(ShipItem item) => item!=null && item.held==null && item.GetCurrentInventorySlot()<0 && item.currentActualBoat!=null;

        internal bool TryPublicDeckChart(ShipItem item,int id,out ushort boat)
        {
            boat=0;
            if (item==null || !item.sold || item.held!=null || item.GetCurrentInventorySlot()>=0 ||
                !_byItem.TryGetValue(item,out var e) || e.InstanceId!=id || e.HolderNetId!=0 || e.InventorySlot>=0 ||
                e.NativeContainerReplica || e.PendingDrop || CrateIdOf(e)!=0) return false;
            var ledger=SailwindCoop.Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if(ledger==null || !ledger.TryGet((uint)id,out var row) || row.IsTombstone || row.ParentItemId!=0)return false;
            boat=item.currentActualBoat!=null ? BoatLocator.IndexOf(item.currentActualBoat) : row.BoatIndex;
            return boat!=0 && boat!=ushort.MaxValue;
        }

        internal bool HookEndpointReady(ShipItem item) =>
            item != null && item.gameObject.activeInHierarchy && item.held == null &&
            _byItem.TryGetValue(item, out var entry) && entry.HolderNetId == 0 && entry.InventorySlot < 0 &&
            !entry.PendingDrop && !entry.NativeContainerReplica && !InStove(entry) && !IsHanging(item) &&
            item.itemRigidbodyC != null && item.GetCurrentInventorySlot() < 0 && CrateIdOf(entry) == 0;

        internal static void AlignHookProxy(ShipItem item)
        {
            // Match HHM's native AttachItem. Do not change collision or kinematic policy on a leader.
            var proxy = item.GetItemRigidbody();
            if (proxy == null) return;
            ComputeProxyPoseForItem(item, out var pos, out var rot);
            proxy.transform.SetPositionAndRotation(pos, rot);
            proxy.attached = true;
        }

        internal ShipItem HeldItemOf(uint holderNetId)
        {
            if (holderNetId == 0) return null;
            ShipItem best = null;
            long bestTick = long.MinValue;
            for (int i = 0; i < _heldEntries.Count; i++)
            {
                ItemEntry e = _heldEntries[i];
                ShipItem item = e.Item;
                if (e.HolderNetId != holderNetId || e.InventorySlot >= 0 || item == null) continue;
                if (!item.gameObject.activeInHierarchy || _destroyingItems.Contains(item) || _hiddenVisuals.ContainsKey(item)) continue;
                ResolveComponents(e);
                ReadInventoryAndCargo(item, out int personalSlot, out int cargoPort);
                if (personalSlot >= 0 || cargoPort >= 0 || CrateIdOf(e) != 0) continue;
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
                entry.HolderNetId != SessionGateway.LocalNetId() &&
                (ReferenceEquals(item.held, null) || !LocalHand(item)) &&
                entry.Net.HasData;

        private sealed class ItemEntry
        {
            internal LegacyMissionAdvertisement LegacyMission;
            internal LegacyCargoScope LegacyScope;
            public ushort Index;
            public int InstanceId;
            public int PrefabIndex;
            public uint NetId;
            public ShipItem Item;
            public ItemDisappearance Disappearance;
            public bool HasEvictionPosition;
            public Vector3 EvictionRealPos;
            public NetTransform Net = new NetTransform { SmoothUnderruns = true };
            private SupportPoseBuffer _heldPose;
            public SupportPoseBuffer HeldPose => _heldPose ?? (_heldPose = new SupportPoseBuffer());
            public void ClearHeldPose() => _heldPose?.Clear();
            public PlayerPlaybackClock FreePlayback;
            /// <summary>Host: the last pose sample of the client holding this item, as it came. The
            /// host shows the item from <see cref="Net"/> (delayed like the holder's avatar), but
            /// what it sends on is this sample, or every client would get the delay twice.</summary>
            public ItemRequestMsg HeldSample;
            public uint HolderNetId { get; private set; }
            public bool InHeldEntries;
            public void AssignHolder(uint holderNetId) => HolderNetId = holderNetId;
            public bool IsInstrument;
            public bool InInstrumentEntries;
            public Vector3 LastPos;
            public long LastTick;
            public bool HaveLast;
            public CoordFrame LastFrame;
            public ushort LastBoatIndex;
            public bool WasActive;   // host: was streaming this item last tick (to send a final resting pose)
            public bool HasHostSentPose;
            public bool HasHostSentSpawn;
            public CoordFrame HostSentFrame;
            public ushort HostSentBoatIndex;
            public Vector3 HostSentPos;
            public Quaternion HostSentRot;
            public uint HostSentHolder;
            public bool DeferredFarSync;
            public float FarQuietSeconds;
            public float ActiveQuietSeconds;
            public float LastUnreliableSendAt = -999f;
            public bool HostMoving;  // host: recently moving or dropped (watched by PlayerKnockdown)
            public float HostMovingUntil; // host: keeps knockdown watch alive across ThrowItemAfterDelay / release
            public int InventorySlot = -1;
            public bool ParkedRemoteHand;
            public bool DropWithoutProxyVelocity;
            private bool _pendingDrop;
            public bool PendingDrop
            {
                get => _pendingDrop;
                set { _pendingDrop = value; if (!value) DropShape = null; }
            }
            public bool NativeContainerReplica;
            public CoordFrame PendingDropFrame;
            public ushort PendingDropBoatIndex;
            public Vector3 PendingDropPos;
            public Quaternion PendingDropRot;
            public Vector3 PendingDropVel;
            public DropProxyFootprint DropShape;
            public float PendingDropUntil;
            public Vector3 DropBlendOffset;
            public float DropBlendDuration;
            public float DropBlendRemaining;
            public bool PendingDropHandover;
            public Vector3 PendingDropHandoverWorld;
            // Current applied authority evidence for native held actions with local side effects.
            // Optimistic Pickup assigns HolderNetId before the leader has confirmed it.
            public bool ConfirmedLocalHand;
            public uint Revision, LastLocalRequest, AckRequester, AckRequest;
            public ItemRequestMsg PendingInteraction;
            public uint RequestBubble, RequestEpoch, RequestGeneration;
            public float UnownedPoseResyncAt;
            public ushort UnownedPoseBoat;
            public uint NativeConsumeRevision;
            // Last canonical wear written to this native rod, not a local pose or identity seed.
            public uint ConfirmedRodWearRevision;
            public uint ReleasedCargoRevision;
            public float ReleasedCargoUntil;
            public LocalCargoWithdrawalIntent CargoWithdrawal;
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
            public NativeWaterProjection.ReceiptWitness WaterReceipt;
            public StoveFuel Fuel;
            public bool FuelResolved;
            public SaveablePrefab Saveable;
            public FoodState Food;
            public CookableFood Cook;
            public CrateInventory CrateInv;
            public Mug Mug;
            public ShipItemLight Light;
            public bool ComponentsResolved;
            public ushort NetBoatIndex = BoatLocator.NoBoat;
            public Transform NetBoat;
            public int NetBoatEpoch = -1;
            private System.Func<Vector3, Vector3> _boatPosConverter;
            private System.Func<Quaternion, Quaternion> _boatRotConverter;
            public System.Func<Vector3, Vector3> BoatPosConverter
                => _boatPosConverter ?? (_boatPosConverter = ConvertBoatPos);
            public System.Func<Quaternion, Quaternion> BoatRotConverter
                => _boatRotConverter ?? (_boatRotConverter = ConvertBoatRot);

            private Transform ResolveNetBoat()
            {
                int epoch = BoatLocator.SetEpoch;
                if (NetBoat != null && NetBoatEpoch == epoch) return NetBoat;
                NetBoat = BoatLocator.FindByIndex(NetBoatIndex);
                NetBoatEpoch = epoch;
                return NetBoat;
            }

            private Vector3 ConvertBoatPos(Vector3 p)
            {
                Transform boat = ResolveNetBoat();
                if (boat != null) return boat.TransformPoint(p);
                return Item != null ? Item.transform.position : p;
            }

            private Quaternion ConvertBoatRot(Quaternion q)
            {
                Transform boat = ResolveNetBoat();
                if (boat != null) return boat.rotation * q;
                return Item != null ? Item.transform.rotation : q;
            }
            public float LampFull;
            public bool LampResolved;
            public bool Cargo;
            public bool CargoResolved;
            public Crest.SimpleFloatingObject Floater;
            public bool FloaterResolved;
            public Crest.SampleHeightHelper WaveProbe;
            public bool ClientFloatChecked;
            public byte ClientFloatProbeTries;
            public bool ClientFloatingOnCrest;
            public float ClientFloatOffsetY;
            public float ClientFloatSmoothedDispY;
            public float ClientFloatRealX;
            public float ClientFloatRealZ;
            public float ClientFloatLastStepTime;
            public Quaternion ClientFloatBaseRot = Quaternion.identity;
            public Quaternion ClientFloatTargetBaseRot = Quaternion.identity;
            public Vector3 ClientFloatSmoothedUp = Vector3.up;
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
        private static float KeepWorldOwned(ItemEntry e, ItemDetails incoming, float health, bool captureModPayloads = true)
        {
            if (e?.Item == null || incoming == null) return health;
            try
            {
                ResolveComponents(e);
                return ItemComponents.PreserveWorldOwned(
                    e.Item, incoming, health, e.Food, e.Cook, e.Fuel, e.Mug,
                    mugResolved: true, captureModPayloads: captureModPayloads, instanceId: e.InstanceId);
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[ItemSync] KeepWorldOwned: " + error.Message); }
            return health;
        }

        /// <summary>Client, for the item in the local hand that this hand reports
        /// (<see cref="KeepWorldOwned"/> is the host's side): of a host state only the values of
        /// the host's world are taken; the rest is the hand's own and newer than any echo.</summary>
        private static void ApplyWorldOwned(ItemEntry e, ItemStateMsg msg)
        {
            if (e?.Item == null || msg?.Details == null) return;
            try
            {
                ResolveComponents(e);
                ItemComponents.ApplyWorldOwned(
                    e.Item, msg.Details, msg.Health, msg.LightOn, e.Food, e.Cook, e.Fuel, e.Mug, mugResolved: true);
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
            public ItemEntry Entry;
            public DeckDropScope Scope;
            public ulong World;
            public uint AcceptedRevision;
            public ulong PreDropPlacementObservation;
            public ulong AppliedPlacementObservation;
            public ClientItemLedgerEntry ScalarReceipt;
            public bool HasScalarReceipt, BlockPlacementReplay, PlacementSuperseded, DeferFollowerInteraction, PendingCancel;
            public ushort Boat;
            public Vector3 Pos;
            public Quaternion Rot;
            public PendingDeckReleaseGate Gate;
            public float RetryAt;
            public float CreatedAt;
            public float NextWaitLogAt;
            public PendingDeckWaitReason LastWaitReason;
        }

        private uint _nextRequest;
        private readonly HashSet<int> _tombstones = new HashSet<int>();
        // Tombstones made by a server removal. A later server hand snapshot proves that such an item is live again.
        // A local consume or sale never enters here, so a snapshot already in flight cannot undo it.
        private readonly HashSet<int> _serverEvicted = new HashSet<int>();
        private readonly HashSet<int> _givenItems = new HashSet<int>();
        private readonly ItemMembership<ShipItem> _crateMembership = new ItemMembership<ShipItem>();
        private readonly ItemMembership<ShipItem> _cargoMembership = new ItemMembership<ShipItem>();
        private readonly Dictionary<int, ItemStateMsg> _pendingStates = new Dictionary<int, ItemStateMsg>();
        private readonly List<ItemStateMsg> _pendingStateBuffer = new List<ItemStateMsg>();
        private float _nextPendingStateRetry;
        private int _pendingStateCursor;
        private readonly DeferredBootstrapSpawns<SpawnObjectMsg> _pendingSpawns =
            new DeferredBootstrapSpawns<SpawnObjectMsg>(JoinBootstrapCodec.LegacyMaxItems);
        private readonly SpawnWait _spawnWait = new SpawnWait();
        // Client: mission goods whose mission slot is not in our journal yet (item id -> slot).
        private readonly Dictionary<int, int> _pendingMissionGoods = new Dictionary<int, int>();
        private bool _hasLegacyMissionHints;
        private static bool HasWorldServerItemContext => Runtime.CoopBehaviour.Instance?.HasDedicatedSceneOrTransition == true;
        private readonly NetClock _clock;
        private readonly NetRegistry _registry;
        private readonly List<ItemEntry> _items = new List<ItemEntry>();
        private readonly List<ItemEntry> _heldEntries = new List<ItemEntry>(16);
        private readonly List<ItemEntry> _instrumentEntries = new List<ItemEntry>(8);
        private readonly List<ShipItem> _looseFrameCache = new List<ShipItem>(16);
        private int _looseCacheFrame = -1;
        private bool _looseCacheLeader, _looseCacheMember;
        private readonly Dictionary<ShipItem, ItemEntry> _byItem = new Dictionary<ShipItem, ItemEntry>();
        private readonly Dictionary<int, ItemEntry> _byInstanceId = new Dictionary<int, ItemEntry>();

        private void InvalidateLooseCache() => _looseCacheFrame = -1;

        private void SetHolder(ItemEntry e, uint holderNetId)
        {
            if (e == null) return;
            bool holderChanged = e.HolderNetId != holderNetId;
            if (holderChanged)
            {
                e.ConfirmedLocalHand = false;
                InvalidateLooseCache();
                if (e.Item is ShipItemScroll) ForgetPublicScrollPresentation(e.InstanceId, preserveCurrentFreeReply: holderNetId == 0);
            }
            if (holderNetId != 0)
            {
                e.ParkedRemoteHand = false;
                e.ReleasedCargoRevision = 0;
            }
            e.AssignHolder(holderNetId);
            if (e.Item is ShipItemOar oar && (holderChanged || holderNetId == 0 || holderNetId == SessionGateway.LocalNetId()))
                RecordRemoteOarAmount(oar, -1f);
            if (holderNetId != 0)
            {
                if (!e.InHeldEntries)
                {
                    e.InHeldEntries = true;
                    _heldEntries.Add(e);
                }
            }
            else if (e.InHeldEntries)
            {
                e.InHeldEntries = false;
                RemoveHeldEntrySwapBack(e);
            }
        }

        private void RemoveHeldEntrySwapBack(ItemEntry e)
            => RemoveEntrySwapBack(_heldEntries, e);

        private void RemoveInstrumentEntrySwapBack(ItemEntry e)
            => RemoveEntrySwapBack(_instrumentEntries, e);

        private static void RemoveEntrySwapBack(List<ItemEntry> list, ItemEntry e)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(list[i], e))
                {
                    int last = list.Count - 1;
                    list[i] = list[last];
                    list.RemoveAt(last);
                    break;
                }
            }
        }
        internal ShipItem FindByInstanceId(int instanceId)
        {
            if (instanceId == 0) return null;
            return _byInstanceId.TryGetValue(instanceId, out var entry) ? entry.Item : null;
        }

        internal bool IsTombstoned(int instanceId) => instanceId != 0 && _tombstones.Contains(instanceId);

        // Snapshot only the current projection. Never force a scene scan or load a cold item for a mod.
        internal uint[] GetTrackedItemIds(int prefabIndex)
        {
            List<uint> ids = null;
            foreach (var pair in _byInstanceId)
            {
                ItemEntry entry = pair.Value;
                if (pair.Key <= 0 || entry == null || entry.InstanceId != pair.Key ||
                    (prefabIndex != 0 && entry.PrefabIndex != prefabIndex) ||
                    IsTombstoned(pair.Key) || !IsCurrentItemEntry(entry)) continue;
                (ids ??= new List<uint>()).Add((uint)pair.Key);
            }
            if (ids == null) return Array.Empty<uint>();
            ids.Sort();
            return ids.ToArray();
        }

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
            if (!SessionGateway.IsBubbleLeader() || instanceId == 0) return;
            if (_byInstanceId.TryGetValue(instanceId, out var entry) && entry.Item != null)
            {
                var state = BuildState(entry, _clock.ServerTick);
                ZeroInactiveStateVelocity(entry, state);
                RecordHostSentPose(entry, state, clearDeferredFar: true);
                SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
        }

        internal bool IsRemoteHeld(ShipItem item)
        {
            if (item == null || !_byItem.TryGetValue(item, out var entry)) return false;
            return entry.HolderNetId != 0 && entry.HolderNetId != SessionGateway.LocalNetId();
        }

        internal bool IsRemoteInHand(ShipItem item)
        {
            if (item == null || !_byItem.TryGetValue(item, out var entry)) return false;
            return entry.HolderNetId != 0 && entry.HolderNetId != SessionGateway.LocalNetId() && entry.InventorySlot < 0;
        }

        internal static bool IsSharedSaveableItem(ShipItem item, SaveablePrefab saveable, Transform checkpointBoat)
        {
            if (item == null || !HasStableIdentity(item, saveable)) return false;
            var sync = Instance;
            if (sync == null || !SessionGateway.IsDedicatedActive) return true;
            // Hidden replicas are still active GameObjects. A checkpoint scan
            // must not commit their old parent while placement is unresolved.
            int id = saveable.instanceId;
            return sync.HasResolvedSharedDeckPlacement(item, id) &&
                sync.CanPublishRestoredWallPose(item, id, checkpointBoat);
        }

        private bool HasResolvedSharedDeckPlacement(ShipItem item, int id) =>
            !_serverBeltIds.Contains(id) && !InPersonalInventory(item) &&
            !_pendingDedicatedBootstrapSpawns.TryGet(id, out _) &&
            !_pendingBootstrapMemberships.TryGet(id, out _);

        private static void ObserveConfirmedRodWear(ItemEntry entry, uint revision, float expectedHealth)
        {
            if (entry?.Item is ShipItemFishingRod rod && entry.PrefabIndex == SwapLureWire.RodPrefab &&
                rod.health.Equals(expectedHealth) && revision > entry.ConfirmedRodWearRevision)
                entry.ConfirmedRodWearRevision = revision;
        }

        internal bool TryGetLureRodRevisions(uint id, ShipItemFishingRod rod, out uint tracked, out uint wear)
        {
            tracked = wear = 0;
            if (!SwapLureWire.ValidId(id) || rod == null || _tombstones.Contains((int)id) ||
                Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger?.IsTombstoned(id) == true ||
                !_byInstanceId.TryGetValue((int)id, out var entry) || entry == null ||
                !BetterFishingLureContract.MatchesRodBody(id, rod, entry.InstanceId,
                    entry.PrefabIndex == SwapLureWire.RodPrefab, entry.Item) || !IsCurrentItemEntry(entry)) return false;
            tracked = GetTrackedRevision((int)id);
            wear = entry.ConfirmedRodWearRevision;
            return true;
        }

        internal void ObserveLureProjectionWear(uint id, ShipItemFishingRod rod, uint revision, float health)
        {
            // Keep the witness with the live ItemEntry, not the scope-specific visual cache.
            // That cache is cleared on leadership changes even if the native body survives.
            if (TryGetLureRodRevisions(id, rod, out _, out _))
                ObserveConfirmedRodWear(_byInstanceId[(int)id], revision, health);
        }

        internal uint GetTrackedRevision(int instanceId)
        {
            if (instanceId <= 0) return 1u;
            uint best = 1u;
            if (_seededServerRevisions.TryGetValue(instanceId, out uint seeded) && seeded > best)
                best = seeded;
            if (_byInstanceId.TryGetValue(instanceId, out var entry) && entry != null)
            {
                if (entry.Revision > best) best = entry.Revision;
                if (entry.Gate.Version > best) best = entry.Gate.Version;
            }
            return best;
        }

        // A follower may retain its role while the server changes its bubble route.
        internal void OnKeepsakeHandRouteChanged()
        {
            for (int i = 0; i < _items.Count; i++)
                if (_items[i] != null) _items[i].ConfirmedLocalHand = false;
            if (!SessionGateway.IsBubbleMember()) return;
            var held = HeldItem() as ShipItem;
            if (held == null || !LocalHand(held) || InPersonalInventory(held) || !SailorsKeepsakesCompat.IsQualifiedJar(held)) return;
            int id = InstanceIdOf(held);
            if (!_hostIds.Contains(id) || _localClaimed.Contains(id)) return;
            _pendingPickupReassert[held] = BoatLocator.IndexOf(LocalPlayerBoat() ?? held.currentActualBoat);
        }

        public void OnBubbleAuthorityChanged(bool isLeader)
        {
            foreach (var pending in _pendingDynamic)
                pending.Gate.RetireRoute();
            ClearPendingCrateRequests();
            _deferredAcceptedRequests.Clear();
            ClearOrphanHandWatchdog();
            InvalidateLooseCache();
            ItemComponents.ClearSpyglassTargets();
            ClearRemoteBroomStates();
            for (int i = 0; i < _items.Count; i++)
            {
                var entry = _items[i];
                // The old publisher's confirmation cannot survive into a new authority scope.
                if (entry != null) entry.ConfirmedLocalHand = false;
                var item = entry?.Item;
                if (item is ShipItemBroom && !LocalHand(item))
                    item.held = null;
            }
            if (isLeader)
            {
                _pendingPickupReassert.Clear();
                _pendingStates.Clear();
                _pendingSpawns.Clear();
                _pendingSpawnPassRemaining = 0;
                _spawnWait.Clear();
                _solidCargo.Clear();
                HeldProbe.Release();
                uint myNetId = SessionGateway.LocalNetId();
                for (int i = 0; i < _items.Count; i++)
                {
                    var e = _items[i];
                    if (e.InstanceId > 0) _hostIds.Add(e.InstanceId);
                    uint tracked = GetTrackedRevision(e.InstanceId);
                    if (tracked > e.Revision) e.Revision = tracked;
                    e.PuppetSettled = false;
                    e.PuppetSettledWorld = false;
                    e.ClientFloatingOnCrest = false;
                    e.ClientFloatChecked = false;
                    e.ClientFloatProbeTries = 0;
                    e.WasActive = false;
                    e.HasHostSentPose = false;
                    if (!KnownServerItem(e.InstanceId)) e.HasHostSentSpawn = false;
                    e.HaveLast = false;
                    e.DeferredFarSync = false;
                    e.FarQuietSeconds = 0f;
                    e.ActiveQuietSeconds = 0f;
                    if (e.Item != null && (e.HolderNetId == 0 || e.HolderNetId == myNetId) &&
                        !IsBeltProjectionPending(e.InstanceId) && !PreserveStoredItemOnPromotion(e))
                    {
                        ReleaseNativeContainerReplica(e);
                        var irb = SafeItemRigidbody(e.Item);
                        if (ShouldSkipPromotionPhysics(e.Item, irb))
                        {
                            if (LocalHand(e.Item))
                                ReleaseLocallyHeldPuppetToVanilla(e, irb);
                        }
                        else if (DeckAuthorityHeld(e) || HasPendingDynamicForPromotion(e))
                            SetPuppet(e, true, irb);
                        else
                        {
                            SetPuppet(e.Item, false, releaseToVanilla: true);
                            RefreshNativeDeckRange(e.Item, irb);
                        }
                    }
                }
                ProcessPendingDynamic();
                PublishUnansweredItems();
                _refreshTimer = 2f;
            }
            else
            {
                OnPendingDynamicDemoted();
                _pendingDedicatedManifest = false;
                SendUnpublishedItems();
                _blockedDeckSpawns.Clear();
                _authorSpawnRetries.Clear();
                _hostHeldFromBelt.Clear();
                // Only local pointer/belt tracking survives demotion. Remote
                // hand mappings and source poses belong to the old authority.
                DedicatedItemPolicy.RetainOwnHandTracking(_localHeld, SessionGateway.LocalNetId(), _poseScratch);
                var localHeldNow = HeldItem() as ShipItem;
                if (localHeldNow != null && !InPersonalInventory(localHeldNow))
                {
                    _localHeld[localHeldNow] = SessionGateway.LocalNetId();
                    _pendingPickupReassert[localHeldNow] = BoatLocator.IndexOf(LocalPlayerBoat() ?? localHeldNow.currentActualBoat);
                }
                for (int i = 0; i < _items.Count; i++)
                {
                    var e = _items[i];
                    e.HasHostSentSpawn = false;
                    if (e.HeldSample != null) ClearClientHeldPose(e);
                    if (e.InstanceId > 0) _hostIds.Add(e.InstanceId);
                }
                if (_baselineReady && SessionGateway.IsConnected())
                    SendReadyPing();
            }
        }

        private readonly Dictionary<ShipItem, uint> _localHeld = new Dictionary<ShipItem, uint>();
        private readonly List<ShipItem> _poseScratch = new List<ShipItem>();
        private readonly List<PendingDynamicRelease> _pendingDynamic = new List<PendingDynamicRelease>();
        private readonly DeferredAcceptedRequestQueue<ItemEntry, ShipItem, LiteNetLib.NetPeer> _deferredAcceptedRequests =
            new DeferredAcceptedRequestQueue<ItemEntry, ShipItem, LiteNetLib.NetPeer>();
        private readonly HashSet<AcceptedRequestActorItemKey> _deferredAcceptedBlockedScratch =
            new HashSet<AcceptedRequestActorItemKey>();
        private PendingDropBaselineRequestGate _pendingDropBaselineGate;
        private ItemMembershipReconcileRequest _expiredInteractionRecovery;
        private PendingDropRouteKey _expiredInteractionRecoveryRoute;
        private readonly HashSet<ShipItem> _suppressNextDrop = new HashSet<ShipItem>();
        private bool _pendingDedicatedManifest;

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
        // Dedicated client: authoritative ItemRevision values seeded from JoinBootstrap / ColdWakeup manifests.
        private readonly Dictionary<int, uint> _seededServerRevisions = new Dictionary<int, uint>();
        // Dedicated client: belt items whose shared IDs were reassigned during offline rejoin before CatchUpAck.
        private readonly List<ItemRequestMsg> _deferredDedicatedBeltConsumes = new List<ItemRequestMsg>();
        private readonly DeferredBootstrapSpawns<PendingBootstrapMembership> _pendingBootstrapMemberships =
            new DeferredBootstrapSpawns<PendingBootstrapMembership>(JoinBootstrapCodec.LegacyMaxItems);

        // Only a validated Dedicated/Embedded login can widen these lazy queues. Classic P2P
        // and connections to older servers keep their historical gameplay limits.
        internal void SetWorldSnapshotItemBudget(bool largeWorld)
        {
            int budget = JoinBootstrapCodec.ItemLimit(largeWorld);
            _pendingSpawns.SetCapacity(budget);
            _pendingBootstrapMemberships.SetCapacity(budget);
            _pendingDedicatedBootstrapSpawns.SetCapacity(budget);
            _projectionLosses.SetCapacity(budget);
        }
        private float _nextBootstrapMembershipRetry;
        private ItemMembershipReconcileRequest _bootstrapMembershipResync;

        private sealed class PendingBootstrapMembership
        {
            internal ShipItem Item;
            internal bool HasCrate, HasCargo, ProxyWasReady;
            internal int CrateId, CargoPort, DaysInStorage, Faults;
            internal SailwindCoop.WorldServer.ItemRecord ShoreAnchor;
        }

        private GoPointer _gp;
        private readonly HashSet<int> _rejectedPoseLogged = new HashSet<int>();
        private static FieldInfo _fBoatCachedItems;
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
        private bool _baselineReady;
        internal bool BaselineReady => _baselineReady;     // local world finished loading its save items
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
        // Dedicated bubble leader: member bulk trade purchases destined for a personal port cart.
        // Never inserted into the leader's own CargoCarrier.cargo; BroadcastSpawn carries the port.
        private readonly Dictionary<ShipItem, int> _authoredPersonalCartPorts = new Dictionary<ShipItem, int>();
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
                    long age = _clock.ServerTick - _lastEventTick;
                    if (age < 0) age = 0;
                    last = _last + " " + age + "ms";
                }
                return _items.Count + " pcs, held " + _localHeld.Count + " · " + last;
            }
        }

        internal ItemSync(NetClock clock, NetRegistry registry)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            Instance = this;
            ForcedHandDrop.OnSuppressedShipItemDrop = NotifyForcedLocalDrop;
        }

        /// <summary>The item in the local hand, or null.</summary>
        internal ShipItem LocalHeldItem => HeldItem() as ShipItem;
        internal bool HasLocalHeldPickupable => HeldItem() != null;

        /// <summary>Synced items no player holds or carries in a slot: the ones that can fly
        /// (<see cref="PlayerKnockdown"/>).</summary>
        internal void CollectLoose(List<ShipItem> into)
        {
            into.Clear();
            int frame = Time.frameCount;
            bool isHost = SessionGateway.IsBubbleLeader();
            bool isClient = !isHost && SessionGateway.IsBubbleMember();
            if (_looseCacheFrame == frame && _looseCacheLeader == isHost && _looseCacheMember == isClient)
            {
                for (int i = 0; i < _looseFrameCache.Count; i++)
                {
                    var cached = _looseFrameCache[i];
                    if (IsLooseProjectileItem(cached))
                        into.Add(cached);
                }
                return;
            }

            _looseFrameCache.Clear();
            _looseCacheFrame = frame;
            _looseCacheLeader = isHost;
            _looseCacheMember = isClient;
            float now = isHost ? Time.time : 0f;
            for (int i = 0; i < _items.Count; i++)
            {
                var e = _items[i];
                if (e.HolderNetId != 0 || e.InventorySlot >= 0) continue;
                if (isClient && (e.PuppetSettled || e.ClientFloatingOnCrest || e.NativeContainerReplica)) continue;
                if (isClient && e.RemotePose != null &&
                    (e.RemotePose.CrateId != 0 || e.RemotePose.CargoPort >= 0 || e.RemotePose.Attached || e.RemotePose.Nailed))
                    continue;
                if (isHost && !e.HostMoving && now >= e.HostMovingUntil) continue;
                if (e.Item == null || InStove(e)) continue;
                if (!IsLooseProjectileItem(e.Item, e.Saveable)) continue;
                _looseFrameCache.Add(e.Item);
                into.Add(e.Item);
            }
        }

        /// <summary>True only when an item is genuinely loose in the world (not held, stored in a
        /// crate/cart/belt/box/stove, attached to a surface/hook, nailed, unsold, or hidden on layer 26).</summary>
        internal static bool IsLooseProjectileItem(ShipItem item, SaveablePrefab saveable = null)
        {
            if (item == null || !ReferenceEquals(item.held, null) || !item.gameObject.activeInHierarchy) return false;
            if (!item.sold || item.nailed || item.gameObject.layer == 26) return false;
            var irb = item.itemRigidbodyC;
            if (irb == null || irb.attached || irb.inStove || irb.GetCurrentBox() != null || irb.GetCurrentInventorySlot() != null)
                return false;
            if (saveable == null)
            {
                saveable = item.Getsaveable();
                if (saveable == null) saveable = item.GetComponent<SaveablePrefab>();
            }
            if (saveable != null && saveable.currentCrateId != 0) return false;
            if (ItemComponents.InStove(item)) return false;
            try
            {
                if (item.GetCurrentInventorySlot() >= 0) return false;
            }
            catch { return false; }
            return true;
        }

        /// <summary>Normalizes the shifting world root to <c>null</c> so callers treat world-parented
        /// transforms identically to unparented ones (via <see cref="CoordSpace"/> real coordinates).</summary>
        internal static Transform FrameOf(Transform parent)
        {
            if (parent == null) return null;
            Transform world = Refs.shiftingWorld != null
                ? Refs.shiftingWorld
                : (FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null);
            return ReferenceEquals(parent, world) ? null : parent;
        }

        internal void SetSaveBaseline(IEnumerable<SavePrefabData> saved)
        {
            ClearDeferredBootstrapSpawns();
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
            _blockedDeckSpawns.Clear();
            _deferredAcceptedRequests.Clear();
            ClearDeferredBootstrapSpawns();
            _lastLoadedSaveIdentity.Clear();
            _lastKnownSharedIds.Clear();
            _hasLoadedWorldBaseline = false;
            _saveIdentity.Clear();
            _seededServerRevisions.Clear();
        }

        private readonly HashSet<int> _serverBeltIds = new HashSet<int>();

        private static bool IsServerBeltIdentity(int id)
            => id > 0 && SessionGateway.IsDedicatedActive &&
               (ItemOwnership.HasRecord(id) ||
                Instance?._serverBeltIds.Contains(id) == true ||
                ItemDedicatedBridge.IsAuthoritativeLiveItem(id) ||
                (Instance != null && (Instance._hostIds.Contains(id) || Instance._byInstanceId.ContainsKey(id))));

        internal void SeedServerBeltIds(IList<SailwindCoop.WorldServer.ItemRecord> items, Guid holder)
        {
            _serverBeltIds.Clear();
            _pendingBeltProjections.Clear();
            _activeBeltRepairRuns.Clear();
            if (items == null || holder == Guid.Empty) return;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item != null && item.ItemId > 0u && item.ItemId <= int.MaxValue &&
                    item.Placement == SailwindCoop.WorldServer.ItemPlacementKind.PlayerBelt &&
                    item.HolderPlayerId == holder)
                {
                    _serverBeltIds.Add((int)item.ItemId);
                    if (item.ItemRevision != 0 && item.SlotKey < 5 && item.PrefabIndex > 0)
                        _pendingBeltProjections[(int)item.ItemId] = item;
                }
            }
        }

        internal void SeedBootstrapItemRevisions(IList<SailwindCoop.WorldServer.ItemRecord> items)
        {
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null || item.Placement == SailwindCoop.WorldServer.ItemPlacementKind.Tombstone ||
                    item.ItemId == 0u || item.ItemId > int.MaxValue)
                    continue;
                int id = (int)item.ItemId;
                uint rev = Math.Max(1u, item.ItemRevision);
                if ((!_seededServerRevisions.TryGetValue(id, out uint saved) || rev >= saved) &&
                    (!_byInstanceId.TryGetValue(id, out var current) || current.Revision <= rev))
                    EconomyOverhaulCompat.ReceiveCondition(id, item.PrefabIndex, item.ExtraValues);
                if (!_seededServerRevisions.TryGetValue(id, out uint prev) || rev > prev)
                    _seededServerRevisions[id] = rev;
                if (_byInstanceId.TryGetValue(id, out ItemEntry live) && live != null && rev > live.Revision)
                    live.Revision = rev;
            }
        }

        private static void ConvertBodyLocalToHullLocal(
            Transform boat,
            ushort boatIndex,
            Vector3 bodyLocalPos,
            Quaternion bodyLocalRot,
            out Vector3 hullLocalPos,
            out Quaternion hullLocalRot)
        {
            Quaternion safeBodyLocalRot = SailwindCoop.WorldServer.WorldPortCatalog.NormalizeOrIdentity(bodyLocalRot);
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (boat != null && body != null)
            {
                Vector3 worldPos = body.TransformPoint(bodyLocalPos);
                Quaternion worldRot = body.rotation * safeBodyLocalRot;
                hullLocalPos = boat.InverseTransformPoint(worldPos);
                hullLocalRot = SailwindCoop.WorldServer.WorldPortCatalog.NormalizeOrIdentity(
                    Quaternion.Inverse(boat.rotation) * worldRot);
                return;
            }

            int prefabIndex = boatIndex;
            var bubbles = Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles;
            if (bubbles != null && bubbles.TryGetKnownVesselState(boatIndex, out var vesselState) &&
                vesselState != null && vesselState.PrefabIndex > 0)
            {
                prefabIndex = vesselState.PrefabIndex;
            }
            SailwindCoop.WorldServer.WorldPortCatalog.ConvertBodyLocalToHullLocal(
                prefabIndex, bodyLocalPos, safeBodyLocalRot, out hullLocalPos, out hullLocalRot);
        }

        private bool ColdDeckProjectionSuperseded(ItemManifestDto row, int id, uint revision, bool handoverRestore)
            => handoverRestore ? ConfirmedHandoverRevision(id) > revision :
                DedicatedItemPolicy.Superseded(Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger,
                    row.ItemId, revision, GetTrackedRevision(id));

        internal void ReconcileColdWakeupDeckItems(ushort boatIndex, Transform boat, ItemManifestDto[] deckItems, bool handoverRestore = false)
        {
            if (boatIndex == 0 || boat == null || deckItems == null ||
                NativeLampSession?.CanReconcileNativeFixtureDeck == false)
                return;

            Transform body = BoatSync.ResolveSaveableBody(boat);
            var manifestById = new Dictionary<int, ItemManifestDto>(deckItems.Length);
            for (int i = 0; i < deckItems.Length; i++)
            {
                ItemManifestDto dm = deckItems[i];
                if (dm == null || dm.ItemId == 0u || dm.ItemId > int.MaxValue) continue;
                int id = (int)dm.ItemId;
                manifestById[id] = dm;
                if (BlocksNativeLampLegacyItem(id)) continue;
                uint rev = Math.Max(1u, dm.ItemRevision);
                if (!_seededServerRevisions.TryGetValue(id, out uint existingRev) || rev > existingRev)
                    _seededServerRevisions[id] = rev;
                _hostIds.Add(id);
            }

            var represented = new HashSet<int>();
            List<SavePrefabData> cachedList = null;
            try
            {
                if (_fBoatCachedItems == null)
                    _fBoatCachedItems = typeof(BoatLocalItems).GetField("cachedItems", BindingFlags.NonPublic | BindingFlags.Instance);
                BoatLocalItems localItems = boat.GetComponent<BoatLocalItems>();
                if (localItems == null) localItems = boat.GetComponentInChildren<BoatLocalItems>(true);
                if (localItems == null) localItems = boat.GetComponentInParent<BoatLocalItems>();
                if (localItems != null && _fBoatCachedItems != null)
                {
                    cachedList = _fBoatCachedItems.GetValue(localItems) as List<SavePrefabData>;
                    if (cachedList != null)
                    {
                        bool truncated = deckItems.Length >= VesselManifestDto.MaxItems;
                        for (int i = cachedList.Count - 1; i >= 0; i--)
                        {
                            SavePrefabData spd = cachedList[i];
                            if (spd == null || BlocksNativeLampLegacyItem(spd.instanceId)) continue;
                            if (manifestById.TryGetValue(spd.instanceId, out ItemManifestDto dm))
                            {
                                // A private belt item or an already live copy must
                                // not return as a second loose item when Unity unpacks.
                                int cachedId = spd.instanceId;
                                if (spd.crateId == 0 && !CoopProfile.IsPersonalBelt(spd) &&
                                    (_serverBeltIds.Contains(cachedId) || _tombstones.Contains(cachedId) ||
                                     (_byInstanceId.TryGetValue(cachedId, out var existing) &&
                                      existing?.Item != null && existing.Item.gameObject.activeInHierarchy &&
                                      existing.PrefabIndex == spd.prefabIndex)))
                                {
                                    cachedList.RemoveAt(i);
                                    continue;
                                }
                                represented.Add(cachedId);
                                if (spd.prefabIndex != dm.PrefabIndex || spd.crateId != 0 ||
                                    CoopProfile.IsPersonalBelt(spd) ||
                                    ColdDeckProjectionSuperseded(dm, cachedId, Math.Max(1u, dm.ItemRevision), handoverRestore))
                                    continue;
                                spd.position = dm.LocalPos;
                                Quaternion safeLocalRot = SailwindCoop.WorldServer.WorldPortCatalog.NormalizeOrIdentity(dm.LocalRot);
                                spd.rotation = body != null ? body.rotation * safeLocalRot : safeLocalRot;
                                if (_restoringItems.TryGetValue(cachedId, out var savedSold) &&
                                    savedSold.Revision == Math.Max(1u, dm.ItemRevision) && savedSold.PrefabIndex == dm.PrefabIndex &&
                                    savedSold.Frame == CoordFrame.Boat && savedSold.BoatIndex == boatIndex)
                                    spd.isSold = savedSold.Sold;
                                spd.isNailed = dm.Nailed;
                                spd.itemHealth = dm.Health;
                                spd.itemAmount = dm.Amount;
                            }
                            else if (!handoverRestore && !truncated && spd.instanceId > 0 && spd.crateId == 0 &&
                                !CoopProfile.IsPersonalBelt(spd) && !_restoringItems.ContainsKey(spd.instanceId) &&
                                !_blockedDeckSpawns.ContainsKey(spd.instanceId))
                            {
                                cachedList.RemoveAt(i);
                            }
                        }
                        if (cachedList.Count == 0)
                        {
                            ClearEmptyBoatItemsCache(localItems);
                            cachedList = null;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ItemSync] ReconcileColdWakeupDeckItems cache sync: " + e.Message);
            }

            RefreshItems(force: true);
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                for (int i = 0; i < deckItems.Length; i++)
                {
                    ItemManifestDto dm = deckItems[i];
                    if (dm == null || dm.ItemId == 0u || dm.ItemId > int.MaxValue) continue;
                    int id = (int)dm.ItemId;
                    uint rev = Math.Max(1u, dm.ItemRevision);
                    if (BlocksNativeLampLegacyItem(id) || _serverBeltIds.Contains(id) || _localClaimed.Contains(id) || _tombstones.Contains(id) ||
                        ColdDeckProjectionSuperseded(dm, id, rev, handoverRestore)) continue;

                    ConvertBodyLocalToHullLocal(boat, boatIndex, dm.LocalPos, dm.LocalRot, out Vector3 hullPos, out Quaternion hullRot);
                    bool hasSoldSnapshot = _restoringItems.TryGetValue(id, out var soldSnapshot) &&
                        soldSnapshot.Revision == rev && soldSnapshot.PrefabIndex == dm.PrefabIndex &&
                        soldSnapshot.Frame == CoordFrame.Boat && soldSnapshot.BoatIndex == boatIndex;

                    _byInstanceId.TryGetValue(id, out ItemEntry live);
                    bool hasLive = live?.Item != null;
                    bool spawn = DedicatedItemPolicy.ReserveColdDeckSpawn(represented, id, hasLive,
                        !_baselineReady || _pendingDedicatedBootstrapSpawns.TryGet(id, out _));
                    if (hasLive)
                    {
                        if (live.PrefabIndex != dm.PrefabIndex || PlacementPending(live)) continue;
                        if (handoverRestore || rev > live.Revision) live.Revision = rev;
                        bool wasParked = live.ParkedRemoteHand;
                        if (!LocalHand(live.Item) && live.Item.held == null && !InPersonalInventory(live.Item) && CrateIdOf(live) == 0)
                        {
                            if (wasParked)
                            {
                                live.ParkedRemoteHand = false;
                                live.HasHostSentPose = false;
                            }
                            Vector3 expectedWorldPos = boat.TransformPoint(hullPos);
                            Quaternion expectedWorldRot = boat.rotation * hullRot;
                            bool alreadyInPlace = !wasParked && live.Item.currentActualBoat == boat &&
                                live.Item.transform.parent == boat && live.Item.currentWalkCol != null &&
                                (live.Item.transform.position - expectedWorldPos).sqrMagnitude <= 0.0004f &&
                                (Quaternion.Angle(live.Item.transform.rotation, expectedWorldRot) <= 1.0f ||
                                 (IsHanging(live.Item) && HasVerifiedNativeLampHook(live.Item, ReadVanillaLampSocketClaim(live.Item))));
                            if (alreadyInPlace)
                            {
                                ApplyScalarState(live.Item, dm.Amount, dm.Health, sold: hasSoldSnapshot ? soldSnapshot.Sold : live.Item.sold, dm.Nailed);
                            }
                            else
                            {
                                ApplyWirePose(
                                    live.Item,
                                    CoordFrame.Boat,
                                    boatIndex,
                                    hullPos,
                                    hullRot,
                                    Vector3.zero,
                                    dm.Amount,
                                    dm.Health,
                                    sold: hasSoldSnapshot ? soldSnapshot.Sold : live.Item.sold,
                                    dm.Nailed,
                                    held: wasParked);
                            }
                            ObserveConfirmedRodWear(live, rev, dm.Health);
                            if (wasParked) FinishBootstrapMembershipVisual(live.Item, 0, -1, forceRestore: true);
                        }
                    }
                    else if (spawn)
                    {
                        ShipItem spawned = SpawnClientItem(
                            id,
                            dm.PrefabIndex,
                            CoordFrame.Boat,
                            boatIndex,
                            hullPos,
                            hullRot,
                            dm.Amount,
                            dm.Health,
                            sold: !hasSoldSnapshot || soldSnapshot.Sold,
                            dm.Nailed);
                        if (spawned != null)
                        {
                            EnsureBoatParentState(spawned, boatIndex);
                            ItemEntry bound = BindClientSpawn(spawned, id, dm.PrefabIndex, confirmedGrant: true);
                            if (bound != null && rev > bound.Revision)
                                bound.Revision = rev;
                            if (ReferenceEquals(bound?.Item, spawned)) ObserveConfirmedRodWear(bound, rev, dm.Health);
                        }
                        else if (!handoverRestore && SessionGateway.IsDedicatedActive)
                        {
                            DeferBootstrapSpawn(new ItemRecord
                            {
                                ItemId = dm.ItemId, PrefabIndex = dm.PrefabIndex, ItemRevision = rev,
                                Placement = ItemPlacementKind.VesselDeck, LocalPos = dm.LocalPos, LocalRot = dm.LocalRot,
                                Health = dm.Health, Amount = dm.Amount, Nailed = dm.Nailed,
                                IsSold = !hasSoldSnapshot || soldSnapshot.Sold
                            }, CoordFrame.Boat, boatIndex, 0, ItemAncestorIssue.None);
                        }
                    }
                }

                if (!handoverRestore && deckItems.Length < VesselManifestDto.MaxItems)
                {
                    var staleBoatItems = new List<ItemEntry>();
                    for (int i = 0; i < _items.Count; i++)
                    {
                        ItemEntry e = _items[i];
                        if (e == null || e.Item == null || e.InstanceId <= 0) continue;
                        if (manifestById.ContainsKey(e.InstanceId) || _serverBeltIds.Contains(e.InstanceId) ||
                            _blockedDeckSpawns.ContainsKey(e.InstanceId) || _restoringItems.ContainsKey(e.InstanceId) ||
                            BlocksNativeLampLegacyItem(e.InstanceId) || PlacementPending(e)) continue;
                        if (LocalHand(e.Item) || e.Item.held != null || InPersonalInventory(e.Item)) continue;
                        if (CrateIdOf(e) != 0 || InStove(e) || IsOperationCreated(e.Item)) continue;
                        if (e.Item.currentActualBoat == boat || e.Item.transform.IsChildOf(boat))
                            staleBoatItems.Add(e);
                    }
                    for (int i = 0; i < staleBoatItems.Count; i++)
                    {
                        ItemEntry dead = staleBoatItems[i];
                        RemoveCachedLocalItem(dead.InstanceId);
                        _destroyingItems.Add(dead.Item);
                        DestroyClientEntry(dead, dead.InstanceId);
                    }
                }
                if (!_receivingClientLifecycle) FinishClientLifecycle();
            }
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
            if (!SessionGateway.IsDedicatedActive) return;
            ReleaseClientHandsAndControlsForRejoin();
            ClearDeckRecovery();

            PreserveHostIdsForOfflineRejoin();
            ClearItemProjectionLosses();
            ClearLegacyMissionContinuations();
            ClearDeferredBootstrapSpawns();
            _restoringItems.Clear();
            _tombstones.Clear();
            _serverEvicted.Clear();
            _givenItems.Clear();
            ClearAuthoritativeCargoAge();
            _hostIds.Clear();
            _pendingSpawns.Clear();
            _pendingSpawnPassRemaining = 0;
            _pendingDedicatedManifest = false;
            _blockedDeckSpawns.Clear();
            _authorSpawnRetries.Clear();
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
            _deferredDedicatedBeltConsumes.Clear();
            _pendingBootstrapMemberships.Clear();
            _nextBootstrapMembershipRetry = 0f;
            _bootstrapMembershipResync = default;
            ClearPendingCrateRequests();
            _baselineItems.Clear();
            _pendingHeldItem = null;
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
            if (!SessionGateway.IsDedicatedActive)
                SendReadyPing();
            Plugin.Logger.LogInfo("[ItemSync] Prepared in-place rejoin (" + _items.Count + " live items, " +
                                  _saveIdentity.Count + " baseline identities)");
        }

        // Direct WorldServer snapshots can arrive before a distant hull is materialized.
        // Keep them across leader changes, but cancel on despawn and full rejoin.
        private readonly Dictionary<int, SpawnObjectMsg> _restoringItems = new Dictionary<int, SpawnObjectMsg>();
        private float _nextRestoreCheck;

        private void QueueRestoredItem(SpawnObjectMsg msg)
        {
            ReviveTombstone(msg.InstanceId);
            _serverEvicted.Remove(msg.InstanceId);
            _restoringItems[msg.InstanceId] = msg;
            if (!_seededServerRevisions.TryGetValue(msg.InstanceId, out uint rev) || rev < msg.Revision)
                _seededServerRevisions[msg.InstanceId] = msg.Revision;
            _nextRestoreCheck = 0f;
        }

        internal static SailwindCoop.WorldServer.ItemPlacementKind ResolveRestoredItemPlacement(SpawnObjectMsg msg)
        {
            if (msg.Attached) return SailwindCoop.WorldServer.ItemPlacementKind.Fixture;
            if (msg.CrateId > 0) return SailwindCoop.WorldServer.ItemPlacementKind.Container;
            return msg.Frame == CoordFrame.World
                ? SailwindCoop.WorldServer.ItemPlacementKind.WorldShore
                : SailwindCoop.WorldServer.ItemPlacementKind.VesselDeck;
        }

        private void FlushRestoredItems()
        {
            if (!_baselineReady || _restoringItems.Count == 0 || Time.unscaledTime < _nextRestoreCheck) return;
            _nextRestoreCheck = Time.unscaledTime + 0.25f;
            var ready = new Dictionary<ushort, List<SailwindCoop.WorldServer.ItemRecord>>();
            foreach (var msg in _restoringItems.Values)
            {
                if (BlocksNativeLampLegacyItem(msg.InstanceId) || BlocksNativeLampLegacyItem(msg.CrateId)) continue;
                if (!ready.TryGetValue(msg.BoatIndex, out var batch))
                {
                    bool available = msg.Frame == CoordFrame.World ? CoordSpace.Ready : BoatLocator.FindByIndex(msg.BoatIndex) != null;
                    batch = available ? new List<SailwindCoop.WorldServer.ItemRecord>() : null;
                    ready.Add(msg.BoatIndex, batch);
                }
                if (batch == null) continue;
                batch.Add(DirectItemRestoreRecord.FromSnapshot(msg, ResolveRestoredItemPlacement(msg)));
            }
            bool restoredAny = false;
            foreach (var pair in ready)
            {
                if (pair.Value == null) continue;
                // Dictionary slot reuse can reorder a batch after a previous despawn.
                int Depth(uint parent)
                {
                    int depth = 0;
                    while (parent != 0 && depth < 8 && _restoringItems.TryGetValue((int)parent, out var item))
                    {
                        parent = (uint)item.CrateId;
                        depth++;
                    }
                    return depth;
                }
                pair.Value.Sort((a, b) => Depth(a.ParentItemId).CompareTo(Depth(b.ParentItemId)));
                ReconcileDedicatedBootstrapItemsInPlace(pair.Value, restoredBoat: pair.Key, incremental: true);
                foreach (var rec in pair.Value) _restoringItems.Remove((int)rec.ItemId);
                restoredAny = true;
            }
            if (restoredAny && SessionGateway.IsDedicatedActive)
                ItemOwnership.Refresh();
        }

        internal void ReconcileDedicatedBootstrapItemsInPlace(
            IList<SailwindCoop.WorldServer.ItemRecord> bootstrapItems,
            IList<SailwindCoop.WorldServer.VesselRecord> bootstrapVessels = null,
            Guid localPlayerId = default, ushort restoredBoat = 0, bool incremental = false, bool retryDeferred = false)
        {
            if (!SessionGateway.IsDedicatedActive) return;
            if (!incremental)
            {
                PrepareInPlaceRejoin();
                _seededServerRevisions.Clear();
                _hostIds.Clear();
                _saveIdentity.Clear();
                _lastLoadedSaveIdentity.Clear();
                _lastKnownSharedIds.Clear();
                _hasLoadedWorldBaseline = true;
            }
            SeedBootstrapItemRevisions(bootstrapItems);
            if (!incremental)
                ReconcileOwnServerBelt(bootstrapItems, localPlayerId);

            var vesselBoatById = new Dictionary<Guid, ushort>();
            if (bootstrapVessels != null)
            {
                for (int i = 0; i < bootstrapVessels.Count; i++)
                {
                    var v = bootstrapVessels[i];
                    if (v != null && v.VesselId != Guid.Empty && v.BoatIndex > 0)
                        vesselBoatById[v.VesselId] = v.BoatIndex;
                }
            }

            var itemById = new Dictionary<uint, ItemRecord>();
            var ancestryWalk = new HashSet<uint>();
            var sharedItems = new List<SailwindCoop.WorldServer.ItemRecord>();
            if (bootstrapItems != null)
            {
                for (int i = 0; i < bootstrapItems.Count; i++)
                {
                    var item = bootstrapItems[i];
                    if (item == null || item.ItemId == 0u || item.ItemId > int.MaxValue)
                        continue;
                    // Custody/retirement rows still participate in ancestry even
                    // though they must not be instantiated as shared loose items.
                    itemById[item.ItemId] = item;
                    if (item.Placement == ItemPlacementKind.Tombstone ||
                        item.Placement == SailwindCoop.WorldServer.ItemPlacementKind.PlayerBelt ||
                        (!retryDeferred && item.Placement == SailwindCoop.WorldServer.ItemPlacementKind.PlayerHand &&
                         (localPlayerId == Guid.Empty || item.HolderPlayerId != localPlayerId)))
                        continue;

                    sharedItems.Add(item);
                    int id = (int)item.ItemId;
                    _hostIds.Add(id);
                    _saveIdentity.Add(id, item.PrefabIndex);
                    _lastLoadedSaveIdentity.Add(id, item.PrefabIndex);
                    _lastKnownSharedIds.Add(id);
                }
            }

            int removedCached = 0;
            if (!incremental)
            {
                PruneUnsharedItems();
                removedCached = RemoveCachedItemsNotShared();
            }
            RefreshItems(force: true);

            int spawnedCount = 0;
            int updatedCount = 0;
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int i = 0; i < sharedItems.Count; i++)
                    {
                        var rec = sharedItems[i];
                        bool isContainerPass = rec.Placement == SailwindCoop.WorldServer.ItemPlacementKind.Container || rec.ParentItemId != 0u;
                        if ((pass == 0) == isContainerPass)
                            continue;

                        CoordFrame frame = restoredBoat == 0 ? CoordFrame.World : CoordFrame.Boat;
                        ushort boatIndex = restoredBoat;
                        ItemAncestorIssue ancestryIssue = ItemAncestorIssue.None;
                        ClientBootstrapSynthesizer.DecodeItemMetadataKey(rec.SceneKey, out int metaParentObj, out _);
                        int spatialParentObj = metaParentObj;
                        DeferredBootstrapItem deferred = null;
                        if (retryDeferred)
                        {
                            int deferredId = (int)rec.ItemId;
                            if (!_pendingDedicatedBootstrapSpawns.TryGet(deferredId, out deferred) ||
                                !ReferenceEquals(rec, deferred.Record)) continue;
                            if (SupersededBootstrapSpawn(deferredId, deferred))
                            {
                                CancelDeferredPlacement(deferredId, deferred);
                                continue;
                            }
                            frame = deferred.Frame;
                            boatIndex = deferred.Boat;
                            spatialParentObj = deferred.SpatialParent;
                            ancestryIssue = deferred.AncestorIssue;
                        }
                        else if (!incremental)
                            ResolveDedicatedBootstrapItemFrame(rec, vesselBoatById, itemById, ancestryWalk,
                                out frame, out boatIndex, out spatialParentObj, out ancestryIssue);
                        else if (rec.ParentItemId != 0)
                            ancestryIssue = ItemGraphAnalyzer.TraceRoot(rec, itemById, ancestryWalk).Issue;

                        int cargoPort = BootstrapCarrierId(rec);
                        int desiredCrate = BootstrapCrateId(rec);
                        bool isDirectHouseItem = frame == CoordFrame.World &&
                            metaParentObj > 0 &&
                            SailwindCoop.WorldServer.WorldPortCatalog.IsHouseSceneIndex((ushort)metaParentObj);
                        SaveableObject houseSo = null;
                        Vector3 wirePos = rec.LocalPos;
                        Quaternion wireRot = rec.LocalRot;
                        bool spatialReady;
                        if (desiredCrate > 0)
                        {
                            // A child's cached offset can belong to a different
                            // ship. Stage at the exact current replica of its
                            // crate; the native container owns the final pose.
                            spatialReady = TryGetBootstrapCrateStage(desiredCrate, ancestryIssue, out frame, out boatIndex,
                                out wirePos, out wireRot);
                        }
                        else
                        {
                            spatialReady = ancestryIssue == ItemAncestorIssue.None &&
                                BootstrapSpatialReady(frame, boatIndex, spatialParentObj, out houseSo);
                            if (frame == CoordFrame.Boat && spatialReady)
                            {
                                Transform targetBoat = BoatLocator.FindByIndex(boatIndex);
                                ConvertBodyLocalToHullLocal(targetBoat, boatIndex, rec.LocalPos, rec.LocalRot, out wirePos, out wireRot);
                            }
                            else if (houseSo != null && CoordSpace.Ready)
                            {
                                if (isDirectHouseItem)
                                {
                                    Vector3 shiftingHousePos = houseSo.transform.TransformPoint(rec.LocalPos);
                                    wirePos = CoordSpace.LocalToReal(shiftingHousePos);
                                }
                                else if (rec.LocalPos == Vector3.zero)
                                {
                                    wirePos = CoordSpace.LocalToReal(houseSo.transform.position);
                                }
                            }
                        }

                        int id = (int)rec.ItemId;
                        bool attachmentReady = BootstrapAttachmentReady(cargoPort, desiredCrate);
                        var cartAnchor = cargoPort >= 0 && frame == CoordFrame.World && spatialParentObj <= 0 ? rec : null;
                        if (_byInstanceId.TryGetValue(id, out ItemEntry live) && live != null && live.Item != null)
                        {
                            uint restoredRevision = Math.Max(1u, rec.ItemRevision);
                            if (incremental && live.Revision > restoredRevision) continue;
                            if (live.PrefabIndex != rec.PrefabIndex) continue;
                            // A complete reconnect starts before catch-up. Do not
                            // let an old local revision cancel this new baseline.
                            live.Revision = !incremental
                                ? restoredRevision : Math.Max(live.Revision, restoredRevision);
                            live.Gate.Clear();
                            if (!LocalHand(live.Item) && live.Item.held == null && !InPersonalInventory(live.Item))
                            {
                                bool wasParked = live.ParkedRemoteHand;
                                live.ParkedRemoteHand = false;
                                if (wasParked) live.HasHostSentPose = false;
                                // Do not let interpolation, a leader promotion or a late
                                // manifest publish the previous session's attachment.
                                ResetItemPose(live);
                                live.RemotePose = live.AppliedRemoteState = null;
                                if (rec.Placement != SailwindCoop.WorldServer.ItemPlacementKind.PlayerHand)
                                {
                                    SetHolder(live, 0);
                                    live.HeldSample = null;
                                    live.InventorySlot = -1;
                                }
                                attachmentReady = attachmentReady && BootstrapSourceMembershipReady(live.Item, cargoPort, desiredCrate);
                                if (!spatialReady || !attachmentReady)
                                {
                                    if (!retryDeferred && DeferBootstrapSpawn(rec, frame, boatIndex, spatialParentObj, ancestryIssue, live.Item))
                                    {
                                        _pendingBootstrapMemberships.Remove(id);
                                        FreezePendingStoredReplica(live.Item);
                                    }
                                    continue;
                                }
                                _pendingDedicatedBootstrapSpawns.Remove(id);
                                ApplyScalarState(live.Item, rec.Amount, rec.Health, sold: rec.IsSold, rec.Nailed);
                                ObserveConfirmedRodWear(live, rec.ItemRevision, rec.Health);
                                ApplyMissionIndex(live.Item, id, rec.MissionIndex);
                                PendingDynamicRelease retiredDrop = null;
                                bool looseRestore = desiredCrate == 0 && cargoPort < 0 &&
                                    (rec.Placement == SailwindCoop.WorldServer.ItemPlacementKind.VesselDeck ||
                                     rec.Placement == SailwindCoop.WorldServer.ItemPlacementKind.WorldShore) &&
                                    !rec.Nailed && !ItemComponents.InStove(live.Item) &&
                                    !IsHanging(live.Item) && !HooksHangMoreCompat.IsAttached(live.Item) &&
                                    !HangingHammocksCompat.IsHung(live.Item);
                                if (spatialReady && attachmentReady)
                                {
                                    retiredDrop = SupersedePendingDropPlacement(
                                        live, restoredRevision, frame, boatIndex, wirePos, wireRot,
                                        loose: looseRestore, placementApplied: true, crateId: (uint)Math.Max(0, desiredCrate));
                                    ApplyWirePose(
                                        live.Item,
                                        frame,
                                        boatIndex,
                                        wirePos,
                                        wireRot,
                                        Vector3.zero,
                                        rec.Amount,
                                        rec.Health,
                                        sold: rec.IsSold,
                                        rec.Nailed,
                                        held: (rec.ParentItemId != 0u && rec.Placement == SailwindCoop.WorldServer.ItemPlacementKind.Container) || wasParked);
                                    if (houseSo != null && metaParentObj > 0 && !ItemComponents.InStove(live.Item))
                                    {
                                        live.Item.transform.parent = houseSo.transform;
                                        SaveablePrefab houseItemSav = live.Item.GetComponent<SaveablePrefab>();
                                        if (houseItemSav != null)
                                            houseItemSav.SetParentObject(metaParentObj);
                                    }
                                }
                                ItemComponents.RestoreSavedValues(live.Item, rec);
                                ReconcileBootstrapMembership(live.Item, id, desiredCrate, cargoPort, rec.DaysInStorage, attachmentReady, cartAnchor, forceRestore: wasParked);
                                CompleteSupersedingDropPlacement(retiredDrop, looseRestore && !ItemComponents.InStove(live.Item));
                                updatedCount++;
                            }
                        }
                        else if (!spatialReady || !attachmentReady)
                        {
                            if (!retryDeferred)
                                DeferBootstrapSpawn(rec, frame, boatIndex, spatialParentObj, ancestryIssue);
                        }
                        else
                        {
                            ShipItem spawned = SpawnClientItem(
                                id,
                                rec.PrefabIndex,
                                frame,
                                boatIndex,
                                wirePos,
                                wireRot,
                                rec.Amount,
                                rec.Health,
                                sold: rec.IsSold,
                                rec.Nailed);
                            if (spawned == null)
                            {
                                // The hull can be ready before its prefab directory. The
                                // incoming restore batch is consumed below, so keep the ID
                                // and resolved placement in the bounded bootstrap queue.
                                if (!retryDeferred)
                                    DeferBootstrapSpawn(rec, frame, boatIndex, spatialParentObj, ancestryIssue);
                            }
                            else
                            {
                                if (houseSo != null && metaParentObj > 0 && !ItemComponents.InStove(spawned))
                                {
                                    spawned.transform.parent = houseSo.transform;
                                    SaveablePrefab houseSpawnSav = spawned.GetComponent<SaveablePrefab>();
                                    if (houseSpawnSav != null)
                                        houseSpawnSav.SetParentObject(metaParentObj);
                                }
                                // The server already owns this identity. A registry rescan before
                                // binding would publish the fresh prefab as a new leader spawn.
                                if (frame == CoordFrame.Boat && rec.Placement == ItemPlacementKind.VesselDeck)
                                {
                                    if (rec.MissionIndex < 0) spawned.GetComponent<Good>()?.RegisterAsMissionless();
                                    EnsureBoatParentState(spawned, boatIndex);
                                }
                                ItemEntry bound = BindClientSpawn(spawned, id, rec.PrefabIndex,
                                    confirmedGrant: incremental);
                                if (bound != null)
                                {
                                    bound.Revision = Math.Max(bound.Revision, Math.Max(1u, rec.ItemRevision));
                                    bound.NativeConsumeRevision = rec.NativeConsumeRevision;
                                    bound.Gate.Clear();
                                    ApplyScalarState(spawned, rec.Amount, rec.Health, sold: rec.IsSold, rec.Nailed);
                                    if (ReferenceEquals(bound.Item, spawned)) ObserveConfirmedRodWear(bound, rec.ItemRevision, rec.Health);
                                    ApplyMissionIndex(spawned, id, rec.MissionIndex);
                                    ItemComponents.RestoreSavedValues(spawned, rec);
                                    ReconcileBootstrapMembership(spawned, id, desiredCrate, cargoPort, rec.DaysInStorage, true, cartAnchor);
                                    if (retryDeferred) _pendingDedicatedBootstrapSpawns.Remove(id);
                                    spawnedCount++;
                                }
                            }
                        }
                    }
                }
            }

            if (incremental)
            {
                if (!_receivingClientLifecycle) FinishClientLifecycle();
                return;
            }
            _baselineReady = true;
            _baselineCount = _items.Count;
            _baselineChangedAt = Time.unscaledTime - SettleSeconds;
            Plugin.Logger.LogInfo("[ItemSync] Reconciled dedicated in-place items (" + _hostIds.Count +
                                  " server items, " + _items.Count + " live items, spawned=" + spawnedCount +
                                  ", updated=" + updatedCount + ", removedCached=" + removedCached + ")");
        }

        private static void ResolveDedicatedBootstrapItemFrame(ItemRecord item, Dictionary<Guid, ushort> vesselBoatById,
            Dictionary<uint, ItemRecord> itemById, HashSet<uint> visited,
            out CoordFrame frame, out ushort boatIndex, out int spatialParent, out ItemAncestorIssue issue)
        {
            frame = CoordFrame.World;
            boatIndex = 0;
            spatialParent = 0;
            var trace = ItemGraphAnalyzer.TraceRoot(item, itemById, visited);
            issue = trace.Issue;
            if (!trace.Resolved) return;

            var root = trace.Root;
            if (root.Placement == ItemPlacementKind.PlayerBelt ||
                (root.Placement == ItemPlacementKind.PlayerHand && trace.Depth != 0))
                return; // the owned hand's existing direct restoration still uses its saved frame
            if (root.VesselId != Guid.Empty && root.Placement != ItemPlacementKind.WorldShore)
            {
                // A missing hull is not world space. Keep the requested vessel
                // frame unresolved (boatIndex zero) rather than publish local coordinates.
                frame = CoordFrame.Boat;
                vesselBoatById.TryGetValue(root.VesselId, out boatIndex);
                return;
            }
            ClientBootstrapSynthesizer.DecodeItemMetadataKey(root.SceneKey, out spatialParent, out _);
            if (spatialParent > 0 && spatialParent < ushort.MaxValue &&
                !WorldPortCatalog.IsHouseSceneIndex((ushort)spatialParent) &&
                BoatLocator.FindByIndex((ushort)spatialParent) != null)
            {
                frame = CoordFrame.Boat;
                boatIndex = (ushort)spatialParent;
            }
        }

        private void ReconcileBootstrapMembership(ShipItem item, int id, int crate, int carrier, int age,
            bool attachmentReady, SailwindCoop.WorldServer.ItemRecord cartAnchor, bool forceRestore = false)
        {
            bool hasCrate = crate > 0 || CrateIdOf(item) != 0;
            bool hasCargo = carrier >= 0 || CargoPortOf(item) >= 0;
            if (attachmentReady)
            {
                // Both native removal methods reset layer/colliders. Clear the
                // old kind before installing the new one, as in live ItemState.
                if (crate > 0 && hasCargo)
                    hasCargo = TryApplyCargoMembership(item, -1) != ItemApplyStatus.Applied;
                if (hasCrate && (crate <= 0 || !hasCargo))
                    hasCrate = TryApplyCrateMembership(item, crate) != ItemApplyStatus.Applied;
                if (crate <= 0 && hasCargo && !hasCrate)
                    hasCargo = TryApplyCargoMembership(item, carrier) != ItemApplyStatus.Applied;
            }
            if (!hasCargo && carrier >= 0)
            {
                item.daysInStorage = Math.Max(0, age);
                ApplyAuthoritativeCargoAge(item);
            }
            if (!hasCrate && !hasCargo)
            {
                FinishBootstrapMembershipVisual(item, crate, carrier, forceRestore);
                _pendingBootstrapMemberships.Remove(id);
                return;
            }

            // The object may need Start to create its rigidbody: hide its renderers and
            // collision without deactivating it. Don't publish its placeholder placement.
            if (_pendingBootstrapMemberships.Enqueue(id, new PendingBootstrapMembership
            {
                Item = item, HasCrate = hasCrate, CrateId = crate,
                HasCargo = hasCargo, CargoPort = carrier, DaysInStorage = age, ShoreAnchor = cartAnchor,
                ProxyWasReady = item.itemRigidbodyC?.GetBody() != null,
            }))
                FreezePendingStoredReplica(item);
            else
                ReportItemQueueOverflow(id, "bootstrap membership");
        }

        private void FinishBootstrapMembershipVisual(ShipItem item, int crate, int carrier, bool forceRestore = false)
        {
            _byItem.TryGetValue(item, out var entry);
            if (entry != null && ApplyNativeContainerReplica(entry, crate, carrier, membershipChanged: true))
                return;
            if (entry != null && entry.NativeContainerReplica && crate <= 0 && carrier < 0)
            {
                if (ItemComponents.InStove(item)) entry.NativeContainerReplica = false;
                else ReleaseNativeContainerReplica(entry);
            }
            if (!forceRestore && !_hiddenVisuals.ContainsKey(item))
            {
                // A fresh sold Windicators prefab starts unfolded. The native Start only folds
                // unsold displays; a direct bootstrap restore does not run its OnDrop callback.
                // Reconcile even on the simulating leader, without changing ordinary item physics.
                if (crate <= 0 && carrier < 0 && !ItemComponents.InStove(item))
                    WindicatorsCompat.SyncVisual(item, remoteHeld: false, inInventory: false, attached: false);
                return;
            }
            RestoreHiddenVisualsOnly(item, restoreScale: false);
            if (crate > 0 || carrier >= 0 || ItemComponents.InStove(item)) return;
            if (entry != null) entry.NativeContainerReplica = false;
            SetRemoteInventoryVisual(item, hidden: false);
            RestoreInteractableLayer(item);
            WindicatorsCompat.SyncVisual(item, remoteHeld: false, inInventory: false, attached: false);
            // If membership resolved to loose instead of stored, restore the right
            // physics for the current role, not the role when retry began.
            if (SessionGateway.IsBubbleLeader())
            {
                EnsureDynamicColTimer(SafeItemRigidbody(item), SupportWakePolicy.WakeDynamicTimerMin);
                SetPuppet(item, false, releaseToVanilla: true);
            }
            else
                SetPuppet(item, true);
        }

        private void RetryPendingBootstrapMemberships()
        {
            var queue = _pendingBootstrapMemberships;
            if (queue.Count == 0 || Time.unscaledTime < _nextBootstrapMembershipRetry) return;
            _nextBootstrapMembershipRetry = Time.unscaledTime + 0.25f;
            int scans = Math.Min(queue.Count, DeferredBootstrapSpawns<PendingBootstrapMembership>.ScanBudget);
            for (int i = 0; i < scans && queue.Count != 0; i++)
            {
                int id = queue.Rotate(out var pending);
                _byInstanceId.TryGetValue(id, out var e);
                if (_tombstones.Contains(id) || e?.Item == null || !ReferenceEquals(e.Item, pending.Item) ||
                    LocalHand(e.Item) || e.Item.held != null || InPersonalInventory(e.Item))
                {
                    if (e?.Item != null && ReferenceEquals(e.Item, pending.Item))
                        RestoreHiddenVisualsOnly(e.Item, restoreScale: false);
                    queue.Remove(id);
                    continue;
                }

                bool proxyReady = e.Item.itemRigidbodyC?.GetBody() != null;
                if (proxyReady && !pending.ProxyWasReady)
                    FreezePendingStoredReplica(e.Item);
                pending.ProxyWasReady = proxyReady;
                if (!proxyReady || !BootstrapAttachmentReady(pending.CargoPort, pending.CrateId) ||
                    !BootstrapSourceMembershipReady(e.Item, pending.CargoPort, pending.CrateId)) continue;
                const int faultLimit = DeferredBootstrapSpawns<PendingBootstrapMembership>.MaxAttempts;
                if (pending.Faults >= faultLimit) continue;
                bool cargoExitFirst = pending.CrateId > 0 && pending.HasCargo;
                var cargoStatus = cargoExitFirst ? TryApplyCargoMembership(e.Item, -1) :
                    (pending.HasCargo ? ItemApplyStatus.Pending : ItemApplyStatus.Applied);
                var crateStatus = !pending.HasCrate ? ItemApplyStatus.Applied :
                    (cargoExitFirst && cargoStatus != ItemApplyStatus.Applied
                        ? ItemApplyStatus.Pending : TryApplyCrateMembership(e.Item, pending.CrateId));
                if (!cargoExitFirst && pending.HasCargo && crateStatus == ItemApplyStatus.Applied)
                    cargoStatus = TryApplyCargoMembership(e.Item, pending.CargoPort);
                if (crateStatus == ItemApplyStatus.Applied) pending.HasCrate = false;
                if (pending.HasCargo && cargoStatus == ItemApplyStatus.Applied)
                {
                    pending.HasCargo = false;
                    if (pending.CargoPort >= 0)
                    {
                        e.Item.daysInStorage = Math.Max(0, pending.DaysInStorage);
                        ApplyAuthoritativeCargoAge(e.Item);
                    }
                }
                if (CrateRetryFence.RecordProjectionFault(ref pending.Faults,
                    crateStatus == ItemApplyStatus.Fault || cargoStatus == ItemApplyStatus.Fault, faultLimit))
                    RequestBootstrapMembershipReconcile(id);
                if (!pending.HasCrate && !pending.HasCargo)
                {
                    FinishBootstrapMembershipVisual(e.Item, pending.CrateId, pending.CargoPort);
                    queue.Remove(id);
                }
            }
        }

        private void RequestBootstrapMembershipReconcile(int id, string reason = "native membership faults")
        {
            _bootstrapMembershipResync.Queue();
            Plugin.Logger.LogWarning("[ItemSync] Stored item " + id + " needs a fresh baseline after " + reason + "." +
                (SessionGateway.IsBubbleLeader() ? " Authority cannot request its own manifest; requires a new baseline or role change." : ""));
        }

        private void FlushBootstrapMembershipReconcile()
        {
            if (_bootstrapMembershipResync.TakeWhenReady(Time.unscaledTime,
                _bootstrapOverflowPending || _pendingBootstrapMemberships.Count != 0 || _pendingDedicatedBootstrapSpawns.Count != 0,
                IsClientSession && _baselineReady && GameState.playing && !GameState.currentlyLoading))
            {
                _bootstrapOverflowPending = false;
                SendReadyPing();
            }
        }

        internal void FlushDeferredDedicatedBeltConsumes()
        {
            if (!SessionGateway.IsDedicatedPlaying || _deferredDedicatedBeltConsumes.Count == 0)
                return;
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop != null ? coop.Dedicated : null;
            if (ded == null || !ded.IsConnected)
                return;
            for (int i = 0; i < _deferredDedicatedBeltConsumes.Count; i++)
                ded.Send(_deferredDedicatedBeltConsumes[i], LiteNetLib.DeliveryMethod.ReliableOrdered);
            _deferredDedicatedBeltConsumes.Clear();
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
                    var sv = slot != null && slot.currentItem != null ? slot.currentItem.GetComponent<SaveablePrefab>() : null;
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
                    if (IsServerBeltIdentity(oldId)) continue;
                    int prefab = sv.prefabIndex;
                    if (oldId > 0 && prefab > 0 && _lastKnownSharedIds.Remove(oldId))
                    {
                        _lastLoadedSaveIdentity.Remove(oldId);
                        _localClaimed.Add(oldId);
                        var consumeMsg = new ItemRequestMsg { Action = ItemAction.Consume, InstanceId = oldId, PrefabIndex = prefab };
                        if (SessionGateway.IsDedicatedActive && !SessionGateway.IsDedicatedPlaying)
                            _deferredDedicatedBeltConsumes.Add(consumeMsg);
                        else
                            SessionGateway.Send(consumeMsg, LiteNetLib.DeliveryMethod.ReliableOrdered);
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
                var sv = slot != null && slot.currentItem != null ? slot.currentItem.GetComponent<SaveablePrefab>() : null;
                if (sv != null && sv.instanceId == id) return true;
            }
            return false;
        }

        private int _pendingSpawnPassRemaining;
        private readonly List<Vector3> _aoiPlayerPos = new List<Vector3>(12);
        private readonly HashSet<ushort> _aoiOccupiedBoats = new HashSet<ushort>();
        private static readonly RaycastHit[] _floatSupportHits = new RaycastHit[8];
        private int _oceanDriftTick;
        private int _restDriftTick;
        private float _nextPendingSpawnCheck;

        internal void TickHeldProbeFixed()
        {
            if (SessionGateway.IsConnected() && SessionGateway.IsBubbleMember())
                HeldProbe.SyncPose();
        }

        public void Tick(float dt)
        {
            TickTradeSales();
            if (!SessionGateway.IsConnected()) return;
            bool isMember = SessionGateway.IsBubbleMember();
            bool isLeader = SessionGateway.IsBubbleLeader();
            RefreshItems(dt);
            RetryItemProjectionLosses();
            RetryPublicScrollPresentations();
            FlushRestoredItems();
            if (isMember || isLeader) RetryDeferredBootstrapSpawns();
            if ((isMember || isLeader && SessionGateway.IsDedicatedPlaying) && _baselineReady && _pendingSpawns.Count != 0)
            {
                float now = Time.unscaledTime;
                if (now >= _nextPendingSpawnCheck)
                {
                    // A manifest can cover the entire bootstrap. Spread each pass over frames
                    // without copying the backlog or retrying its first entries repeatedly.
                    if (_pendingSpawnPassRemaining == 0 || _pendingSpawnPassRemaining > _pendingSpawns.Count)
                        _pendingSpawnPassRemaining = _pendingSpawns.Count;
                    int scans = Math.Min(_pendingSpawnPassRemaining, DeferredBootstrapSpawns<SpawnObjectMsg>.ScanBudget);
                    int attempts = 0;
                    List<SpawnObjectMsg> reported = null;
                    while (scans-- > 0 && _pendingSpawns.Count != 0)
                    {
                        _pendingSpawnPassRemaining--;
                        _pendingSpawns.Rotate(out var spawn);
                        bool due = _spawnWait.Due(spawn.InstanceId, now, out bool report);
                        if (report) (reported ?? (reported = new List<SpawnObjectMsg>())).Add(spawn);
                        if (!due) continue;
                        OnSpawnObject(spawn, null);
                        if (++attempts == DeferredBootstrapSpawns<SpawnObjectMsg>.SpawnBudget) break;
                    }
                    if (_pendingSpawnPassRemaining == 0 || _pendingSpawns.Count == 0)
                    {
                        _pendingSpawnPassRemaining = 0;
                        _nextPendingSpawnCheck = now + 0.1f;
                    }
                    if (reported != null) ReportSpawnWait(reported);
                }
            }
            if (isMember) RetryPendingItemStates();
            if (_deferredRejectedDrops.Count != 0) FlushDeferredRejectedDrops();
            RetryRejectedUses();
            if ((isMember || isLeader) && _pendingBootstrapMemberships.Count != 0) RetryPendingBootstrapMemberships();
            FlushBootstrapMembershipReconcile();
            if (isMember && _cargoAfterAuthor.Count != 0) SendCargoAfterAuthor();
            if (isMember && _pendingMissionGoods.Count != 0) RetryMissionGoods();
            TickUnsealedCrate();
            if (_rowingOar != null && Time.frameCount - _lastRowFrame > 1) FlushOarStroke();
            // Only a synced item is a puppet in the hand; any other is the game's own.
            // Run before SendLocalHeldPose so StreamLocalPose -> SetPuppet sees HeldProbe.Holds(item)
            // even on the first frame after pickup.
            if (isMember)
            {
                var hand = HeldItem() as ShipItem;
                HeldProbe.Tick(hand != null && _byItem.ContainsKey(hand) ? hand : null);
            }
            else
            {
                HeldProbe.Release();
            }
            SendLocalHeldPose(dt);
            TickInstruments(dt);
            TickOperations(dt);
            TickPuppetsAwaitingStart();

            if (!isLeader)
            {
                ProcessFollowerPendingDynamic();
                _pendingCargoRequests.Clear();
                ClearPendingCrateRequests();
                _deferredAcceptedRequests.Clear();
                return;
            }
            FlushBlockedDeckSpawns();
            FlushDeferredManifests();
            RetryCargoRequests();
            RetryCrateRequests();
            SendCancelledCrateResults();
            ProcessPendingDynamic();
            DrainDeferredAcceptedRequests();
            SendHeldFromBelt();
            TickLegacyHooks();
            SendExtraState(dt);

            // Host is the sole simulator; clients are kinematic puppets (see ApplyRemote). Stream an item
            // only while it is "active" — physically in the host's hand, or free and still moving. When it
            // settles we send one last pose and stop, so a resting item costs no bandwidth and the client
            // just holds the last boat-local pose (riding the boat). Client-held items are relayed via
            // OnItemRequest(Pose), not here.
            float interval = 1f / Mathf.Max(1f, HeldPoseHz);
            _sendTimer += dt;
            if (_sendTimer < interval) return;
            float totalTimer = _sendTimer;
            _sendTimer %= interval;
            float stepDt = Mathf.Min(totalTimer - _sendTimer, 0.2f);

            RefreshHostAoi();
            int driftSlice = ++_oceanDriftTick;
            int restDriftSlice = ++_restDriftTick;
            bool allowRestingDriftSweep = ItemStreamPolicy.CanRunRestingDriftSweep(
                playing: GameState.playing,
                currentlyLoading: GameState.currentlyLoading,
                recovering: GameState.recovering,
                sleeping: GameState.sleeping || SleepPhysics.FreezeCargoActive,
                inShipyard: false, // Bed/editor scope is per item below, after the 1/16 throttle.
                kinematicItemsTimer: Debugger.kinematicItemsTimer);
            float hostTime = Time.time;
            float unscaledNow = Time.unscaledTime;
            long tick = _clock.ServerTick;
            for (int i = 0; i < _items.Count; i++)
            {
                var e = _items[i];
                if (e.Item == null || e.ParkedRemoteHand || IsBeltProjectionPending(e.InstanceId) ||
                    DeckAuthorityHeld(e) || PendingBoatDrop(e) ||
                    _pendingLegacyLampHooks.ContainsKey(e.Item)) continue;
                ResolveComponents(e);
                if (IsLeavingScene(e)) continue;
                if (!HasStableIdentity(e.Item, e.Saveable) || e.InventorySlot >= 0 || InPersonalInventory(e.Item)) continue;

                bool hostHeld = LocalHand(e.Item);
                uint remoteHolder = hostHeld ? 0u : e.HolderNetId;
                bool inSlot = !hostHeld && e.InventorySlot >= 0;
                if (!hostHeld && (remoteHolder != 0 || inSlot))
                {
                    e.WasActive = false;
                    e.DeferredFarSync = false;
                    e.FarQuietSeconds = 0f;
                    e.ActiveQuietSeconds = 0f;
                    if (e.HostMoving) { e.HostMoving = false; InvalidateLooseCache(); }
                    continue;
                }

                Vector3 physVel = Vector3.zero;
                bool floaterInWater = false;
                bool outsidePlacidWaterBand = false;
                bool isMoving = !hostHeld && SampleFreePhysics(e, out _, out physVel, out floaterInWater, out outsidePlacidWaterBand);
                bool checkSlowOceanDrift = floaterInWater && e.Item.currentActualBoat == null && ((i + driftSlice) & 31) == 0;
                bool oceanFloatingCandidate = floaterInWater && e.Item.currentActualBoat == null &&
                    !outsidePlacidWaterBand &&
                    e.HasHostSentPose && e.HostSentFrame == CoordFrame.World;
                bool checkRestingDrift = allowRestingDriftSweep && !hostHeld && !isMoving && !oceanFloatingCandidate &&
                    ((i + restDriftSlice) & 15) == 0 &&
                    IsRestingDriftCandidate(e) && !ScopedCargoFreeze.LocalFreeze(e.Item);
                if (!hostHeld && !isMoving && !checkSlowOceanDrift && !checkRestingDrift && !e.WasActive && !e.DeferredFarSync &&
                    e.HasHostSentPose && e.HostSentHolder == 0)
                {
                    if (e.HostMoving) { e.HostMoving = false; InvalidateLooseCache(); }
                    continue;
                }

                if (!hostHeld && ItemDisappearancePolicy.HoldsForeignBoatPose(IsOnForeignDedicatedBoat(e.Item),
                    e.HasHostSentPose, e.HostSentHolder)) continue;
                if (!hostHeld && !CanPublishRestoredWallPose(e.Item, e.InstanceId)) continue;

                if (e.DeferredFarSync)
                    e.FarQuietSeconds = isMoving ? 0f : (e.FarQuietSeconds + stepDt);
                else
                    e.FarQuietSeconds = 0f;
                if (e.WasActive && !hostHeld)
                    e.ActiveQuietSeconds += stepDt;
                else
                    e.ActiveQuietSeconds = 0f;

                PeekWirePose(e, e.Item, hostHeld, out CoordFrame frame, out ushort boatIndex, out Vector3 pos, out Quaternion rot);
                uint holder = hostHeld ? SessionGateway.LocalNetId() : 0u;
                bool inDropGrace = !hostHeld && hostTime < e.HostMovingUntil;
                bool onOccupiedBoat = frame == CoordFrame.Boat && _aoiOccupiedBoats.Contains(boatIndex);
                float nearestDistSq = hostHeld || onOccupiedBoat ? 0f : NearestAoiPlayerDistSq(e.Item.transform.position);

                float posDeltaSq = 0f;
                float horizDeltaSq = 0f;
                float rotDeltaDeg = 0f;
                if (e.HasHostSentPose)
                {
                    Vector3 delta = pos - e.HostSentPos;
                    posDeltaSq = delta.sqrMagnitude;
                    horizDeltaSq = delta.x * delta.x + delta.z * delta.z;
                    rotDeltaDeg = Quaternion.Angle(rot, e.HostSentRot);
                }

                bool oceanFloating = ItemStreamPolicy.IsPlacidOceanFloat(
                    hostHeld, remoteHolder, inSlot, inDropGrace,
                    onWorldFrame: frame == CoordFrame.World && e.Item.currentActualBoat == null,
                    floaterInWater: floaterInWater,
                    hasHostSentPose: e.HasHostSentPose,
                    sentWorldFrame: e.HostSentFrame == CoordFrame.World,
                    sentHolder: e.HostSentHolder,
                    velX: physVel.x, velY: physVel.y, velZ: physVel.z,
                    outsidePlacidWaterBand: outsidePlacidWaterBand);

                var action = ItemStreamPolicy.EvaluateHostTick(
                    hostHeld: hostHeld,
                    remoteHolderNetId: remoteHolder,
                    inInventorySlot: inSlot,
                    isPhysicsMoving: isMoving,
                    inDropGrace: inDropGrace,
                    isOceanFloating: oceanFloating,
                    hasHostSentPose: e.HasHostSentPose,
                    wasActive: e.WasActive,
                    deferredFarSync: e.DeferredFarSync,
                    farQuietDurationSec: e.FarQuietSeconds,
                    sinceLastUnreliableSec: unscaledNow - e.LastUnreliableSendAt,
                    onOccupiedBoat: onOccupiedBoat,
                    nearestPlayerDistSq: nearestDistSq,
                    frame: (byte)frame,
                    boatIndex: boatIndex,
                    holder: holder,
                    sentFrame: (byte)e.HostSentFrame,
                    sentBoatIndex: e.HostSentBoatIndex,
                    sentHolder: e.HostSentHolder,
                    posDeltaSq: posDeltaSq,
                    horizPosDeltaSq: horizDeltaSq,
                    rotDeltaDeg: rotDeltaDeg,
                    velSq: physVel.sqrMagnitude,
                    out bool nextWasActive,
                    out bool nextDeferredFar,
                    checkRestingDrift: checkRestingDrift,
                    activeQuietDurationSec: e.ActiveQuietSeconds);

                e.WasActive = nextWasActive;
                e.DeferredFarSync = nextDeferredFar;
                if (!nextDeferredFar) e.FarQuietSeconds = 0f;
                if (!nextWasActive || action == HostItemStreamAction.SendUnreliable) e.ActiveQuietSeconds = 0f;
                bool nextHostMoving = hostHeld || action == HostItemStreamAction.SendUnreliable || nextWasActive;
                if (e.HostMoving != nextHostMoving) { e.HostMoving = nextHostMoving; InvalidateLooseCache(); }

                switch (action)
                {
                    case HostItemStreamAction.SeedRestingBaseline:
                        SeedHostSentBaseline(e, frame, boatIndex, pos, rot);
                        break;
                    case HostItemStreamAction.DeferFar:
                        if (!e.HasHostSentPose)
                            SeedHostSentBaseline(e, frame, boatIndex, pos, rot);
                        break;
                    case HostItemStreamAction.SendUnreliable:
                    {
                        bool hadLast = e.HaveLast;
                        var state = BuildStateReusable(e, tick);
                        if (!hostHeld && !isMoving)
                        {
                            state.Vel = Vector3.zero;
                            e.HaveLast = false;
                        }
                        else if (!hadLast && state.Vel.sqrMagnitude <= 1e-8f && physVel.sqrMagnitude > 0.0001f)
                        {
                            state.Vel = ProxyToWireAxes(e.Item, state.Frame, physVel);
                        }
                        RecordHostSentPose(e, state);
                        e.LastUnreliableSendAt = unscaledNow;
                        SessionGateway.Send(state, LiteNetLib.DeliveryMethod.Unreliable);
                        break;
                    }
                    case HostItemStreamAction.SendOceanDriftCheckpoint:
                    {
                        var state = BuildStateReusable(e, tick);
                        state.Vel = Vector3.zero;
                        e.HaveLast = false;
                        RecordHostSentPose(e, state, clearDeferredFar: true);
                        e.LastUnreliableSendAt = unscaledNow;
                        SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                        break;
                    }
                    case HostItemStreamAction.SendReliableSettle:
                    {
                        var state = BuildStateReusable(e, tick);
                        state.Vel = Vector3.zero;
                        e.HaveLast = false;
                        RecordHostSentPose(e, state, clearDeferredFar: true);
                        SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                        break;
                    }
                }
            }
        }

        private static void SeedHostSentBaseline(ItemEntry e, CoordFrame frame, ushort boatIndex, Vector3 pos, Quaternion rot)
        {
            if (frame != CoordFrame.Boat && !CoordSpace.Ready) return;
            e.HasHostSentPose = true;
            e.HostSentFrame = frame;
            e.HostSentBoatIndex = boatIndex;
            e.HostSentPos = pos;
            e.HostSentRot = rot;
            e.HostSentHolder = 0u;
        }

        private void RefreshHostAoi()
        {
            _aoiPlayerPos.Clear();
            _aoiOccupiedBoats.Clear();
            var coop = Runtime.CoopBehaviour.Instance;
            var players = coop != null ? coop.Players : null;
            if (players == null) return;
            Transform local = players.LocalPlayer;
            if (local != null) _aoiPlayerPos.Add(local.position);
            players.CollectRemotePositions(_aoiPlayerPos);
            players.CollectOccupiedBoats(_aoiOccupiedBoats);
        }

        private float NearestAoiPlayerDistSq(Vector3 itemWorldPos)
        {
            int count = _aoiPlayerPos.Count;
            if (count == 0) return 0f;
            float best = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                float dSq = (_aoiPlayerPos[i] - itemWorldPos).sqrMagnitude;
                if (dSq < best) best = dSq;
            }
            return best;
        }

        // Visual reparenting can succeed before native physical reparenting. Never relax the
        // global guard for a proxy still under another walk frame (or before native Start).
        internal static bool IsLooseFreezeSubject(ShipItem item)
        {
            var sync = Instance;
            return item != null && sync != null && sync._byItem.TryGetValue(item, out var e) &&
                !e.ParkedRemoteHand && e.HolderNetId == 0 && e.InventorySlot < 0 && !sync.DeckAuthorityHeld(e) &&
                sync.IsLoosePhysicsCandidate(e, out var irb) &&
                item.currentWalkCol != null && irb.transform.parent == item.currentWalkCol &&
                irb.gameObject.activeInHierarchy && irb.GetBody() != null && irb.GetShipItem() == item;
        }

        private bool IsLoosePhysicsCandidate(ItemEntry e, out ItemRigidbody irb)
        {
            irb = null;
            var item = e.Item;
            if (!item.sold || !ReferenceEquals(item.held, null) || item.nailed ||
                !item.gameObject.activeInHierarchy || item.gameObject.layer == 26 ||
                e.NativeContainerReplica || !HasResolvedSharedDeckPlacement(item, e.InstanceId) ||
                _hiddenVisuals.ContainsKey(item) || _destroyingItems.Contains(item) ||
                _pendingCargoRequests.ContainsKey(e.InstanceId) || _pendingCrateRequests.ContainsKey(e.InstanceId) ||
                InStove(e) || IsHanging(item) ||
                HooksHangMoreCompat.IsAttached(item) || HangingHammocksCompat.IsHung(item) ||
                CrateIdOf(e) != 0 || CargoPortOf(item) >= 0)
                return false;
            irb = item.itemRigidbodyC;
            if (irb == null || !irb.enabled || irb.attached || irb.inStove ||
                irb.GetCurrentBox() != null || irb.GetCurrentInventorySlot() != null)
                return false;
            return true;
        }

        private bool IsRestingDriftCandidate(ItemEntry e)
        {
            var item = e?.Item;
            if (item == null || !e.HasHostSentPose) return false;
            try
            {
                if (!IsLoosePhysicsCandidate(e, out var irb)) return false;
                var body = irb.GetBody();
                if (body == null) return false;
                if (body.isKinematic)
                {
                    ReadItemRigidbodyKinematicGuards(irb, out bool outOfRange, out float fixedFramesSinceSpawn);
                    if (EffectiveOutOfRange(item, irb, outOfRange) || fixedFramesSinceSpawn < SupportWakePolicy.MinFixedFramesSinceSpawn)
                        return false;
                    bool sleepingMesh = body.GetComponent<MeshCollider>() != null;
                    if (!sleepingMesh)
                    {
                        Transform boat = ItemSupportBoat(item);
                        ushort curBoat = boat != null ? BoatLocator.IndexOf(boat) : BoatLocator.NoBoat;
                        if (curBoat != BoatLocator.NoBoat && !SessionGateway.IsDedicatedBubbleBoat(curBoat))
                            curBoat = BoatLocator.NoBoat;
                        CoordFrame curFrame = curBoat != BoatLocator.NoBoat ? CoordFrame.Boat : CoordFrame.World;
                        if (e.HostSentFrame == curFrame && e.HostSentBoatIndex == curBoat)
                            return false;
                    }
                }
                return true;
            }
            catch { return false; }
        }

        private static bool SampleFreePhysics(ItemEntry e, out ItemRigidbody irb, out Vector3 vel,
            out bool floaterInWater, out bool outsidePlacidWaterBand)
        {
            irb = null;
            vel = Vector3.zero;
            floaterInWater = false;
            outsidePlacidWaterBand = false;
            var item = e?.Item;
            if (item == null || item.nailed || !item.gameObject.activeInHierarchy) return false;
            try
            {
                irb = item.GetItemRigidbody();
                if (irb == null || irb.attached || irb.inStove || irb.GetCurrentBox() != null || irb.GetCurrentInventorySlot() != null)
                    return false;
                var body = irb.GetBody();
                if (body == null || body.isKinematic) return false;
                if (!e.FloaterResolved)
                {
                    e.Floater = irb.GetComponent<Crest.SimpleFloatingObject>();
                    e.FloaterResolved = true;
                }
                vel = body.velocity;
                var ocean = Crest.OceanRenderer.Instance;
                floaterInWater = e.Floater != null &&
                    e.Floater.InWater &&
                    e.Floater._buoyancyCoeff > 0f &&
                    ocean != null &&
                    Mathf.Abs(item.transform.position.y - ocean.SeaLevel) <= 6f;
                if (floaterInWater && item.currentActualBoat == null &&
                    TryReadFloaterWaterY(e.Floater, ocean, out float waterY))
                {
                    float offsetY = item.transform.position.y - waterY;
                    outsidePlacidWaterBand =
                        offsetY < ItemStreamPolicy.HostPlacidMinSurfaceOffset ||
                        offsetY > ItemStreamPolicy.HostPlacidMaxSurfaceOffset;
                }
                return vel.sqrMagnitude > ItemStreamPolicy.MinMoveSpeedSq ||
                    body.angularVelocity.sqrMagnitude > ItemStreamPolicy.MinAngularSpeedSq;
            }
            catch { return false; }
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

        private void CancelPendingDynamicById(int instanceId)
        {
            if (instanceId <= 0 || _pendingDynamic.Count == 0) return;
            for (int i = _pendingDynamic.Count - 1; i >= 0; i--)
            {
                var p = _pendingDynamic[i];
                if (p == null || p.Item == null || p.Entry == null || p.Entry.InstanceId == instanceId)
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
            if (item == null || item.itemRigidbodyC == null || _destroyingItems.Contains(item)) return false;
            if (item.held != null) return false;
            if (_byItem.TryGetValue(item, out var e) && (e.HolderNetId != 0 || e.InventorySlot >= 0)) return false;
            if (InPersonalInventory(item) || CrateIdOf(item) != 0 || CargoPortOf(item) >= 0) return false;
            if (ItemComponents.InStove(item) || IsHanging(item) || HooksHangMoreCompat.VerifiedHook(item) != null ||
                HangingHammocksCompat.IsHung(item)) return false;
            var irb = item.itemRigidbodyC;
            if (irb.attached || irb.inStove || irb.GetCurrentBox() != null || irb.GetCurrentInventorySlot() != null)
                return false;
            return true;
        }

        private void ProcessPendingDynamic()
        {
            if (_pendingDynamic.Count == 0) return;
            for (int i = _pendingDynamic.Count - 1; i >= 0; i--)
            {
                var p = _pendingDynamic[i];
                if (p == null || p.Item == null || p.Entry == null)
                {
                    _pendingDynamic.RemoveAt(i);
                    continue;
                }
                bool sameIdentity = SamePendingReleaseItem(p);
                bool superseded = sameIdentity && PendingReleaseSuperseded(p);
                if (!sameIdentity || superseded)
                {
                    _pendingDynamic.RemoveAt(i);
                    continue;
                }
                var ledger = ReadPendingDropLedger(p);
                ReadPendingDropLedgerDetails(p, out bool found, out bool floor, out var row);
                bool awaitingAny = AwaitingAuthoritativeDropPlacement(p);
                CheckAwaitingDropDetails(p, out bool pendingRestore, out bool awaitingDeferredSpawn);
                bool placementMatchesLedger = p.PlacementSuperseded && found &&
                    PendingDeckPlacementWitness.SamePlacementObservation(p.AppliedPlacementObservation, row.PlacementObservation);
                bool currentRoute = TryCaptureDropRoute(p.Item, p.Frame, p.Boat, out _, out var route) && p.Scope.Same(route);
                bool ready = DropProjectionReady(p.Item, p.Frame, p.Boat);
                bool due = Time.time >= p.ReleaseAt;
                bool retryDue = Time.unscaledTime >= p.RetryAt;

                var input = new PendingDropQueueInput(
                    sameIdentityAndWorld: true,
                    superseded: false,
                    ledger: ledger,
                    adminFloor: floor,
                    pendingRestore: pendingRestore,
                    awaitingDeferredSpawn: awaitingDeferredSpawn || (awaitingAny && !pendingRestore),
                    placementSuperseded: p.PlacementSuperseded,
                    placementMatchesCurrentLedger: placementMatchesLedger,
                    blockPlacementReplay: p.BlockPlacementReplay,
                    originalRouteLost: p.Gate.OriginalRouteLost,
                    isLeader: true,
                    currentRoute: currentRoute,
                    expectedSupportReady: ready,
                    followerSupportReady: false,
                    deferFollowerInteraction: false,
                    hidden: IsPendingDropHidden(p),
                    due: due,
                    retryDue: retryDue);

                if (PendingDeckDropDecision.TryDecideQueuePreGate(in input, out var preDecision, out bool retireThrow))
                {
                    if (retireThrow || preDecision.RetireThrow) p.Gate.RetireThrow();
                    if (preDecision.BlockPlacementReplay) p.BlockPlacementReplay = true;
                    if (preDecision.Action == PendingDropQueueAction.Cancel)
                    {
                        _pendingDynamic.RemoveAt(i);
                        continue;
                    }
                    if (preDecision.Action == PendingDropQueueAction.WaitWithBaselineRequest)
                    {
                        TryRequestPendingDropBaseline(p, preDecision.WaitReason);
                        LogProlongedPendingDropWait(p, preDecision.WaitReason, isLeader: true);
                        continue;
                    }
                    if (preDecision.Action == PendingDropQueueAction.RetryAcceptedProjection)
                    {
                        // This is a bounded retry for an accepted local projection, not an
                        // authority request; never reapply after a handover or to a reused slot.
                        p.RetryAt = Time.unscaledTime + 0.25f;
                        RetryAcceptedDropProjection(p);
                        // The gate must see any lost witness even if repair succeeded now.
                        p.Gate.Observe(true, false, currentRoute, false, false);
                        ready = DropProjectionReady(p.Item, p.Frame, p.Boat);
                    }
                    else
                    {
                        LogProlongedPendingDropWait(p, preDecision.WaitReason, isLeader: true);
                        continue;
                    }
                }
                else if (retireThrow)
                {
                    p.Gate.RetireThrow();
                }

                // Route loss alone never proves a new pose on an arbitrary deck: ready strictly
                // validates the accepted (or proven applied superseding) support via DropProjectionReady.
                bool effectiveDue = due || p.PlacementSuperseded;
                if (!ready || !effectiveDue)
                    LogProlongedPendingDropWait(p, PendingDeckWaitReason.TimerOrSupport, isLeader: true);
                var action = p.Gate.Observe(true, false, currentRoute, ready, effectiveDue);
                if (action == PendingDeckReleaseAction.Wait) continue;
                _pendingDynamic.RemoveAt(i);
                if (action == PendingDeckReleaseAction.Cancel) continue;
                InvalidateLooseCache();
                if (action == PendingDeckReleaseAction.ReleaseVelocity || action == PendingDeckReleaseAction.ReleaseZero)
                    EnterFreeDynamic(p.Item, p.Frame, action == PendingDeckReleaseAction.ReleaseVelocity ? p.Vel : Vector3.zero, p.Reason, p.Boat);
                else
                    RestoreAcceptedFreeProjection(p.Item);
            }
        }

        private void ProcessFollowerPendingDynamic()
        {
            if (_pendingDynamic.Count == 0) return;
            for (int i = _pendingDynamic.Count - 1; i >= 0; i--)
            {
                var p = _pendingDynamic[i];
                if (p == null || p.Item == null || p.Entry == null)
                {
                    _pendingDynamic.RemoveAt(i);
                    continue;
                }
                bool sameIdentity = SamePendingReleaseItem(p);
                bool superseded = sameIdentity && PendingReleaseSuperseded(p);
                bool found = false, floor = false;
                ClientItemLedgerEntry row = default;
                PendingDeckLedgerDisposition ledger = PendingDeckLedgerDisposition.Cancel;
                if (sameIdentity)
                {
                    ledger = ReadPendingDropLedger(p);
                    ReadPendingDropLedgerDetails(p, out found, out floor, out row);
                }
                bool pendingRestore = false;
                bool awaitingDeferredSpawn = false;
                bool placementMatchesLedger = false;
                bool hidden = !sameIdentity || IsPendingDropHidden(p);
                if (sameIdentity)
                {
                    CheckAwaitingDropDetails(p, out pendingRestore, out awaitingDeferredSpawn);
                    placementMatchesLedger = p.PlacementSuperseded && found &&
                        PendingDeckPlacementWitness.SamePlacementObservation(p.AppliedPlacementObservation, row.PlacementObservation);
                }

                var input = new PendingDropQueueInput(
                    sameIdentityAndWorld: sameIdentity,
                    superseded: superseded,
                    ledger: ledger,
                    adminFloor: sameIdentity && floor,
                    pendingRestore: pendingRestore,
                    awaitingDeferredSpawn: awaitingDeferredSpawn,
                    placementSuperseded: p.PlacementSuperseded,
                    placementMatchesCurrentLedger: placementMatchesLedger,
                    blockPlacementReplay: p.BlockPlacementReplay,
                    originalRouteLost: p.Gate.OriginalRouteLost,
                    isLeader: false,
                    currentRoute: false,
                    expectedSupportReady: false,
                    followerSupportReady: sameIdentity && p.DeferFollowerInteraction && FollowerSupportReady(p.Item, p.Frame, p.Boat),
                    deferFollowerInteraction: p.DeferFollowerInteraction,
                    hidden: hidden,
                    due: false,
                    retryDue: false);

                var decision = PendingDeckDropDecision.DecideQueueStep(in input, p.Gate);
                if (decision.RetireThrow) p.Gate.RetireThrow();
                if (decision.BlockPlacementReplay) p.BlockPlacementReplay = true;

                if (decision.Action == PendingDropQueueAction.Cancel)
                {
                    _pendingDynamic.RemoveAt(i);
                    continue;
                }
                if (decision.Action == PendingDropQueueAction.RestoreFollowerInteractive)
                {
                    RestoreFollowerPendingDropPosture(p.Item);
                    _pendingDynamic.RemoveAt(i);
                    continue;
                }
                if (decision.Action == PendingDropQueueAction.WaitWithBaselineRequest)
                {
                    TryRequestPendingDropBaseline(p, decision.WaitReason);
                    LogProlongedPendingDropWait(p, decision.WaitReason, isLeader: false);
                    continue;
                }
                if (decision.Action == PendingDropQueueAction.Wait && p.DeferFollowerInteraction)
                    LogProlongedPendingDropWait(p, decision.WaitReason, isLeader: false);
            }
        }

        private Vector3 _lastOriginOffset;
        private int _originEpoch = 1;

        public void ApplyRemote()
        {
            if (SessionGateway.IsBubbleLeader())
            {
                ApplyClientHeldOnHost();
                HangingHammocksCompat.RetryPending(this);
                return;
            }
            if (!SessionGateway.IsBubbleMember()) return;
            if (!CoordSpace.Ready) return;
            if (Time.timeScale <= 0.0001f) return;
            ItemComponents.RetryBindings();
            double localNow = _clock.LocalTimeMs;
            double serverNow = localNow + _clock.OffsetMs;
            if (Time.frameCount % 600 == 0 && _solidCargo.Count > 0) _solidCargo.RemoveWhere(IsNullShipItem);
            Vector3 originOffset = CoordSpace.RealToLocal(Vector3.zero);
            if (CoordSpace.ShiftingThisFrame || (originOffset - _lastOriginOffset).sqrMagnitude > 1e-10f)
            {
                _lastOriginOffset = originOffset;
                _originEpoch++;
            }

            int frame = Time.frameCount;
            var coop = Runtime.CoopBehaviour.Instance;
            var players = coop != null ? coop.Players : null;
            var boats = coop != null ? coop.Boats : null;
            Camera cam = players != null ? players.PickRenderCamera() : Camera.main;
            bool hasCamPos = cam != null;
            Vector3 camPos = hasCamPos ? cam.transform.position : Vector3.zero;
            Transform worldRoot = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null;
            bool checkedUnsyncedBoatHulls = false;
            bool hasUnsyncedBoatHulls = false;
            uint myNetId = SessionGateway.LocalNetId();
            bool looseStateChanged = false;
            for (int i = 0; i < _items.Count; i++)
            {
                var e = _items[i];
                if (IsBeltProjectionPending(e.InstanceId)) continue;
                // Unity can destroy a streamed item between registry scans. Its
                // managed reference survives, and accessing transform then throws.
                if (e.Item == null) continue;
                bool wasSettled = e.PuppetSettled;
                bool wasFloating = e.ClientFloatingOnCrest;
                if (e.HolderNetId == myNetId)
                {
                    e.PuppetSettled = false;
                    e.PuppetSettledWorld = false;
                    e.ClientFloatingOnCrest = false;
                    if (e.PendingDrop && e.Item != null && e.Item.held == null)
                    {
                        if (Time.unscaledTime <= e.PendingDropUntil)
                        {
                            StepPendingDropPose(e, worldRoot);
                            if (e.Item.itemRigidbodyC != null)
                                MoveProxyToItem(e.Item, kinematic: true, Vector3.zero, e.Item.itemRigidbodyC);
                        }
                        else
                        {
                            e.PendingDrop = false;
                        }
                    }
                    // Safety net: if a member dropped an item and the request gate already expired
                    // without a leader reply (e.g., silent loss across handover), never freeze forever.
                    if (!e.PendingDrop && !e.Gate.Pending && e.Item.held == null && !InPersonalInventory(e.Item) &&
                        !_deferredRejectedDrops.ContainsKey(e.InstanceId) && SessionGateway.IsBubbleMember())
                    {
                        SetHolder(e, 0);
                        e.Gate.ForgetPose();
                        if (wasSettled || wasFloating) looseStateChanged = true;
                        // Fall through so any buffered remote state can immediately apply.
                    }
                    else
                    {
                        if (wasSettled || wasFloating) looseStateChanged = true;
                        continue;   // I hold it → the game drives it locally
                    }
                }
                if (!e.Net.HasData) continue;
                // Distant ocean-floating items (>180 m from camera) throttle Crest sampling to 1/32nd frame,
                // waking immediately whenever FloatingOriginManager shifts (_originEpoch).
                if (e.ClientFloatingOnCrest &&
                    e.ClientFloatChecked &&
                    hasCamPos &&
                    e.SettledOriginEpoch == _originEpoch &&
                    ((i + frame) & 31) != 0 &&
                    ReferenceEquals(e.Item.held, null) &&
                    (e.Item.transform.position - camPos).sqrMagnitude > ItemStreamPolicy.ClientCrestMaxCameraDistSq)
                    continue;
                // Settled boat-local puppets ride their boat via Unity's parent hierarchy; settled world
                // puppets stay fixed until FloatingOriginManager shifts (_originEpoch). Revalidate 1/64th
                // per frame (~once per 0.6s) as a safety net against external edits or destroyed items,
                // except when an unsynced dynamic boat hull (e.g. showroom boat) overlaps a solid shore crate.
                if (e.PuppetSettled &&
                    !e.ClientFloatingOnCrest &&
                    (!e.PuppetSettledWorld || e.SettledOriginEpoch == _originEpoch) &&
                    ((i + frame) & 63) != 0 &&
                    ReferenceEquals(e.Item.held, null))
                {
                    if (!e.PuppetSettledWorld || !_solidCargo.Contains(e.Item))
                        continue;
                    if (!checkedUnsyncedBoatHulls)
                    {
                        EnsureActiveBoatHullsUpdated();
                        hasUnsyncedBoatHulls = HasActiveUnsyncedBoatHulls();
                        checkedUnsyncedBoatHulls = true;
                    }
                    if (!hasUnsyncedBoatHulls || !BlocksUnsyncedBoatHull(e))
                        continue;
                }
                // Newly instantiated prefabs bind their physics proxy during Start.
                if (e.Item.itemRigidbodyC == null) continue;
                if (PreserveNativeContainerPose(e))
                {
                    e.PuppetSettled = false;
                    e.PuppetSettledWorld = false;
                    e.ClientFloatingOnCrest = false;
                    if (wasSettled || wasFloating) looseStateChanged = true;
                    continue;   // native storage or stove owns the pose
                }
                if (InPersonalInventory(e.Item))
                {
                    e.PuppetSettled = false;
                    e.PuppetSettledWorld = false;
                    e.ClientFloatingOnCrest = false;
                    if (wasSettled || wasFloating) looseStateChanged = true;
                    continue;   // in local player's belt → the game drives it locally
                }

                // Every other item (free OR held by a remote player) is a kinematic PUPPET driven purely
                // by the host's stream. We disable the game's own ItemRigidbody so it can't fight the
                // network transform (the old jitter) or drift/destroy the item; the client never
                // simulates item physics, so piles can't diverge and a placed item can't end up inside
                // another collider and vanish. The last received pose is boat-local, so a settled item
                // keeps riding the boat after the host stops streaming it.
                bool held = e.HolderNetId != 0 && e.InventorySlot < 0;
                ItemRigidbody irb = e.Item.itemRigidbodyC;
                UpdateSolidCargo(e, held, irb);
                PrepareForRemotePose(e.Item, held);   // layer 2 while in a hand, else 0
                SetPuppet(e, true, irb);
                bool poseSettled = ApplyItemPose(e, irb, boats, worldRoot, localNow, serverNow, out Transform settledBoat, out bool settledWorld);
                MoveProxyToItem(e.Item, kinematic: true, Vector3.zero, irb);
                if (e.ClientFloatingOnCrest)
                {
                    e.PuppetSettled = false;
                    e.PuppetSettledWorld = false;
                    e.SettledOriginEpoch = _originEpoch;
                }
                else if (!held && poseSettled && e.PuppetApplied && settledBoat != null && e.Item.transform.parent == settledBoat)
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
                    e.PuppetSettledWorld = false;
                }
                if (e.PuppetSettled != wasSettled || e.ClientFloatingOnCrest != wasFloating)
                    looseStateChanged = true;
            }
            if (looseStateChanged) InvalidateLooseCache();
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
            double localNow = _clock.LocalTimeMs;
            double serverNow = localNow + _clock.OffsetMs;
            var coop = Runtime.CoopBehaviour.Instance;
            var boats = coop != null ? coop.Boats : null;
            Transform worldRoot = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null;
            for (int i = 0; i < _heldEntries.Count; i++)
            {
                var e = _heldEntries[i];
                if (e.Item == null || e.HeldSample == null || !e.Net.HasData) continue;
                if (e.HolderNetId == 0 || e.HolderNetId == SessionGateway.LocalNetId()) continue;
                if (InStove(e)) continue;
                bool heldInHand = e.InventorySlot < 0;
                if (e.Item is ShipItemBroom)
                    PrepareForRemotePose(e.Item, heldInHand);
                else if (heldInHand && e.Item is ShipItemSpyglass spy)
                    ItemComponents.TickRemoteSpyglassSlew(spy, Time.deltaTime);
                ApplyItemPose(e, null, boats, worldRoot, localNow, serverNow, out _, out _);
                MoveProxyToItem(e.Item, kinematic: true, Vector3.zero);
            }
        }

        private bool ApplyItemPose(ItemEntry e, ItemRigidbody irb, BoatSync boats, Transform worldRoot, double localNow, double serverNow, out Transform settledBoat, out bool settledWorld)
        {
            settledBoat = null;
            settledWorld = false;
            var target = e.Item.transform;
            if (e.HolderNetId != 0)
            {
                e.ClientFloatingOnCrest = false;
                e.HeldPose.InterpDelayMs = e.Net.InterpDelayMs;
                PlayerSync.ApplyCarriedPose(e.HeldPose, target, e.HolderNetId, localNow, serverNow);
                return false;
            }
            if (HooksHangMoreCompat.ProjectReplica(e.InstanceId, e.Item))
            {
                e.ClientFloatingOnCrest = false;
                // Settled puppets ride their parent as usual; the bounded hook poll also checks
                // for replacement objects and late holder movement while the puppet is sleeping.
                settledBoat = e.Item.currentActualBoat;
                settledWorld = settledBoat == null && (target.parent == null || target.parent == worldRoot);
                return settledWorld || settledBoat != null;
            }
            bool freeRemote = e.InventorySlot < 0 && e.RemotePose != null &&
                e.RemotePose.CrateId == 0 && e.RemotePose.CargoPort < 0 && !e.RemotePose.Attached &&
                e.Item.gameObject.activeInHierarchy;
            if (e.RemotePose?.Frame == CoordFrame.Boat)
            {
                e.ClientFloatingOnCrest = false;
                ushort boatIdx = e.RemotePose.BoatIndex;
                Transform boat = BoatLocator.FindByIndex(boatIdx);
                double tick = boats != null && boats.TryGetRenderTick(boatIdx, out double hullTick)
                    ? hullTick : serverNow - e.Net.InterpDelayMs;
                Transform parent = target.parent;
                bool justParentedToBoat = false;
                if (boat != null && freeRemote &&
                    (parent == null || parent == worldRoot || (parent == e.Item.currentActualBoat && parent != boat)))
                {
                    EnsureBoatParentState(e.Item, boatIdx);
                    justParentedToBoat = true;
                }
                if (boat != null && target.parent == boat)
                {
                    if (e.PendingDrop)
                    {
                        if (Time.unscaledTime <= e.PendingDropUntil && (!e.Net.HasData || tick < e.Net.OldestTick))
                        {
                            StepPendingDropPose(e, worldRoot);
                            if (justParentedToBoat) SyncBoatEmbarkTrigger(e.Item);
                            return false;
                        }
                        Vector3 preHandover = target.position;
                        bool netSettled = e.Net.ApplyLocalAt(target, tick, out bool localSettled) && localSettled;
                        FinishPendingDropHandover(e, target, preHandover);
                        ApplyDropBlendOffset(e, target);
                        if (justParentedToBoat || (netSettled && e.DropBlendRemaining <= 0f))
                            SyncBoatEmbarkTrigger(e.Item);
                        if (netSettled && e.DropBlendRemaining <= 0f)
                        {
                            settledBoat = boat;
                            return true;
                        }
                        return false;
                    }
                    bool settledByNet = e.Net.ApplyLocalAt(target, tick, out bool settled) && settled;
                    if (e.PendingDropHandover)
                        FinishPendingDropHandover(e, target, e.PendingDropHandoverWorld);
                    ApplyDropBlendOffset(e, target);
                    if (justParentedToBoat || (settledByNet && e.DropBlendRemaining <= 0f))
                        SyncBoatEmbarkTrigger(e.Item);
                    if (settledByNet && e.DropBlendRemaining <= 0f)
                    {
                        settledBoat = boat;
                        return true;
                    }
                    return false;
                }
                e.Net.ApplyAt(target, tick);
                if (e.PendingDropHandover)
                    FinishPendingDropHandover(e, target, e.PendingDropHandoverWorld);
                ApplyDropBlendOffset(e, target);
                return false;
            }
            if (freeRemote && e.Item.currentActualBoat != null && target.parent == e.Item.currentActualBoat)
                EnsureWorldParentState(e.Item);
            if (SessionGateway.IsBubbleMember() && freeRemote && e.ClientFloatingOnCrest)
            {
                if (!e.ClientFloatChecked)
                    RevalidateClientCrestFloat(e, irb);
                if (e.ClientFloatingOnCrest)
                {
                    ApplyClientCrestWavePose(e, target);
                    return false;
                }
            }
            double worldTick = e.FreePlayback != null
                ? e.FreePlayback.AdvanceExact(serverNow, localNow, InterpDelayMs)
                : serverNow - e.Net.InterpDelayMs;
            if (e.PendingDrop)
            {
                if (Time.unscaledTime <= e.PendingDropUntil && (!e.Net.HasData || worldTick < e.Net.OldestTick))
                {
                    StepPendingDropPose(e, worldRoot);
                    return false;
                }
                Vector3 preHandover = target.position;
                e.Net.ApplyAt(target, worldTick);
                FinishPendingDropHandover(e, target, preHandover);
                ApplyDropBlendOffset(e, target);
            }
            else
            {
                e.Net.ApplyAt(target, worldTick);
                if (e.PendingDropHandover)
                    FinishPendingDropHandover(e, target, e.PendingDropHandoverWorld);
                ApplyDropBlendOffset(e, target);
            }
            Transform worldParent = target.parent;
            bool worldSettled = e.DropBlendRemaining <= 0f && (worldParent == null || worldParent == worldRoot) && e.Net.IsSettledAt(worldTick);
            if (SessionGateway.IsBubbleMember() && freeRemote && worldSettled)
            {
                if (!e.ClientFloatChecked)
                    EvaluateClientCrestFloat(e, irb, target);
                if (e.ClientFloatingOnCrest)
                {
                    ApplyClientCrestWavePose(e, target);
                    return false;
                }
                if (!e.ClientFloatChecked)
                    return false;
            }
            else if (!freeRemote)
            {
                e.ClientFloatingOnCrest = false;
            }
            if (worldSettled)
            {
                settledWorld = true;
                return true;
            }
            return false;
        }

        private static Rigidbody ResolveFloater(ItemEntry e, ItemRigidbody irb)
        {
            var body = irb != null ? irb.GetBody() : null;
            if (e != null && irb != null && body != null && !e.FloaterResolved)
            {
                e.Floater = irb.GetComponent<Crest.SimpleFloatingObject>();
                e.FloaterResolved = true;
            }
            return body;
        }

        private static bool IsBuoyantOnClient(ItemEntry e, ShipItem item, ItemRigidbody irb)
        {
            if (item == null) return false;
            var body = ResolveFloater(e, irb);
            if (e?.Floater != null && body != null)
                return e.Floater._buoyancyCoeff > 0f;
            float mass = body != null && body.mass > 0.001f ? body.mass : Mathf.Max(0.01f, item.mass);
            return item.buoyancy >= mass;
        }

        private static float ComputeHydrostaticFloatOffsetY(ItemEntry e, ShipItem item, ItemRigidbody irb, float fallbackOffsetY)
        {
            var body = ResolveFloater(e, irb);
            float g = Mathf.Max(0.01f, Physics.gravity.magnitude);
            if (e?.Floater != null && e.Floater._buoyancyCoeff > 0.001f)
            {
                float eq = e.Floater._raiseObject - Mathf.Pow(g / e.Floater._buoyancyCoeff, 1f / 3f);
                return Mathf.Clamp(eq, -0.60f, 0.45f);
            }
            if (item != null)
            {
                float mass = body != null && body.mass > 0.001f ? body.mass : Mathf.Max(0.01f, item.mass);
                if (item.buoyancy >= mass)
                {
                    float raise = !item.big
                        ? 2.15f
                        : Mathf.Lerp(item.floaterMin, item.floaterHeight, Mathf.InverseLerp(1f, 2f, item.buoyancy / mass));
                    float eq = raise - Mathf.Pow(g, 1f / 3f);
                    return Mathf.Clamp(eq, -0.60f, 0.45f);
                }
            }
            return Mathf.Clamp(fallbackOffsetY, -0.60f, 0.45f);
        }

        private static bool HasSolidSupportBelow(ShipItem item, ItemRigidbody irb, Vector3 worldPos,
            out bool pendingItemSupport)
        {
            pendingItemSupport = false;
            int hits = Physics.RaycastNonAlloc(worldPos + Vector3.up * 0.35f, Vector3.down, _floatSupportHits, 0.95f, ~0, QueryTriggerInteraction.Ignore);
            Transform itemRoot = item != null ? item.transform : null;
            Transform proxyRoot = irb != null ? irb.transform : null;
            for (int i = 0; i < hits; i++)
            {
                var col = _floatSupportHits[i].collider;
                if (col == null || col is CharacterController) continue;
                var ct = col.transform;
                if (itemRoot != null && (ct == itemRoot || ct.IsChildOf(itemRoot))) continue;
                if (proxyRoot != null && (ct == proxyRoot || ct.IsChildOf(proxyRoot))) continue;
                var hitIrb = ct.GetComponentInParent<ItemRigidbody>();
                var hitShipItem = hitIrb == null ? ct.GetComponentInParent<ShipItem>() : null;
                if (hitIrb != null || hitShipItem != null)
                {
                    ShipItem supportItem = hitIrb != null ? hitIrb.GetShipItem() : hitShipItem;
                    if (supportItem != null && supportItem != item && Instance != null &&
                        Instance._byItem.TryGetValue(supportItem, out var supportEntry))
                    {
                        var supportState = PendingDropContact.ClassifyItemSupport(
                            supportEntry.HolderNetId, supportEntry.InventorySlot,
                            supportEntry.ClientFloatingOnCrest, supportEntry.ClientFloatChecked,
                            supportItem.currentActualBoat != null);
                        if (supportState == PendingDropContact.ItemSupportState.Solid)
                            return true;
                        if (supportState == PendingDropContact.ItemSupportState.PendingCheck)
                            pendingItemSupport = true;
                    }
                    continue;
                }
                if (ct.GetComponentInParent<CharacterController>() != null) continue;
                var attachedBody = col.attachedRigidbody;
                if (attachedBody != null &&
                    attachedBody.GetComponent<BoatMass>() == null &&
                    attachedBody.GetComponent<BoatHorizon>() == null)
                    continue;
                Transform root = ct.root;
                if (root != null && root.name.StartsWith("Coop", StringComparison.Ordinal)) continue;
                return true;
            }
            return false;
        }

        private static Vector3 WaveUpFromNormal(Vector3 normal)
        {
            Vector3 up = Vector3.Lerp(Vector3.up, normal.sqrMagnitude > 0.5f ? normal : Vector3.up, 0.7f);
            return up.sqrMagnitude > 1e-4f ? up.normalized : Vector3.up;
        }

        private static void RevalidateClientCrestFloat(ItemEntry e, ItemRigidbody irb)
        {
            var ocean = Crest.OceanRenderer.Instance;
            if (ocean == null || e.RemotePose == null || e.RemotePose.Frame != CoordFrame.World ||
                e.RemotePose.Nailed || e.Item == null || e.Item.currentActualBoat != null ||
                IsHanging(e.Item) || !IsBuoyantOnClient(e, e.Item, irb))
            {
                e.ClientFloatChecked = true;
                e.ClientFloatingOnCrest = false;
                return;
            }

            Vector3 wireWorldPos = CoordSpace.RealToLocal(e.RemotePose.Pos);
            if (Mathf.Abs(wireWorldPos.y - ocean.SeaLevel) > 8f)
            {
                e.ClientFloatChecked = true;
                e.ClientFloatingOnCrest = false;
                return;
            }

            var probe = e.WaveProbe ?? (e.WaveProbe = new Crest.SampleHeightHelper());
            probe.Init(wireWorldPos, 3f);
            if (!probe.Sample(out float waterY, out Vector3 normal))
            {
                if (++e.ClientFloatProbeTries >= 12)
                {
                    e.ClientFloatProbeTries = 0;
                    e.ClientFloatChecked = true;
                    e.ClientFloatingOnCrest = false;
                }
                return;
            }

            float offsetY = wireWorldPos.y - waterY;
            if (offsetY < ItemStreamPolicy.HostPlacidMinSurfaceOffset ||
                offsetY > ItemStreamPolicy.ClientCrestRevalidateBand ||
                HasSolidSupportBelow(e.Item, irb, wireWorldPos, out bool pendingItemSupport))
            {
                e.ClientFloatProbeTries = 0;
                e.ClientFloatChecked = true;
                e.ClientFloatingOnCrest = false;
                return;
            }
            if (pendingItemSupport)
            {
                if (++e.ClientFloatProbeTries >= 12)
                {
                    e.ClientFloatProbeTries = 0;
                    e.ClientFloatChecked = true;
                    e.ClientFloatingOnCrest = false;
                }
                return;
            }

            e.ClientFloatProbeTries = 0;
            e.ClientFloatChecked = true;

            Vector3 checkUp = WaveUpFromNormal(normal);
            Quaternion checkWaveTilt = Quaternion.FromToRotation(Vector3.up, checkUp);
            e.ClientFloatTargetBaseRot = Quaternion.Inverse(checkWaveTilt) * e.RemotePose.Rot;
            e.ClientFloatOffsetY = ComputeHydrostaticFloatOffsetY(e, e.Item, irb, offsetY);

            float dx = e.RemotePose.Pos.x - e.ClientFloatRealX;
            float dz = e.RemotePose.Pos.z - e.ClientFloatRealZ;
            if (dx * dx + dz * dz > 16f)
            {
                e.ClientFloatRealX = e.RemotePose.Pos.x;
                e.ClientFloatRealZ = e.RemotePose.Pos.z;
                e.ClientFloatBaseRot = e.ClientFloatTargetBaseRot;
            }
        }

        private static void EvaluateClientCrestFloat(ItemEntry e, ItemRigidbody irb, Transform target)
        {
            var ocean = Crest.OceanRenderer.Instance;
            if (ocean == null || e.RemotePose == null || e.RemotePose.Nailed || e.Item == null ||
                e.Item.currentActualBoat != null || IsHanging(e.Item) || !IsBuoyantOnClient(e, e.Item, irb))
            {
                e.ClientFloatChecked = true;
                e.ClientFloatingOnCrest = false;
                return;
            }

            Vector3 pos = target.position;
            if (Mathf.Abs(pos.y - ocean.SeaLevel) > 6f)
            {
                e.ClientFloatChecked = true;
                e.ClientFloatingOnCrest = false;
                return;
            }

            var probe = e.WaveProbe ?? (e.WaveProbe = new Crest.SampleHeightHelper());
            probe.Init(pos, 3f);
            if (!probe.Sample(out float waterY, out Vector3 normal))
            {
                if (++e.ClientFloatProbeTries >= 12)
                {
                    e.ClientFloatProbeTries = 0;
                    e.ClientFloatChecked = true;
                    e.ClientFloatingOnCrest = false;
                }
                return;
            }

            float offsetY = pos.y - waterY;
            bool inBand = offsetY >= ItemStreamPolicy.ClientCrestMinSurfaceOffset &&
                          offsetY <= ItemStreamPolicy.ClientCrestMaxSurfaceOffset;
            bool pendingItemSupport = false;
            bool solidBelow = inBand && HasSolidSupportBelow(e.Item, irb, pos, out pendingItemSupport);
            if (!solidBelow && pendingItemSupport)
            {
                if (++e.ClientFloatProbeTries >= 12)
                {
                    e.ClientFloatProbeTries = 0;
                    e.ClientFloatChecked = true;
                    e.ClientFloatingOnCrest = false;
                }
                return;
            }

            e.ClientFloatProbeTries = 0;
            bool canFloat = ItemStreamPolicy.IsClientCrestFloatCandidate(
                e.HolderNetId, e.InventorySlot, worldFrame: e.RemotePose.Frame == CoordFrame.World,
                e.RemotePose.CrateId, e.RemotePose.CargoPort, e.RemotePose.Attached, e.RemotePose.Nailed,
                onBoat: e.Item.currentActualBoat != null, isBuoyant: true, offsetY, solidBelow);

            e.ClientFloatChecked = true;
            if (canFloat)
            {
                Vector3 realPos = CoordSpace.LocalToReal(pos);
                Vector3 entryUp = WaveUpFromNormal(normal);
                Quaternion entryWaveTilt = Quaternion.FromToRotation(Vector3.up, entryUp);
                Quaternion baseRot = Quaternion.Inverse(entryWaveTilt) * target.rotation;
                e.ClientFloatRealX = realPos.x;
                e.ClientFloatRealZ = realPos.z;
                e.ClientFloatLastStepTime = Time.time;
                e.ClientFloatOffsetY = ComputeHydrostaticFloatOffsetY(e, e.Item, irb, offsetY);
                e.ClientFloatSmoothedDispY = pos.y - ocean.SeaLevel;
                e.ClientFloatSmoothedUp = entryUp;
                e.ClientFloatBaseRot = baseRot;
                e.ClientFloatTargetBaseRot = baseRot;
                e.ClientFloatingOnCrest = true;
            }
            else
            {
                e.ClientFloatingOnCrest = false;
            }
        }

        private static void ApplyClientCrestWavePose(ItemEntry e, Transform target)
        {
            var ocean = Crest.OceanRenderer.Instance;
            if (ocean == null) return;
            float now = Time.time;
            float dt = e.ClientFloatLastStepTime > 0f
                ? Mathf.Clamp(now - e.ClientFloatLastStepTime, 1e-4f, 0.5f)
                : Mathf.Max(Time.deltaTime, 1e-4f);
            e.ClientFloatLastStepTime = now;

            if (e.RemotePose != null)
            {
                float driftBlend = 1f - Mathf.Exp(-2.0f * dt);
                e.ClientFloatRealX = Mathf.Lerp(e.ClientFloatRealX, e.RemotePose.Pos.x, driftBlend);
                e.ClientFloatRealZ = Mathf.Lerp(e.ClientFloatRealZ, e.RemotePose.Pos.z, driftBlend);
                e.ClientFloatBaseRot = Quaternion.Slerp(e.ClientFloatBaseRot, e.ClientFloatTargetBaseRot, driftBlend);
            }

            Vector3 pos = CoordSpace.RealToLocal(new Vector3(e.ClientFloatRealX, 0f, e.ClientFloatRealZ));
            pos.y = ocean.SeaLevel + e.ClientFloatSmoothedDispY;
            var probe = e.WaveProbe ?? (e.WaveProbe = new Crest.SampleHeightHelper());
            probe.Init(pos, 3f);
            if (!probe.Sample(out float waterY, out Vector3 normal))
            {
                target.position = pos;
                return;
            }

            float blend = 1f - Mathf.Exp(-10f * dt);
            float targetDispY = (waterY - ocean.SeaLevel) + e.ClientFloatOffsetY;
            e.ClientFloatSmoothedDispY = Mathf.Lerp(e.ClientFloatSmoothedDispY, targetDispY, blend);
            pos.y = ocean.SeaLevel + e.ClientFloatSmoothedDispY;
            target.position = pos;

            Vector3 desiredUp = WaveUpFromNormal(normal);
            e.ClientFloatSmoothedUp = Vector3.Lerp(e.ClientFloatSmoothedUp, desiredUp, blend);
            if (e.ClientFloatSmoothedUp.sqrMagnitude > 1e-4f) e.ClientFloatSmoothedUp.Normalize();
            else e.ClientFloatSmoothedUp = Vector3.up;
            target.rotation = Quaternion.FromToRotation(Vector3.up, e.ClientFloatSmoothedUp) * e.ClientFloatBaseRot;
        }

        private static readonly RaycastHit[] _pendingDropHits = new RaycastHit[16];

        private static void StepPendingDropPose(ItemEntry e, Transform worldRoot)
        {
            if (e == null || e.Item == null) return;
            float dt = Mathf.Clamp(Time.deltaTime, 0f, 0.05f);
            Transform target = e.Item.transform;
            if (e.PendingDropFrame == CoordFrame.Boat)
            {
                Transform boat = BoatLocator.FindByIndex(e.PendingDropBoatIndex);
                if (boat == null) return;
                if (target.parent != boat || e.Item.currentActualBoat != boat || e.Item.currentWalkCol == null)
                    EnsureBoatParentState(e.Item, e.PendingDropBoatIndex);
                if (dt > 0f)
                {
                    e.PendingDropVel += boat.InverseTransformDirection(Physics.gravity) * dt;
                    Vector3 prevWorld = boat.TransformPoint(e.PendingDropPos);
                    Vector3 nextPos = e.PendingDropPos + e.PendingDropVel * dt;
                    Vector3 nextWorld = boat.TransformPoint(nextPos);
                    Quaternion rotWorld = boat.rotation * e.PendingDropRot;
                    bool hasBoatHit = TryClampPendingDropRay(e, prevWorld, nextWorld, rotWorld,
                        out Vector3 hitWorld, out Vector3 hitNormalWorld, out float boatFraction, out float boatHitDist);
                    Transform walkCol = e.Item.currentActualBoat == boat ? e.Item.currentWalkCol : null;
                    bool hasWalkHit = false;
                    Vector3 hitWalk = default;
                    Vector3 hitNormalWalk = Vector3.up;
                    float walkFraction = float.MaxValue;
                    float walkHitDist = float.MaxValue;
                    if (walkCol != null)
                    {
                        Vector3 prevWalk = walkCol.TransformPoint(e.PendingDropPos);
                        Vector3 nextWalk = walkCol.TransformPoint(nextPos);
                        Quaternion rotWalk = walkCol.rotation * e.PendingDropRot;
                        hasWalkHit = TryClampPendingDropRay(e, prevWalk, nextWalk, rotWalk,
                            out hitWalk, out hitNormalWalk, out walkFraction, out walkHitDist, requiredWalkCol: walkCol);
                    }
                    int chosen = PendingDropContact.SelectNearestContact(
                        hasBoatHit, boatFraction, boatHitDist,
                        hasWalkHit, walkFraction, walkHitDist);
                    if (chosen == 1)
                    {
                        e.PendingDropPos = boat.InverseTransformPoint(hitWorld);
                        Vector3 nLocal = boat.InverseTransformDirection(hitNormalWorld);
                        float vn = Vector3.Dot(e.PendingDropVel, nLocal);
                        if (vn < 0f) e.PendingDropVel -= nLocal * vn;
                    }
                    else if (chosen == 2)
                    {
                        e.PendingDropPos = walkCol.InverseTransformPoint(hitWalk);
                        Vector3 nLocal = walkCol.InverseTransformDirection(hitNormalWalk);
                        float vn = Vector3.Dot(e.PendingDropVel, nLocal);
                        if (vn < 0f) e.PendingDropVel -= nLocal * vn;
                    }
                    else
                    {
                        e.PendingDropPos = nextPos;
                    }
                }
                target.position = boat.TransformPoint(e.PendingDropPos);
                target.rotation = boat.rotation * e.PendingDropRot;
                return;
            }

            if (target.parent != null && target.parent != worldRoot)
                EnsureWorldParentState(e.Item);
            if (dt > 0f)
            {
                e.PendingDropVel += Physics.gravity * dt;
                Vector3 prevWorld = CoordSpace.Ready ? CoordSpace.RealToLocal(e.PendingDropPos) : e.PendingDropPos;
                Vector3 step = e.PendingDropVel * dt;
                Vector3 nextWorld = prevWorld + step;
                if (TryClampPendingDropRay(e, prevWorld, nextWorld, e.PendingDropRot, out Vector3 hitWorld, out Vector3 hitNormalWorld, out _, out _))
                {
                    Vector3 clamped = hitWorld;
                    e.PendingDropPos = CoordSpace.Ready ? CoordSpace.LocalToReal(clamped) : clamped;
                    float vn = Vector3.Dot(e.PendingDropVel, hitNormalWorld);
                    if (vn < 0f) e.PendingDropVel -= hitNormalWorld * vn;
                }
                else
                {
                    e.PendingDropPos += step;
                }
            }
            target.position = CoordSpace.Ready ? CoordSpace.RealToLocal(e.PendingDropPos) : e.PendingDropPos;
            target.rotation = e.PendingDropRot;
        }

        private static bool TryClampPendingDropRay(ItemEntry e, Vector3 fromWorld, Vector3 toWorld, Quaternion rotation,
            out Vector3 hitPoint, out Vector3 hitNormal, out float bestFraction, out float bestHitDist,
            Transform requiredWalkCol = null)
        {
            hitPoint = toWorld;
            hitNormal = Vector3.up;
            bestFraction = float.MaxValue;
            bestHitDist = float.MaxValue;
            Vector3 delta = toWorld - fromWorld;
            float dist = delta.magnitude;
            if (dist <= 1e-4f) return false;
            // The native pier/walk surface is an actual solid on Ignore Raycast (layer 2).
            // Preserve the water exclusion; layer-2 hits get additional physical support checks below.
            const int mask = ~(1 << 4);
            float distance = dist + (e.DropShape?.SearchDistance ?? PendingDropContact.Skin) + 0.01f;
            var buffer = _pendingDropHits;
            int hits = Physics.RaycastNonAlloc(fromWorld, delta / dist, buffer, distance, mask, QueryTriggerInteraction.Ignore);
            if (hits == buffer.Length) // NonAlloc does not retain the nearest hits when full.
            {
                buffer = Physics.RaycastAll(fromWorld, delta / dist, distance, mask, QueryTriggerInteraction.Ignore);
                hits = buffer.Length;
            }
            Transform itemRoot = e.Item.transform;
            ItemRigidbody itemRb = e.Item.itemRigidbodyC;
            Transform proxyRoot = itemRb != null ? itemRb.transform : null;
            bool found = false;
            for (int i = 0; i < hits; i++)
            {
                Collider col = buffer[i].collider;
                if (col == null || col is CharacterController) continue;
                Transform ct = col.transform;
                if (ct == itemRoot || ct.IsChildOf(itemRoot)) continue;
                if (proxyRoot != null && (ct == proxyRoot || ct.IsChildOf(proxyRoot))) continue;
                if (col.GetComponentInParent<CharacterController>() != null || IsAvatarCollider(ct)) continue;
                if (requiredWalkCol != null)
                {
                    if (ct != requiredWalkCol && !ct.IsChildOf(requiredWalkCol)) continue;
                    var hitIrb = col.GetComponentInParent<ItemRigidbody>();
                    bool isSolidCargo = hitIrb != null && SolidCargo(hitIrb.GetShipItem());
                    if (hitIrb != null && !isSolidCargo) continue;
                    if (col.gameObject.layer == 2 && !PendingDropContact.SupportsIgnoreRaycastHit(
                        Physics.GetIgnoreLayerCollision(e.DropShape?.Layer ?? 2, 2),
                        hitIrb != null,
                        col.GetComponentInParent<PickupableItem>() != null,
                        solidCargoSupport: isSolidCargo))
                        continue;
                    if (col.gameObject.layer != 2 && col.GetComponentInParent<PickupableItem>() != null)
                        continue;
                }
                else if (col.gameObject.layer == 2)
                {
                    var hitIrb = col.GetComponentInParent<ItemRigidbody>();
                    bool isSolidCargo = hitIrb != null && SolidCargo(hitIrb.GetShipItem());
                    if (!PendingDropContact.SupportsIgnoreRaycastHit(
                        Physics.GetIgnoreLayerCollision(e.DropShape?.Layer ?? 2, 2),
                        hitIrb != null,
                        col.GetComponentInParent<PickupableItem>() != null,
                        solidCargoSupport: isSolidCargo))
                        continue;
                }

                var hit = buffer[i];
                float approach = -Vector3.Dot(delta, hit.normal);
                float clearance = e.DropShape?.SurfaceClearance(hit.normal, rotation) ?? PendingDropContact.Skin;
                float above = Vector3.Dot(fromWorld - hit.point, hit.normal);
                if (!PendingDropContact.TryContact(above, approach, clearance, out float fraction) ||
                    !PendingDropContact.IsCloserContact(fraction, hit.distance, bestFraction, bestHitDist)) continue;
                bestFraction = fraction;
                bestHitDist = hit.distance;
                Vector3 contact = fromWorld + fraction * delta;
                hitPoint = contact + hit.normal * Mathf.Max(0f, clearance - Vector3.Dot(contact - hit.point, hit.normal));
                hitNormal = hit.normal;
                found = true;
            }
            return found;
        }

        private static bool IsAvatarCollider(Transform ct)
        {
            for (Transform t = ct; t != null; t = t.parent)
            {
                string n = t.name;
                if (n != null && (n.StartsWith("CoopPlayer_", StringComparison.Ordinal) || n == "CoopLocalAvatar"))
                    return true;
            }
            return false;
        }

        private static void FinishPendingDropHandover(ItemEntry e, Transform target, Vector3 preHandoverWorld)
        {
            e.PendingDrop = false;
            e.PendingDropHandover = false;
            Vector3 worldDiff = preHandoverWorld - target.position;
            if (worldDiff.sqrMagnitude > 1e-6f && worldDiff.sqrMagnitude <= 2.5f * 2.5f)
            {
                Transform parent = target.parent;
                e.DropBlendOffset = parent != null ? parent.InverseTransformVector(worldDiff) : worldDiff;
                e.DropBlendDuration = 0.16f;
                e.DropBlendRemaining = 0.16f;
            }
            else
            {
                e.DropBlendRemaining = 0f;
            }
        }

        private static void ApplyDropBlendOffset(ItemEntry e, Transform target)
        {
            if (e.DropBlendRemaining <= 0f || e.DropBlendDuration <= 0f) return;
            e.DropBlendRemaining = Mathf.Max(0f, e.DropBlendRemaining - Time.deltaTime);
            float t = e.DropBlendRemaining / e.DropBlendDuration;
            if (t <= 0f) return;
            if (target.parent != null)
                target.localPosition += e.DropBlendOffset * t;
            else
                target.position += e.DropBlendOffset * t;
        }

        private static void ResetItemPose(ItemEntry e)
        {
            e.PuppetSettled = false;
            e.PuppetSettledWorld = false;
            e.ClientFloatingOnCrest = false;
            e.ClientFloatChecked = false;
            e.ClientFloatProbeTries = 0;
            e.ClientFloatLastStepTime = 0f;
            e.PendingDrop = false;
            e.PendingDropHandover = false;
            e.DropBlendRemaining = 0f;
            e.Net.Clear();
            e.ClearHeldPose();
            e.FreePlayback = null;
        }

        /// <summary>Host: one pose sample of the client holding the item goes into the buffer
        /// <see cref="ApplyClientHeldOnHost"/> plays. A change of frame starts the buffer again.</summary>
        private void BufferClientHeldPose(ItemEntry e, ItemRequestMsg msg)
        {
            if (ItemComponents.InStove(e.Item)) return;
            CoordFrame frame = msg.Frame;
            ushort boatIndex = msg.BoatIndex;
            Vector3 pos = msg.Pos;
            Quaternion rot = msg.Rot;
            Vector3 vel = msg.Vel;
            if (!TrySanitizeDedicatedWirePose(ref frame, ref boatIndex, ref pos, ref rot, ref vel))
                return;
            msg.Frame = frame;
            msg.BoatIndex = boatIndex;
            msg.Pos = pos;
            msg.Rot = rot;
            msg.Vel = vel;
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

        // Per-type state (cooking / consumption)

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
                var state = BuildState(e, _clock.ServerTick);
                RecordHostSentPose(e, state, clearDeferredFar: true);
                SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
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
            long tick = _clock.ServerTick;
            for (int i = from; i < end; i++)
            {
                var e = _items[i];
                if (e.Item == null || e.ParkedRemoteHand || IsBeltProjectionPending(e.InstanceId) || DeckAuthorityHeld(e) ||
                    PendingBoatDrop(e) || _pendingLegacyLampHooks.ContainsKey(e.Item) || IsOnForeignDedicatedBoat(e.Item)) continue;
                ResolveComponents(e);
                if (IsLeavingScene(e)) continue;
                bool dedicatedBelt = SessionGateway.IsDedicatedActive && e.InventorySlot >= 0;
                // Keep belt poses out of the ordinary stream. A tracked burning lamp has
                // one existing simulator (this leader) and needs its fuel/final off saved.
                if (dedicatedBelt && (!(e.Item is ShipItemLight) || e.HolderNetId == 0)) continue;
                // Other callers of BuildState (operation capture, pose stream) advance the revision too,
                // so compare with the revision this pass last sent rather than with the value before the call.
                // Probe semantic state without BuildPose first; compute wire pose only when broadcasting.
                if (!CanPublishRestoredWallPose(e.Item, e.InstanceId)) continue;
                var state = BuildSemanticProbe(e, tick);
                if (e.Revision != e.SentRevision)
                {
                    e.SentRevision = e.Revision;
                    PopulateStatePose(e, tick, state);
                    ZeroInactiveStateVelocity(e, state);
                    RecordHostSentPose(e, state);
                    SessionGateway.Send(state, dedicatedBelt ? LiteNetLib.DeliveryMethod.ReliableOrdered :
                        LiteNetLib.DeliveryMethod.Unreliable);
                    e.SemanticActive = !dedicatedBelt;
                }
                else if (e.SemanticActive)
                {
                    PopulateStatePose(e, tick, state);
                    ZeroInactiveStateVelocity(e, state);
                    RecordHostSentPose(e, state, clearDeferredFar: true);
                    SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    e.SemanticActive = false;
                }
            }
        }

        private void ZeroInactiveStateVelocity(ItemEntry e, ItemStateMsg state)
        {
            if (e == null || state == null) return;
            if (!e.WasActive && (e.HolderNetId == 0 || e.HolderNetId == SessionGateway.LocalNetId()))
            {
                state.Vel = Vector3.zero;
                e.HaveLast = false;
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

        // Рыбалка: косметика заброса. Леска/боббер — локальная физика держащего; остальные машины
        // видели удочку «без лески» (боббер висит у удилища на min-длине). Держащий (rod.held != null —
        // поле ставит только машина реального держателя) стримит позицию боббера (real-space) + длину
        // лески + изгиб ~10 Гц; хост ретранслирует. Получатель делает боббер кинематическим и ведёт его
        // к цели, а длину подставляет в currentTargetLength — ванильный ExtraLateUpdate сам лерпит
        // linearLimit и рисует леску (UpdateRope). Поток пропал (дроп/дисконнект) → таймаут, физика
        // боббера возвращается.

        // Protocol 75 retires the legacy unclocked RodState stream; keep its wire slot reserved.
        public void OnRodState(RodStateMsg msg, LiteNetLib.NetPeer fromPeer) { }

        internal HashSet<int> CollectRemotePersonalSaveExclusionIds()
        {
            var ids = new HashSet<int>();
            uint localNetId = SessionGateway.LocalNetId();
            foreach (var item in _hiddenVisuals.Keys)
            {
                if (item == null) continue;
                var sp = item.GetComponent<SaveablePrefab>();
                if (sp != null && sp.instanceId > 0)
                    ids.Add(sp.instanceId);
            }
            for (int i = 0; i < _items.Count; i++)
            {
                var e = _items[i];
                if (e == null || e.Item == null) continue;
                if (e.InventorySlot < 0 || e.HolderNetId == 0u || e.HolderNetId == localNetId) continue;
                var sp = e.Item.GetComponent<SaveablePrefab>();
                if (sp != null && sp.instanceId > 0)
                    ids.Add(sp.instanceId);
                else if (e.InstanceId > 0)
                    ids.Add(e.InstanceId);
            }
            return ids;
        }

        public void Clear()
        {
            _pendingEmbarks = null;
            ClearDeckRecovery();
            ClearPublicScrollPresentations();
            ClearOrphanHandWatchdog();
            EconomyOverhaulCompat.ClearConditions();
            _wallPreview = null;
            HeldProbe.Reset();
            _solidCargo.Clear();
            _activeBoatHulls.Clear();
            _activeBoatHullsFrame = -1;
            foreach (var e in _items)
                if (e != null && e.Item != null)
                    RestoreTeardownItem(e);
            if (_hiddenVisuals.Count > 0)
            {
                var leftoverHidden = new List<ShipItem>(_hiddenVisuals.Keys);
                for (int i = 0; i < leftoverHidden.Count; i++)
                    RestoreHiddenVisualsOnly(leftoverHidden[i], restoreScale: !InPersonalInventory(leftoverHidden[i]));
                _hiddenVisuals.Clear();
            _pendingLegacyLampHooks.Clear();
            _pendingLegacyLampScratch.Clear();
            }

            ClearInstruments();

            _items.Clear();
            _heldEntries.Clear();
            _instrumentEntries.Clear();
            _looseFrameCache.Clear();
            _looseCacheFrame = -1;
            _looseCacheLeader = _looseCacheMember = false;
            _byItem.Clear();
            _byInstanceId.Clear();
            _localHeld.Clear();
            _ownShoreDrops.Clear();
            _poseScratch.Clear();
            _pendingDynamic.Clear();
            _deferredAcceptedRequests.Clear();
            _deferredAcceptedBlockedScratch.Clear();
            _pendingDropBaselineGate.Reset();
            _expiredInteractionRecovery = default; _expiredInteractionRecoveryRoute = default;
            _suppressNextDrop.Clear();
            ClearOperations();
            PreserveHostIdsForOfflineRejoin();
            ClearItemProjectionLosses();
            ClearLegacyMissionContinuations();
            _hostIds.Clear();
            _pendingDedicatedManifest = false;
            _blockedDeckSpawns.Clear();
            ClearDeferredBootstrapSpawns();
            _restoringItems.Clear();
            _tombstones.Clear();
            _serverEvicted.Clear();
            _givenItems.Clear();
            ClearAuthoritativeCargoAge();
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
            _pendingCargoRequests.Clear();
            _cargoRequestScratch.Clear();
            _nextCargoRetry = _nextCargoRejectLog = 0f;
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
            _pendingSpawnPassRemaining = 0;
            _aoiPlayerPos.Clear();
            _aoiOccupiedBoats.Clear();
            Array.Clear(_floatSupportHits, 0, _floatSupportHits.Length);
            _recentSupportWakeObjectId = 0;
            _recentSupportWakeFrame = -1;
            _oceanDriftTick = 0;
            _restDriftTick = 0;
            _nextPendingSpawnCheck = 0f;
            _extraScratch = null;
            _spawnWait.Clear();
            _pendingMissionGoods.Clear();
            _hasLegacyMissionHints = false;
            _nextRequest = 0;
            ClearTradeSaleSession();
            _puppetAwaitingStart.Clear();
            _puppetStartScratch.Clear();
            ItemComponents.Clear();
            HangingHammocksCompat.Clear();
            _localClaimed.Clear();
            _pendingBeltWithdrawals.Clear();
            _droppedBeforeBind.Clear();
            _deferredDedicatedBeltConsumes.Clear();
            _serverBeltIds.Clear();
            _pendingBeltProjections.Clear();
            _activeBeltRepairRuns.Clear();
            _pendingBootstrapMemberships.Clear();
            _nextBootstrapMembershipRetry = 0f;
            _bootstrapMembershipResync = default;
            _pendingClientItems.Clear();
            _cargoAfterAuthor.Clear();
            _cargoAfterAuthorDone.Clear();
            _baselineItems.Clear();
            _saveIdentity.Clear();
            _seededServerRevisions.Clear();
            _authoredResults.Clear();
            _authoredIdentity.Clear();
            _authoredPersonalCartPorts.Clear();
            _hostHeldFromBelt.Clear();
            _authoringItem = null;
            _consumingItem = null;
            _pendingAuthored.Clear();
            _completedAuthors.Clear();
            _authorSpawnRetries.Clear();
            _debugSpawnItems.Clear();
            _batchRetryAt = _authorSpawnRetryAt = 0f;
            _receiveBoatCaches = null;
            _receivingClientLifecycle = _clientIndexDirty = false;
            _receivingBatch = _consumeRefresh = false;
            _pendingHeldItem = null;
            _seenHeld = null;
            _seenHeldFrame = -1;
            _gp = null;
            _rejectedPoseLogged.Clear();
            ClearRemoteBroomStates();
            _refreshTimer = 0f;
            _sendTimer = 0f;
            _heldPoseTimer = 0f;
            _extraTimer = 0f; _extraCursor = 0;
            ClearOarStroke();
            _remoteOarOverWater.Clear();
            _baselineReady = false;
            _baselineCount = -1;
            _baselineChangedAt = 0f;
            _last = "—";
            _lastEventTick = 0L;
        }
    }
}
