using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class SupportWakePolicy
    {
        internal const float HorizontalPad = 0.15f;
        internal const float DownwardPad = 0.05f;
        internal const float UpwardReach = 2.50f;
        internal const float FallbackBoxSize = 0.8f;
        internal const float WakeDynamicTimerMin = 1.0f;
        internal const float DeferredReleaseDynamicTimerMin = 0.5f;
        internal const float WakeHostMovingWindow = 0.45f;
        internal const float MinFixedFramesSinceSpawn = 6f;

        internal static void ComputeQueryBox(
            float minX, float minY, float minZ,
            float maxX, float maxY, float maxZ,
            out float centerX, out float centerY, out float centerZ,
            out float halfX, out float halfY, out float halfZ)
        {
            float qMinX = minX - HorizontalPad;
            float qMinY = minY - DownwardPad;
            float qMinZ = minZ - HorizontalPad;
            float qMaxX = maxX + HorizontalPad;
            float qMaxY = maxY + UpwardReach;
            float qMaxZ = maxZ + HorizontalPad;
            centerX = (qMinX + qMaxX) * 0.5f;
            centerY = (qMinY + qMaxY) * 0.5f;
            centerZ = (qMinZ + qMaxZ) * 0.5f;
            halfX = Math.Max(0f, (qMaxX - qMinX) * 0.5f);
            halfY = Math.Max(0f, (qMaxY - qMinY) * 0.5f);
            halfZ = Math.Max(0f, (qMaxZ - qMinZ) * 0.5f);
        }

        internal static bool ShouldWakeCandidate(
            bool sold, bool nailed, bool locallyHeld, bool activeInHierarchy,
            bool sameBoatOrSelf, bool irbEnabled, bool irbAttached, bool irbInStove,
            bool inBox, bool inInventorySlot, bool hanging, bool componentInStove,
            bool hasTrackedEntry, bool deckAuthorityHeld, uint holderNetId,
            int trackedInventorySlot, bool trackedInStove, int crateId, int cargoPort)
        {
            if (!sold || nailed || locallyHeld || !activeInHierarchy) return false;
            if (!sameBoatOrSelf) return false;
            if (!irbEnabled || irbAttached || irbInStove || inBox || inInventorySlot) return false;
            if (hanging || componentInStove) return false;
            if (hasTrackedEntry && (deckAuthorityHeld || holderNetId != 0 || trackedInventorySlot >= 0 ||
                trackedInStove || crateId != 0 || cargoPort >= 0))
                return false;
            return true;
        }

        internal static bool ShouldDeferWakeForSleep(bool gameSleeping, bool holdsSleepingCargo)
            => gameSleeping || holdsSleepingCargo;

        internal static bool CanUnlockKinematicBody(
            bool playing, bool recovering, bool inShipyard, float kinematicItemsTimer,
            bool debugForceKinematicBoat, bool debugForceKinematic, bool outOfRange,
            float fixedFramesSinceSpawn, bool hasCollider)
            => playing && !recovering && !inShipyard && kinematicItemsTimer <= 0f &&
               !debugForceKinematicBoat && !debugForceKinematic && !outOfRange &&
               fixedFramesSinceSpawn >= MinFixedFramesSinceSpawn && hasCollider;

        internal static bool ShouldKeepDeferredDynamicTimer(bool hasDeferredRelease, bool isKinematic)
            => hasDeferredRelease && !isKinematic;
    }

    internal static class LeaderPromotionPhysicsPolicy
    {
        internal const float HandoverVelocitySqrThreshold = 1e-4f;

        /// <summary>
        /// Items in personal belt slots, locally held in hand, inside boxes, or inside stoves
        /// are owned by native container/hand physics and must skip puppet promotion transitions.
        /// </summary>
        internal static bool ShouldSkipPromotionPhysics(
            bool inPersonalInventory, bool hasInventorySlot,
            bool locallyHeld, bool hasHeldPointer,
            bool hasCurrentBox, bool inStove)
            => inPersonalInventory || hasInventorySlot || locallyHeld || hasHeldPointer || hasCurrentBox || inStove;

        /// <summary>
        /// Decides whether an item actually had puppet state applied and needs release restoration
        /// on leader promotion. Items that were never puppeted (such as an embedded host's own
        /// scene items during initial Epoch 1 -> Epoch 2 failover) return false so their colliders
        /// and rigidbodies stay completely untouched.
        /// </summary>
        internal static bool NeedsPuppetRelease(
            bool irbEnabled, bool puppetApplied, bool awaitingStart,
            bool hasBody, bool detectCollisions)
            => !irbEnabled || puppetApplied || awaitingStart || (hasBody && !detectCollisions);

        /// <summary>
        /// Decides whether proxy colliders may be re-enabled when releasing a formerly-puppeted
        /// item back to vanilla ItemRigidbody.FixedUpdate().
        /// </summary>
        internal static bool CanEnableCollidersOnRelease(
            bool disableCol, bool inStove, bool hasCurrentBox,
            bool hasInventorySlot, bool inPersonalInventory)
            => !disableCol && !inStove && !hasCurrentBox && !hasInventorySlot && !inPersonalInventory;

        /// <summary>
        /// True when a handover pose carries non-trivial linear or angular velocity that should
        /// be restored immediately onto an eligible rigidbody.
        /// </summary>
        internal static bool HasHandoverVelocity(float linearVelSqrMagnitude, float angularVelSqrMagnitude)
            => linearVelSqrMagnitude > HandoverVelocitySqrThreshold ||
               angularVelSqrMagnitude > HandoverVelocitySqrThreshold;

        /// <summary>
        /// Decides whether a handover item with non-zero velocity may be unlocked from kinematic
        /// immediately in ApplyHandoverDeckItems(..., restoreVelocity: true). Resting items stay
        /// kinematic so vanilla ItemRigidbody.FixedUpdate() enforces all vanilla guards.
        /// </summary>
        internal static bool CanMakeDynamicForHandoverVelocity(
            bool sold, bool nailed, bool held, bool attached,
            bool inStove, bool hasCurrentBox, bool hasInventorySlot, bool inPersonalInventory,
            bool holdsSleepingCargo,
            bool playing, bool currentlyLoading, bool recovering,
            bool sleeping, bool inBed, bool inShipyard,
            float kinematicItemsTimer, bool outOfRange)
            => sold && !nailed && !held && !attached &&
               !inStove && !hasCurrentBox && !hasInventorySlot && !inPersonalInventory &&
               !holdsSleepingCargo &&
               playing && !currentlyLoading && !recovering &&
               !sleeping && !inBed && !inShipyard &&
               kinematicItemsTimer <= 0f && !outOfRange;
    }

    public sealed partial class ItemSync
    {
        private static readonly List<Collider> PuppetColliders = new List<Collider>();

        /// <summary>
        /// Client: free cargo whose puppet proxy stays solid. The game counts every solid collider a
        /// held item's proxy touches as an obstacle (PickupableItemCollisionChecker); a puppet's are
        /// off, so a crate in the guest's hand went through the cargo lying on deck and could be put
        /// down inside it. A kinematic solid proxy pushes no other puppet (they are kinematic too) and
        /// is moved only by the host's stream. Kept as a set, read by <see cref="SetPuppet"/> and
        /// <see cref="MoveProxyToItem"/>: switching the colliders off and on again every frame would
        /// send the hand's checker a fresh OnTriggerEnter each time without an exit.
        /// </summary>
        private static readonly HashSet<ShipItem> _solidCargo = new HashSet<ShipItem>();
        private static readonly Predicate<ShipItem> IsNullShipItem = item => item == null;

        private static bool SolidCargo(ShipItem item)
            => item != null && item.held == null && _solidCargo.Contains(item);

        private struct ActiveBoatHullVolume
        {
            public Vector3 Center;
            public Bounds Bounds;
            public bool HasBounds;
        }
        private static readonly List<ActiveBoatHullVolume> _activeBoatHulls = new List<ActiveBoatHullVolume>(8);
        private static int _activeBoatHullsFrame = -1;

        private static AccessTools.FieldRef<Crest.SimpleFloatingObject, Crest.SampleHeightHelper> _floaterHelperRef;
        private static AccessTools.FieldRef<Crest.SampleHeightHelper, Vector3[]> _helperQueryResultRef;
        private static FieldInfo _fFloaterHelper;
        private static FieldInfo _fHelperQueryResult;
        private static bool _floaterWaveRefTried;

        private static bool TryReadFloaterWaterY(Crest.SimpleFloatingObject floater, Crest.OceanRenderer ocean, out float waterY)
        {
            waterY = 0f;
            if (floater == null || ocean == null) return false;
            try
            {
                if (!_floaterWaveRefTried)
                {
                    _floaterWaveRefTried = true;
                    try { _floaterHelperRef = AccessTools.FieldRefAccess<Crest.SimpleFloatingObject, Crest.SampleHeightHelper>("_sampleHeightHelper"); }
                    catch { _floaterHelperRef = null; }
                    try { _helperQueryResultRef = AccessTools.FieldRefAccess<Crest.SampleHeightHelper, Vector3[]>("_queryResult"); }
                    catch { _helperQueryResultRef = null; }
                    if (_floaterHelperRef == null)
                        _fFloaterHelper = typeof(Crest.SimpleFloatingObject).GetField("_sampleHeightHelper", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_helperQueryResultRef == null)
                        _fHelperQueryResult = typeof(Crest.SampleHeightHelper).GetField("_queryResult", BindingFlags.NonPublic | BindingFlags.Instance);
                }
                Crest.SampleHeightHelper helper = _floaterHelperRef != null
                    ? _floaterHelperRef(floater)
                    : _fFloaterHelper?.GetValue(floater) as Crest.SampleHeightHelper;
                if (helper == null) return false;
                Vector3[] result = _helperQueryResultRef != null
                    ? _helperQueryResultRef(helper)
                    : _fHelperQueryResult?.GetValue(helper) as Vector3[];
                if (result == null || result.Length == 0) return false;
                waterY = ocean.SeaLevel + result[0].y;
                return true;
            }
            catch { return false; }
        }

        private static void EnsureActiveBoatHullsUpdated()
        {
            try
            {
                int frame = Time.frameCount;
                if (_activeBoatHullsFrame == frame) return;
                _activeBoatHullsFrame = frame;
                _activeBoatHulls.Clear();
                var boats = BoatLocator.FindAllBoats();
                for (int i = 0; i < boats.Count; i++)
                {
                    Transform hull = boats[i];
                    if (hull == null || !hull.gameObject.activeInHierarchy) continue;
                    Transform body = hull.parent;
                    if (body == null) continue;
                    // Owned/bubble-slaved boats are kept kinematic by BoatSync on Bubble Members,
                    // so a dockside solid cargo puppet cannot shove them. Unpurchased showroom
                    // hulls (SaveableObject.extraSetting == false) are never slaved by BoatSync
                    // in either Dedicated or legacy P2P and simulate dynamically locally, so they
                    // must always stay protected (even during brief BoatHorizon kinematic windows).
                    SaveableObject so = body.GetComponent<SaveableObject>();
                    bool owned = so == null || so.extraSetting;
                    ushort boatIdx = BoatLocator.IndexOf(hull);
                    if (owned && boatIdx != BoatLocator.NoBoat && SessionGateway.DrivesRemoteBoat(boatIdx))
                        continue;
                    var col = body.GetComponent<Collider>();
                    bool hasBounds = col != null && col.enabled;
                    Bounds bounds = default;
                    if (hasBounds)
                    {
                        bounds = col.bounds;
                        bounds.Expand(0.75f);
                    }
                    _activeBoatHulls.Add(new ActiveBoatHullVolume
                    {
                        Center = body.position,
                        Bounds = bounds,
                        HasBounds = hasBounds,
                    });
                }
            }
            catch { }
        }

        private static bool HasActiveUnsyncedBoatHulls() => _activeBoatHulls.Count > 0;

        private static bool IsNearUnsyncedBoatHull(Vector3 worldPos)
        {
            try
            {
                EnsureActiveBoatHullsUpdated();
                for (int i = 0; i < _activeBoatHulls.Count; i++)
                {
                    var h = _activeBoatHulls[i];
                    if ((worldPos - h.Center).sqrMagnitude > 35f * 35f) continue;
                    if (h.HasBounds ? h.Bounds.Contains(worldPos) : (worldPos - h.Center).sqrMagnitude <= 16f * 16f)
                        return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// World-frame kinematic cargo puppets keep their ItemRigidbody in _shifting world (layer 2),
        /// which collides solidly with layer 13 (BoatCapsule). On an unsynced dynamic hull such as an
        /// unpurchased showroom boat, an immovable kinematic box inside BoatCapsule shoves the hull
        /// underwater. Suppress PuppetSolid whenever a world-frame cargo puppet overlaps an unsynced
        /// hull. Owned-boat cargo travels in CoordFrame.Boat (proxy on walkCol) and exits early below.
        /// </summary>
        private bool BlocksUnsyncedBoatHull(ItemEntry e)
        {
            if (e == null || e.Item == null) return false;
            if (e.RemotePose != null && e.RemotePose.Frame == CoordFrame.Boat) return false;
            Vector3 itemPos = e.Item.transform.position;
            if (IsNearUnsyncedBoatHull(itemPos)) return true;
            if (e.RemotePose != null && e.RemotePose.Frame == CoordFrame.World && CoordSpace.Ready)
            {
                Vector3 realLocal = CoordSpace.RealToLocal(e.RemotePose.Pos);
                if ((realLocal - itemPos).sqrMagnitude > 0.01f && IsNearUnsyncedBoatHull(realLocal))
                    return true;
            }
            return false;
        }

        private void UpdateSolidCargo(ItemEntry e, bool held, ItemRigidbody irb)
        {
            if (!held && e.InventorySlot < 0 && IsCargo(e) && FreeProxy(e, irb) && !BlocksUnsyncedBoatHull(e))
                _solidCargo.Add(e.Item);
            else
                _solidCargo.Remove(e.Item);
        }

        private static bool IsCargo(ItemEntry e)
        {
            if (!e.CargoResolved) { e.Cargo = IsCargo(e.Item); e.CargoResolved = true; }
            return e.Cargo;
        }

        /// <summary>Cargo: what the game carries in both hands, trade goods and crates.</summary>
        internal static bool IsCargo(ShipItem item)
            => item != null && (item.big || item is ShipItemCrate || item.GetComponent<Good>() != null);

        /// <summary>A proxy the game would keep solid: not in a belt slot, a crate, a stove.</summary>
        private static bool FreeProxy(ItemEntry e, ItemRigidbody irb)
        {
            var item = e.Item;
            if (!item.gameObject.activeInHierarchy || InStove(e)) return false;
            return irb != null && !irb.inStove && irb.GetCurrentBox() == null && irb.GetCurrentInventorySlot() == null;
        }

        // Items that must be puppets but whose ItemRigidbody.Start has not run yet (see SetPuppet).
        private static readonly HashSet<ShipItem> _puppetAwaitingStart = new HashSet<ShipItem>();
        private static readonly List<ShipItem> _puppetStartScratch = new List<ShipItem>();

        /// <summary>Postfix of ItemRigidbody.Start: fix ResetPos() back onto walkCol if the item is
        /// already parented to a boat, complete deferred BoatMass registration, and finish puppet setup
        /// before item physics makes its first step.</summary>
        internal static void OnItemRigidbodyStart(ItemRigidbody proxy)
        {
            if (proxy == null) return;
            try
            {
                var item = proxy.GetShipItem();
                if (item != null && item.currentActualBoat != null && item.currentWalkCol != null &&
                    !proxy.inStove && proxy.GetCurrentBox() == null && proxy.GetCurrentInventorySlot() == null)
                {
                    if (proxy.transform.parent != item.currentWalkCol)
                        proxy.transform.parent = item.currentWalkCol;
                    proxy.ForceRigidbodyToWalkCol();
                    if (_fItemRigidbodyOnBoat == null)
                        _fItemRigidbodyOnBoat = typeof(ItemRigidbody).GetField("onBoat", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_fItemRigidbodyOnBoat != null)
                        _fItemRigidbodyOnBoat.SetValue(proxy, true);
                    var boatMass = item.currentActualBoat.parent != null
                        ? item.currentActualBoat.parent.GetComponent<BoatMass>() : null;
                    if (boatMass != null) boatMass.AddItem(proxy);
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] OnItemRigidbodyStart: " + e.Message); }
            ReleaseGivenItem(proxy);
            PuppetStarted(proxy);
            FinishStoredReplicaStart(proxy);
        }

        private static void ReleaseGivenItem(ItemRigidbody proxy)
        {
            var sync = Instance;
            if (sync == null || sync._givenItems.Count == 0 || proxy == null) return;
            try
            {
                var item = proxy.GetShipItem();
                if (item == null) return;
                int id = InstanceIdOf(item);
                if (id <= 0 || !sync._givenItems.Remove(id)) return;
                if (item.wallAttachment && item.held == null && !item.nailed && !proxy.inStove &&
                    proxy.GetCurrentBox() == null && proxy.GetCurrentInventorySlot() == null &&
                    CrateIdOf(item) == 0 && !IsHanging(item))
                    SetProxyAttached(item, false);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] ReleaseGivenItem: " + e.Message); }
        }

        internal static void PuppetStarted(ItemRigidbody proxy)
        {
            if (_puppetAwaitingStart.Count == 0 || proxy == null) return;
            var item = proxy.GetShipItem();
            if (item == null || !_puppetAwaitingStart.Contains(item)) return;
            FinishPuppet(item);
        }

        private static void FinishPuppet(ShipItem item)
        {
            SetPuppet(item, true);
            // One-shot callers moved the proxy while there was no body to move.
            MoveProxyToItem(item, kinematic: true, Vector3.zero);
        }

        /// <summary>The same from Tick, for a game where the Start patch did not install.</summary>
        private static void TickPuppetsAwaitingStart()
        {
            if (_puppetAwaitingStart.Count == 0) return;
            _puppetStartScratch.Clear();
            _puppetStartScratch.AddRange(_puppetAwaitingStart);
            foreach (var item in _puppetStartScratch)
            {
                ItemRigidbody irb = null;
                try { irb = item != null ? item.GetItemRigidbody() : null; } catch { }
                if (irb == null) { _puppetAwaitingStart.Remove(item); continue; }
                if (irb.GetBody() == null) continue;
                FinishPuppet(item);
            }
            _puppetStartScratch.Clear();
        }

        private static void InvalidatePuppetState(ShipItem item)
        {
            if (item != null && Instance != null && Instance._byItem.TryGetValue(item, out var entry))
            {
                entry.PuppetApplied = false;
                entry.PuppetSettled = false;
                entry.PuppetSettledWorld = false;
            }
        }

        /// <summary>
        /// Entry-backed fast path for <see cref="SetPuppet(ShipItem, bool, bool)"/> called every frame in
        /// <see cref="ApplyRemote"/>: avoids collider hierarchy scans and reflection on already-puppeted
        /// items whose puppet/solid/probe/wall-attach flags and rigidbody state have not changed.
        /// </summary>
        private static void SetPuppet(ItemEntry e, bool puppet, ItemRigidbody preloadedIrb = null)
        {
            if (e == null || e.Item == null) return;
            var item = e.Item;
            if (!puppet)
            {
                e.PuppetApplied = false;
                SetPuppet(item, false);
                return;
            }
            try
            {
                var irb = preloadedIrb != null ? preloadedIrb : item.GetItemRigidbody();
                var body = irb != null ? irb.GetBody() : null;
                if (irb != null && body != null)
                {
                    bool keepWallAttachDriver = item.wallAttachment && item.held != null;
                    bool probed = !keepWallAttachDriver && HeldProbe.Holds(item);
                    bool solid = !probed && !keepWallAttachDriver && SolidCargo(item);
                    if (e.PuppetApplied &&
                        e.PuppetWallAttachDriver == keepWallAttachDriver &&
                        e.PuppetProbed == probed &&
                        e.PuppetSolid == solid &&
                        irb.enabled == keepWallAttachDriver &&
                        body.isKinematic &&
                        (probed || body.detectCollisions == solid))
                    {
                        if (!probed && item.colChecker != null &&
                            (item.colChecker.collisions != 0 || !item.colChecker.allowObstructedDropping))
                            ClearCollisionChecker(item);
                        return;
                    }
                    SetPuppet(item, true);
                    e.PuppetApplied = !_puppetAwaitingStart.Contains(item);
                    e.PuppetWallAttachDriver = keepWallAttachDriver;
                    e.PuppetProbed = probed;
                    e.PuppetSolid = solid;
                    return;
                }
            }
            catch { }
            e.PuppetApplied = false;
            SetPuppet(item, true);
        }

        private static ItemRigidbody SafeItemRigidbody(ShipItem item)
        {
            if (item == null) return null;
            if (item.itemRigidbodyC != null) return item.itemRigidbodyC;
            try { return item.GetItemRigidbody(); } catch { return null; }
        }

        private static bool ShouldSkipPromotionPhysics(ShipItem item, ItemRigidbody irb)
        {
            if (item == null) return true;
            return LeaderPromotionPhysicsPolicy.ShouldSkipPromotionPhysics(
                inPersonalInventory: InPersonalInventory(item),
                hasInventorySlot: irb != null && irb.GetCurrentInventorySlot() != null,
                locallyHeld: LocalHand(item),
                hasHeldPointer: item.held != null,
                hasCurrentBox: irb != null && irb.GetCurrentBox() != null,
                inStove: (irb != null && irb.inStove) || ItemComponents.InStove(item));
        }

        /// <summary>
        /// If the local player was carrying an item in hand while a Bubble Member (so its proxy
        /// was puppeted with ItemRigidbody disabled or colliders disabled under keepWallAttachDriver)
        /// and is promoted to Bubble Leader, re-enable ItemRigidbody, trigger colliders (including
        /// child subcolliders that vanilla ToggleCollider never re-enables), and collision detection
        /// without touching body.isKinematic. Non-puppet held items are left completely untouched.
        /// </summary>
        private static void ReleaseLocallyHeldPuppetToVanilla(ItemEntry e, ItemRigidbody preloadedIrb = null)
        {
            if (e?.Item == null) return;
            try
            {
                var item = e.Item;
                var irb = preloadedIrb != null ? preloadedIrb : SafeItemRigidbody(item);
                var body = irb != null ? irb.GetBody() : null;
                bool awaitingStart = _puppetAwaitingStart.Contains(item);
                if (!LeaderPromotionPhysicsPolicy.NeedsPuppetRelease(
                    irbEnabled: irb == null || irb.enabled,
                    puppetApplied: e.PuppetApplied,
                    awaitingStart: awaitingStart,
                    hasBody: body != null,
                    detectCollisions: body != null && body.detectCollisions))
                    return;

                _puppetAwaitingStart.Remove(item);
                e.PuppetApplied = false;
                e.PuppetSettled = false;
                e.PuppetSettledWorld = false;
                if (irb == null) return;
                if (!irb.enabled) irb.enabled = true;
                if (body != null)
                {
                    if (LeaderPromotionPhysicsPolicy.CanEnableCollidersOnRelease(
                        disableCol: irb.disableCol,
                        inStove: irb.inStove || ItemComponents.InStove(item),
                        hasCurrentBox: irb.GetCurrentBox() != null,
                        hasInventorySlot: irb.GetCurrentInventorySlot() != null,
                        inPersonalInventory: InPersonalInventory(item)))
                    {
                        irb.ToggleCollider(true);
                        irb.GetComponentsInChildren(true, PuppetColliders);
                        try
                        {
                            foreach (var col in PuppetColliders)
                            {
                                if (col == null) continue;
                                if (!col.isTrigger) col.isTrigger = true;
                                if (!col.enabled) col.enabled = true;
                            }
                        }
                        finally { PuppetColliders.Clear(); }
                    }
                    if (!body.detectCollisions) body.detectCollisions = true;
                }
            }
            catch { }
        }

        private static bool CanUnlockDynamicBody(ShipItem item, ItemRigidbody proxy)
        {
            if (item == null || proxy == null || !proxy.enabled) return false;
            if (proxy.debugForceKinematic || Debugger.debugForceKinematicBoat) return false;
            if (proxy.GetComponentInChildren<Collider>() == null) return false;
            ReadItemRigidbodyKinematicGuards(proxy, out bool outOfRange, out _);
            outOfRange = EffectiveOutOfRange(item, proxy, outOfRange);
            return LeaderPromotionPhysicsPolicy.CanMakeDynamicForHandoverVelocity(
                sold: item.sold,
                nailed: item.nailed,
                held: item.held != null || LocalHand(item),
                attached: proxy.attached,
                inStove: proxy.inStove || ItemComponents.InStove(item),
                hasCurrentBox: proxy.GetCurrentBox() != null,
                hasInventorySlot: proxy.GetCurrentInventorySlot() != null,
                inPersonalInventory: InPersonalInventory(item),
                holdsSleepingCargo: HoldsSleepingCargo(item),
                playing: GameState.playing,
                currentlyLoading: GameState.currentlyLoading,
                recovering: GameState.recovering,
                sleeping: GameState.sleeping || SleepPhysics.FreezeCargoActive,
                inBed: ScopedCargoFreeze.BedFreeze(item),
                inShipyard: ScopedCargoFreeze.ShipyardFreeze(item),
                kinematicItemsTimer: Debugger.kinematicItemsTimer,
                outOfRange: outOfRange);
        }

        /// <summary>
        /// Safely hands a formerly-puppeted item back to vanilla <c>ItemRigidbody.FixedUpdate()</c>
        /// without forcing <c>body.isKinematic = false</c> or disturbing items that were never puppeted.
        /// Vanilla's next FixedUpdate applies all kinematic/collider guards, and
        /// <see cref="RestoreCargoCollisionMode"/> restores ContinuousDynamic CCD when vanilla flips
        /// a formerly-puppeted MeshCollider body from kinematic to dynamic.
        /// </summary>
        private static void ReleasePuppetToVanilla(ShipItem item, ItemEntry entry = null, ItemRigidbody preloadedIrb = null)
        {
            try
            {
                if (item == null || Instance?.DeckAuthorityHeld(item) == true) return;
                if (entry == null && Instance != null) Instance._byItem.TryGetValue(item, out entry);
                var irb = preloadedIrb != null ? preloadedIrb : SafeItemRigidbody(item);
                var body = irb != null ? irb.GetBody() : null;
                bool awaitingStart = _puppetAwaitingStart.Contains(item);
                bool puppetApplied = entry != null && entry.PuppetApplied;
                if (!LeaderPromotionPhysicsPolicy.NeedsPuppetRelease(
                    irbEnabled: irb == null || irb.enabled,
                    puppetApplied: puppetApplied,
                    awaitingStart: awaitingStart,
                    hasBody: body != null,
                    detectCollisions: body != null && body.detectCollisions))
                    return;

                _puppetAwaitingStart.Remove(item);
                if (entry != null)
                {
                    entry.PuppetApplied = false;
                    entry.PuppetSettled = false;
                    entry.PuppetSettledWorld = false;
                }
                else
                {
                    InvalidatePuppetState(item);
                }

                if (irb == null) return;
                if (!irb.enabled) irb.enabled = true;

                bool probed = HeldProbe.Holds(item);
                if (!probed && body != null)
                {
                    bool canEnableColliders = LeaderPromotionPhysicsPolicy.CanEnableCollidersOnRelease(
                        disableCol: irb.disableCol,
                        inStove: irb.inStove || ItemComponents.InStove(item),
                        hasCurrentBox: irb.GetCurrentBox() != null,
                        hasInventorySlot: irb.GetCurrentInventorySlot() != null,
                        inPersonalInventory: InPersonalInventory(item));
                    if (canEnableColliders)
                    {
                        irb.ToggleCollider(true);
                        irb.GetComponentsInChildren(true, PuppetColliders);
                        try
                        {
                            foreach (var col in PuppetColliders)
                            {
                                if (col == null) continue;
                                if (!col.enabled) col.enabled = true;
                            }
                        }
                        finally { PuppetColliders.Clear(); }
                    }
                    if (!body.detectCollisions) body.detectCollisions = true;
                    // Vanilla ItemRigidbody.FixedUpdate keeps a sleeping MeshCollider kinematic when
                    // dynamicColTimer <= 0. Only bump the timer for items that were genuinely puppeted
                    // by us (puppetApplied == true) and are free, sold, non-attached deck items.
                    if (puppetApplied && canEnableColliders && item.sold && item.held == null && !item.nailed &&
                        !IsHanging(item) && !HooksHangMoreCompat.IsAttached(item) && !HangingHammocksCompat.IsHung(item) &&
                        !HoldsSleepingCargo(item) && body.GetComponent<MeshCollider>() != null)
                    {
                        EnsureDynamicColTimer(irb, SupportWakePolicy.WakeDynamicTimerMin);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Turn the game's own physics for an item on/off. As a puppet (true) its ItemRigidbody is
        /// disabled, its body is kinematic, and collision detection is off. This is used for remote
        /// network puppets and for items carried by a client: GoPointer still moves item.transform
        /// locally, but the item cannot push the client-side kinematic boat or local props.
        /// When <paramref name="puppet"/> is false and <paramref name="releaseToVanilla"/> is true,
        /// delegates to <see cref="ReleasePuppetToVanilla"/> so non-puppets are untouched and
        /// formerly-puppeted bodies stay kinematic for vanilla <c>ItemRigidbody.FixedUpdate()</c>.
        /// </summary>
        private static void SetPuppet(ShipItem item, bool puppet, bool releaseToVanilla = false)
        {
            if (!puppet && releaseToVanilla)
            {
                ReleasePuppetToVanilla(item);
                return;
            }
            try
            {
                if (!puppet && Instance?.DeckAuthorityHeld(item) == true) return;
                if (!puppet) InvalidatePuppetState(item);
                var irb = item != null ? item.GetItemRigidbody() : null;
                _puppetAwaitingStart.Remove(item);
                // ItemRigidbody.Start creates the body and the floater. Unity never runs Start on a
                // component that was disabled first, and without the body every vanilla
                // itemRigidbodyC.UpdateMass() throws: a pour then fills the bottle and loses the
                // remainder it should write back to the barrel. Leave the component enabled until
                // Start has run; PuppetStarted finishes the switch.
                if (puppet && irb != null && irb.GetBody() == null)
                {
                    if (!irb.enabled) irb.enabled = true;
                    // An inactive proxy (a log in a stove) gets its Start when it is activated.
                    _puppetAwaitingStart.Add(item);
                    InvalidatePuppetState(item);
                    return;
                }
                bool keepWallAttachDriver = puppet && item != null && item.wallAttachment && item.held != null;
                if (irb != null && keepWallAttachDriver && !irb.enabled) irb.enabled = true;
                else if (irb != null && !keepWallAttachDriver && irb.enabled == puppet) irb.enabled = !puppet;
                // The local hand's proxy is a trigger probe (HeldItemProbe): the pose stream calls this
                // for it several times a second, and must leave its colliders and checker alone.
                bool probed = puppet && irb != null && !irb.enabled && HeldProbe.Holds(item);
                // Free cargo on a client keeps a solid proxy: an obstacle for the hand (_solidCargo).
                bool solid = puppet && !probed && irb != null && !irb.enabled && SolidCargo(item);
                if (irb != null && !probed)
                {
                    bool on = !puppet || solid;
                    bool allowColliderChange = puppet || LeaderPromotionPhysicsPolicy.CanEnableCollidersOnRelease(
                        disableCol: irb.disableCol,
                        inStove: irb.inStove || ItemComponents.InStove(item),
                        hasCurrentBox: irb.GetCurrentBox() != null,
                        hasInventorySlot: irb.GetCurrentInventorySlot() != null,
                        inPersonalInventory: InPersonalInventory(item));
                    if (allowColliderChange)
                    {
                        irb.ToggleCollider(on);
                        // Components can change without a transform hierarchy notification.
                        irb.GetComponentsInChildren(true, PuppetColliders);
                        try
                        {
                            foreach (var col in PuppetColliders)
                            {
                                if (col == null) continue;
                                if (solid && col.isTrigger) col.isTrigger = false;
                                if (col.enabled != on) col.enabled = on;
                            }
                        }
                        finally { PuppetColliders.Clear(); }
                    }
                }
                var body = irb != null ? irb.GetBody() : null;
                if (body != null)
                {
                    if (!puppet && HoldsSleepingCargo(item)) FreezeCargoBody(body);
                    else if (!puppet && !CanUnlockDynamicBody(item, irb))
                    {
                        if (!body.isKinematic) SetKinematic(body, true);
                    }
                    else if (body.isKinematic != puppet)
                    {
                        SetKinematic(body, puppet);
                        if (puppet) { body.velocity = Vector3.zero; body.angularVelocity = Vector3.zero; }
                    }
                    // A kinematic puppet still shoves dynamic items; keep it purely visual so it can't
                    // push the client's other items out of sync with the host.
                    if (!probed && body.detectCollisions != (!puppet || solid)) body.detectCollisions = !puppet || solid;
                }
                if (puppet && !probed) ClearCollisionChecker(item);
            }
            catch { }
        }

        /// <summary>Client: the wall check of the item in the local hand (see <see cref="HeldItemProbe"/>).</summary>
        private static readonly HeldItemProbe HeldProbe = new HeldItemProbe();

        private static AccessTools.FieldRef<PickupableItemCollisionChecker, List<Collider>> _refColCheckerCollidedCols;
        private static bool _colCheckerRefTried;

        private static List<Collider> GetCollidedCols(PickupableItemCollisionChecker checker)
        {
            if (checker == null) return null;
            if (!_colCheckerRefTried)
            {
                _colCheckerRefTried = true;
                try { _refColCheckerCollidedCols = AccessTools.FieldRefAccess<PickupableItemCollisionChecker, List<Collider>>("collidedCols"); }
                catch { _refColCheckerCollidedCols = null; }
            }
            if (_refColCheckerCollidedCols != null)
                return _refColCheckerCollidedCols(checker);
            if (_fColCheckerCollidedCols == null)
                _fColCheckerCollidedCols = typeof(PickupableItemCollisionChecker).GetField("collidedCols", BindingFlags.NonPublic | BindingFlags.Instance);
            return _fColCheckerCollidedCols != null ? _fColCheckerCollidedCols.GetValue(checker) as List<Collider> : null;
        }

        /// <summary>Forget what the item's collision checker touched. A puppet's colliders are off and a
        /// disabled collider sends no OnTriggerExit, so the list would keep its walls for good.</summary>
        internal static void ClearCollisionChecker(ShipItem item)
        {
            if (item == null || item.colChecker == null) return;
            item.colChecker.collisions = 0;
            item.colChecker.allowObstructedDropping = true;
            var list = GetCollidedCols(item.colChecker);
            list?.Clear();
        }

        /// <summary>Drop what the checker of the item in the hand can no longer touch: a collider
        /// switched off (cargo another player picked up, a puppet) sends no OnTriggerExit, and the item
        /// could then never be put down again. The count follows the list, as the game keeps them.</summary>
        internal static void PruneCollisionChecker(ShipItem item)
        {
            if (item == null || item.colChecker == null) return;
            var list = GetCollidedCols(item.colChecker);
            if (list == null) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var col = list[i];
                if (col == null || !col.enabled || !col.gameObject.activeInHierarchy ||
                    (col.attachedRigidbody != null && !col.attachedRigidbody.detectCollisions))
                    list.RemoveAt(i);
            }
            item.colChecker.collisions = list.Count;
        }

        // A personal belt slot returns slotIndex 0..4 from GetCurrentInventorySlot(); cargo carriers return
        // port+100 (see CargoPortOf) and nothing returns -1. So [0,100) means "in the local player's belt".
        private static bool InPersonalInventory(ShipItem item)
        {
            return PersonalInventorySlotOf(item) >= 0;
        }

        private static void ReadInventoryAndCargo(ShipItem item, out int personalSlot, out int cargoPort)
        {
            personalSlot = -1;
            cargoPort = -1;
            if (item == null) return;
            try
            {
                int raw = item.GetCurrentInventorySlot();
                if (raw >= 100) cargoPort = raw - 100;
                else if (raw >= 0) personalSlot = raw;
            }
            catch { }
        }

        private static int PersonalInventorySlotOf(ShipItem item)
        {
            ReadInventoryAndCargo(item, out int personalSlot, out _);
            return personalSlot;
        }

        /// <summary>Что мы выключили/поменяли, пряча предмет в чужом инвентаре, — чтобы при
        /// разскрытии вернуть ровно это, а не «включить все рендереры и scale=1» (белые кубы
        /// у предметов со служебными выключенными мешами, например мангала).</summary>
        private sealed class HiddenVisualState
        {
            public readonly List<Renderer> Disabled = new List<Renderer>();
            public Vector3 RootScale = Vector3.one;
            public readonly List<Vector3> ChildScales = new List<Vector3>();
        }

        private static readonly Dictionary<ShipItem, HiddenVisualState> _hiddenVisuals =
            new Dictionary<ShipItem, HiddenVisualState>();

        private static void RestoreHiddenVisualsOnly(ShipItem item, bool restoreScale = true)
        {
            if (item == null || !_hiddenVisuals.TryGetValue(item, out var st)) return;
            foreach (var r in st.Disabled)
                if (r != null) r.enabled = true;
            if (restoreScale)
            {
                item.transform.localScale = st.RootScale;
                var tr = item.transform;
                for (int i = 0; i < tr.childCount && i < st.ChildScales.Count; i++)
                    tr.GetChild(i).localScale = st.ChildScales[i];
            }
            _hiddenVisuals.Remove(item);
            if (item is ShipItemLight light) LightSync.SetWorldEmissionVisible(light, visible: true);
        }

        private static void SetRemoteInventoryVisual(ShipItem item, bool hidden)
        {
            try
            {
                if (item == null) return;
                if (hidden)
                {
                    if (_hiddenVisuals.TryGetValue(item, out var existing))
                    {
                        foreach (var r in item.GetComponentsInChildren<Renderer>(true))
                            if (r != null && r.enabled)
                            {
                                r.enabled = false;
                                if (!existing.Disabled.Contains(r)) existing.Disabled.Add(r);
                            }
                    }
                    else
                    {
                        // Запоминаем, что именно выключили/каким был масштаб: у сложных предметов
                        // (мангал/печь) есть дочерние рендереры, которые ваниль ДЕРЖИТ выключенными,
                        // и дети с неединичным масштабом. Слепое "включить всё и scale=1" при
                        // разскрытии превращало такой предмет в белый куб.
                        var st = new HiddenVisualState();
                        foreach (var r in item.GetComponentsInChildren<Renderer>(true))
                            if (r != null && r.enabled)
                            {
                                r.enabled = false;
                                st.Disabled.Add(r);
                            }
                        st.RootScale = item.transform.localScale;
                        var tr = item.transform;
                        for (int i = 0; i < tr.childCount; i++)
                            st.ChildScales.Add(tr.GetChild(i).localScale);
                        _hiddenVisuals[item] = st;
                    }
                    if (item is ShipItemLight light) LightSync.SetWorldEmissionVisible(light, visible: false);
                }
                else
                {
                    // Восстанавливаем ровно то, что скрывали сами; без записи — не трогаем визуал
                    // (предмет и так виден, «включать всё» ему только вредит).
                    RestoreHiddenVisualsOnly(item);
                }
                var irb = item.GetItemRigidbody();
                if (irb != null)
                {
                    if (irb.GetBody() != null) irb.ToggleCollider(!hidden);
                    irb.disableCol = hidden;
                    InvalidatePuppetState(item);
                }
                SetRootCollider(item, !hidden);
                if (item is ShipItemBroom)
                {
                    var cleaner = item.GetComponentInChildren<Cleaner>(true);
                    if (cleaner != null) cleaner.enabled = !hidden;
                }
                Instance?.SyncInstrumentHiddenState(item, hidden);
            }
            catch { }
        }

        private static void RestoreLocalInventoryVisual(ShipItem item, bool inInventory)
        {
            try
            {
                if (item == null) return;
                var irb = item.GetItemRigidbody();
                if (!inInventory && irb != null && irb.GetCurrentInventorySlot() != null)
                    irb.ExitInventorySlot();

                // Как и в SetRemoteInventoryVisual: включаем только те рендереры, что выключали
                // сами, и возвращаем сохранённые масштабы — иначе служебные меши сложных
                // предметов (мангал) становятся видимыми белыми кубами.
                RestoreHiddenVisualsOnly(item, restoreScale: !inInventory);
                // Role changes can transfer a previously hidden belt item into our local
                // belt or hand. The emission flag must clear even if the visual cache was retired.
                if (item is ShipItemLight light) LightSync.SetWorldEmissionVisible(light, visible: true);
                SetRootCollider(item, !inInventory);
                if (item is ShipItemBroom)
                {
                    var cleaner = item.GetComponentInChildren<Cleaner>(true);
                    if (cleaner != null) cleaner.enabled = !inInventory;
                }
                if (irb != null)
                {
                    _puppetAwaitingStart.Remove(item);   // a belt slot needs vanilla ItemRigidbody
                    InvalidatePuppetState(item);
                    if (!irb.enabled) irb.enabled = true;
                    irb.disableCol = false;
                    if (irb.GetBody() != null) irb.ToggleCollider(!inInventory);
                    if (!inInventory)
                    {
                        item.transform.localScale = Vector3.one;
                        irb.transform.localScale = Vector3.one;
                    }
                }
                Instance?.SyncInstrumentHiddenState(item, hidden: false);
            }
            catch { }
        }

        private static void EnterRemoteInventoryHidden(ShipItem item, string reason)
        {
            if (ItemComponents.InStove(item)) return;
            LogItemTransition("before hidden " + reason, item);
            EnsureWorldParentState(item); // vanilla OnEnterInventory exits boats; mirror that on remote copies
            SetRemoteInventoryVisual(item, hidden: true);
            if (item is ShipItemBroom) PrepareForRemotePose(item, false);
            SetPuppet(item, true);
            LogItemTransition("after hidden " + reason, item);
        }

        private static void LeaveRemoteInventoryHidden(ShipItem item, string reason)
        {
            LogItemTransition("before unhidden " + reason, item);
            SetRemoteInventoryVisual(item, hidden: false);
            LogItemTransition("after unhidden " + reason, item);
        }

        private static void EnterRemoteHeldVisual(ShipItem item, string reason)
        {
            if (ItemComponents.InStove(item)) return;
            LogItemTransition("before held " + reason, item);
            SetRemoteInventoryVisual(item, hidden: false);
            SetRootCollider(item, false);
            if (item is ShipItemBroom) PrepareForRemotePose(item, true);
            SetPuppet(item, true);
            WindicatorsCompat.SyncVisual(item, remoteHeld: true, inInventory: false, attached: false);
            LogItemTransition("after held " + reason, item);
        }

        private static readonly List<Transform> CrateContentParts = new List<Transform>(8);

        /// <summary>True if the item really lies in a crate. Its crate id alone is not enough: the crate it names
        /// may no longer exist, and such an item must stay a normal one that can be picked up and dropped.</summary>
        private static bool InCrate(ShipItem item)
        {
            int id = CrateIdOf(item);
            if (id == 0) return false;
            var crate = Instance?.CrateInventoryFor(id);
            if (crate != null) return crate.containedItems?.Contains(item) == true;
            // A crate that has no shared id yet can only be filled through its open window.
            var window = CrateInventoryUI.instance;
            return window != null && window.currentCrate != null && window.currentCrate.containedItems?.Contains(item) == true;
        }

        /// <summary>An item inside a crate rests as the game leaves it (<c>CrateInventory.InsertItem</c>):
        /// kinematic, without colliders. The game drops the item right after it was put in, so the drop must not
        /// give it physics again: a solid kinematic body inside the crate pushes the crate away and flips it.
        /// Returns false if the item is not in a crate.</summary>
        private static bool EnterCrateContents(ShipItem item, string reason)
        {
            if (item == null || !InCrate(item)) return false;
            try
            {
                RestoreHiddenVisualsOnly(item);
                if (item is ShipItemBroom) PrepareForRemotePose(item, false);
                SetRootCollider(item, true);   // the crate window is clicked through it
                item.GetComponentsInChildren(true, CrateContentParts);
                foreach (var part in CrateContentParts) part.gameObject.layer = 26;
                CrateContentParts.Clear();
                item.transform.localScale = item.inventoryScale * Vector3.one * 0.33f;
                _puppetAwaitingStart.Remove(item);
                InvalidatePuppetState(item);
                var irb = item.GetItemRigidbody();
                if (irb == null) return true;
                if (!irb.enabled) irb.enabled = true;
                irb.attached = irb.disableCol = irb.inStove = true;
                irb.GetComponentsInChildren(true, PuppetColliders);
                try
                {
                    // The game never enables a sub-collider again, it only switches the trigger flag.
                    foreach (var col in PuppetColliders)
                    {
                        if (col == null) continue;
                        if (!col.isTrigger) col.isTrigger = true;
                        if (!col.enabled) col.enabled = true;
                    }
                }
                finally { PuppetColliders.Clear(); }
                irb.ToggleCollider(false);
                var body = irb.GetBody();
                if (body != null)
                {
                    if (!body.isKinematic)
                    {
                        body.velocity = Vector3.zero;
                        body.angularVelocity = Vector3.zero;
                        SetKinematic(body, true);
                    }
                    if (!body.detectCollisions) body.detectCollisions = true;   // the game never restores it
                }
                WindicatorsCompat.SyncVisual(item, remoteHeld: false, inInventory: true, attached: true);
                // An open window shows the items that have a visible button and hides the rest.
                var window = CrateInventoryUI.instance;
                if (window != null && window.showingUI && window.currentCrate != null &&
                    window.currentCrate.containedItems.Contains(item)) RefreshCrateWindow();
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] EnterCrateContents: " + ex.Message);
            }
            LogItemTransition("in crate " + reason, item);
            return true;
        }

        private static void EnterFreeDynamic(ShipItem item, CoordFrame frame, Vector3 vel, string reason,
            ushort acceptedDropBoat = BoatLocator.NoBoat)
        {
            if (ItemComponents.InStove(item)) return;   // a delayed drop of a log that was put into a stove meanwhile
            if (EnterCrateContents(item, reason)) return;
            LogItemTransition("before free " + reason, item);
            if (frame == CoordFrame.World)
                EnsureWorldParentState(item);
            SetRemoteInventoryVisual(item, hidden: false);
            RestoreInteractableLayer(item);
            if (item is ShipItemBroom) PrepareForRemotePose(item, false);
            SetRootCollider(item, true);
            ClearStaleHangFlags(item);
            SetPuppet(item, false);
            WindicatorsCompat.SyncVisual(item, remoteHeld: false, inInventory: false, attached: false);
            // Boat-frame wire velocity is in boat-local axes; the proxy body simulates in the boat's
            // static walk copy, so map the direction into that frame's axes.
            if (frame == CoordFrame.Boat) vel = BoatToProxyAxes(item, vel);
            MoveProxyToItem(item, kinematic: false, vel, acceptedDropBoat: frame == CoordFrame.Boat ? acceptedDropBoat : BoatLocator.NoBoat);
            if (Instance != null && Instance._byItem.TryGetValue(item, out var entry))
            {
                entry.WasActive = true;
                entry.ActiveQuietSeconds = 0f;
                entry.HostMoving = true;
                entry.HostMovingUntil = Mathf.Max(entry.HostMovingUntil, Time.time + 0.50f);
                Instance.InvalidateLooseCache();
            }
            LogItemTransition("after free " + reason, item);
        }

        /// <summary>Boat-local axes -> the axes the item's physics proxy simulates in (the boat's static
        /// walk copy; falls back to the boat itself if the item has no walk collider).</summary>
        private static Vector3 BoatToProxyAxes(ShipItem item, Vector3 v)
        {
            try
            {
                var walk = item != null ? item.currentWalkCol : null;
                var boat = item != null ? item.currentActualBoat : null;
                var frame = BoatLocator.NetworkFrame(boat);
                if (boat != null && frame != null && frame != boat)
                    v = boat.InverseTransformDirection(frame.TransformDirection(v));
                if (walk != null) return walk.TransformDirection(v);
                return boat != null ? boat.TransformDirection(v) : v;
            }
            catch { return v; }
        }

        /// <summary>Inverse of <see cref="BoatToProxyAxes"/>: the proxy body's velocity -> boat-local axes.</summary>
        private static Vector3 ProxyToBoatAxes(ShipItem item, Vector3 v)
        {
            try
            {
                var walk = item != null ? item.currentWalkCol : null;
                if (walk != null) return walk.InverseTransformDirection(v);
                var boat = item != null ? item.currentActualBoat : null;
                return boat != null ? boat.InverseTransformDirection(v) : v;
            }
            catch { return v; }
        }

        /// <summary>Proxy body velocity -> wire frame axes. Handles items physically embarked on a
        /// static walkCol (e.g. an unpurchased showroom boat) while travelling in World frame.</summary>
        private static Vector3 ProxyToWireAxes(ShipItem item, CoordFrame frame, Vector3 v)
        {
            if (frame == CoordFrame.Boat)
            {
                Vector3 local = ProxyToBoatAxes(item, v);
                var actual = item != null ? item.currentActualBoat : null;
                var primary = BoatLocator.NetworkFrame(actual);
                return actual != null && primary != null && primary != actual
                    ? primary.InverseTransformDirection(actual.TransformDirection(local)) : local;
            }
            try
            {
                var boat = item != null ? item.currentActualBoat : null;
                if (boat != null) return boat.TransformDirection(ProxyToBoatAxes(item, v));
            }
            catch { }
            return v;
        }

        /// <summary>World axes -> the wire frame's axes (no-op for the World frame).</summary>
        private static Vector3 WorldToFrameAxes(CoordFrame frame, ushort boatIndex, Vector3 v)
        {
            if (frame != CoordFrame.Boat) return v;
            var boat = BoatLocator.FindByIndex(boatIndex);
            return boat != null ? boat.InverseTransformDirection(v) : v;
        }

        /// <summary>True if the item's physics proxy is vanilla-attached to a wall/surface
        /// (<c>ItemRigidbody.attached</c> — the F-"положить" mechanic of wallAttachment items).</summary>
        private static bool IsProxyAttached(ShipItem item)
        {
            try
            {
                var irb = item != null ? item.GetItemRigidbody() : null;
                return irb != null && irb.attached;
            }
            catch { return false; }
        }

        private static void SetProxyAttached(ShipItem item, bool value)
        {
            try
            {
                var irb = item != null ? item.GetItemRigidbody() : null;
                if (irb != null) irb.attached = value;
            }
            catch { }
        }

        /// <summary>Snap the visual item to its physics proxy — what vanilla's next
        /// <c>ItemRigidbody.FixedUpdate</c> (MoveItemToWalkColRigidbody) would do. Needed on F-place:
        /// vanilla <c>ShipItem.OnDrop</c> teleports only the PROXY to the wall-attach pose, and our
        /// drop hook runs before the frame that would move the visual — so adopt that pose here
        /// before <see cref="MoveProxyToItem"/> overwrites the proxy from the stale hand pose.</summary>
        private static void MoveItemToProxy(ShipItem item)
        {
            try
            {
                var proxy = item != null ? item.GetItemRigidbody() : null;
                if (proxy == null) return;
                if (item.currentActualBoat != null && item.currentWalkCol != null)
                {
                    Vector3 walkLocalPos = item.currentWalkCol.InverseTransformPoint(proxy.transform.position);
                    Quaternion walkLocalRot = Quaternion.Inverse(item.currentWalkCol.rotation) * proxy.transform.rotation;
                    item.transform.position = item.currentActualBoat.TransformPoint(walkLocalPos);
                    item.transform.rotation = item.currentActualBoat.rotation * walkLocalRot;
                }
                else
                {
                    item.transform.position = proxy.transform.position;
                    item.transform.rotation = proxy.transform.rotation;
                }
            }
            catch { }
        }

        /// <summary>Host drop: take only the rotation of the proxy (the pose of the last physics step),
        /// keeping the release point. See <see cref="NotifyDrop"/>.</summary>
        private static void UprightFromProxy(ShipItem item)
        {
            try
            {
                var proxy = item != null ? item.GetItemRigidbody() : null;
                if (proxy == null || item.held != null) return;
                if (item.currentActualBoat != null && item.currentWalkCol != null)
                    item.transform.rotation = item.currentActualBoat.rotation *
                        (Quaternion.Inverse(item.currentWalkCol.rotation) * proxy.transform.rotation);
                else
                    item.transform.rotation = proxy.transform.rotation;
            }
            catch { }
        }

        /// <summary>Host: a client F-"placed" (attached) an item. Freeze the proxy at the item's wire
        /// pose with <c>ItemRigidbody.attached</c>, so vanilla keeps it kinematic and it neither falls
        /// nor slides; collisions stay on so other items can rest against it like in vanilla.</summary>
        private static void EnterAttachedStatic(ShipItem item, CoordFrame frame, string reason)
        {
            if (ItemComponents.InStove(item)) return;
            if (EnterCrateContents(item, reason)) return;
            LogItemTransition("before attach " + reason, item);
            if (item != null)
            {
                if (frame == CoordFrame.World)
                    EnsureWorldParentState(item);
                SetRemoteInventoryVisual(item, hidden: false);
                RestoreInteractableLayer(item);
                if (item is ShipItemBroom) PrepareForRemotePose(item, false);
                SetRootCollider(item, true);
                SetPuppet(item, false, releaseToVanilla: true);
                MoveProxyToItem(item, kinematic: true, Vector3.zero);
                SetProxyAttached(item, true);
                WindicatorsCompat.SyncVisual(item, remoteHeld: false, inInventory: false, attached: true);
                try
                {
                    var irb = item.GetItemRigidbody();
                    var body = irb != null ? irb.GetBody() : null;
                    if (body != null) body.detectCollisions = true;   // MoveProxyToItem(kinematic) turned it off
                }
                catch { }
            }
            LogItemTransition("after attach " + reason, item);
        }

        private static void SnapHangableToHook(ShipItem item, ShipItemLampHook hook)
        {
            try
            {
                if (item == null || hook == null) return;
                item.transform.position = NativeHangPosition(hook);
                var rot = item.transform.eulerAngles;
                rot.x = 0f;
                rot.z = 0f;
                item.transform.eulerAngles = rot;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] SnapHangableToHook: " + ex.Message);
            }
        }

        private bool ScheduleFreeDynamic(ShipItem item, CoordFrame frame, ushort expectedBoat, Vector3 pos, Quaternion rot,
            Vector3 vel, string reason, ulong preDropPlacementObservation, DeckDropScope? validatedScope = null)
        {
            if (ItemComponents.InStove(item)) return false;
            if (EnterCrateContents(item, reason)) return false;
            LogItemTransition("before pending-free " + reason, item);
            if (item != null)
            {
                CancelPendingDynamic(item);
                if (frame == CoordFrame.World)
                    EnsureWorldParentState(item);
                if (!_byItem.TryGetValue(item,out var identity) || !IsCurrentItemEntry(identity)) return false;
                ulong world = Runtime.CoopBehaviour.Instance?.Dedicated?.WorldEpoch ?? 0;
                DeckDropScope scope;
                bool haveRoute;
                if (validatedScope.HasValue)
                {
                    scope = validatedScope.Value;
                    haveRoute = TryCaptureDropRoute(item, frame, expectedBoat, out _, out var liveScope) && scope.Same(liveScope);
                }
                else
                {
                    haveRoute = TryCaptureDropRoute(item, frame, expectedBoat, out _, out scope);
                }
                if (!haveRoute && frame == CoordFrame.Boat)
                {
                    // Never create a pending boat drop with an already-lost scope.
                    return false;
                }
                bool haveWitness=haveRoute && DropProjectionReady(item,frame,expectedBoat);
                var gate=new PendingDeckReleaseGate(haveWitness);
                if(!haveRoute) gate.RetireRoute();
                if (!LocalHand(item))
                    item.held = null;
                if (item is ShipItemBroom) ClearRemoteBroomState(item);
                SetRemoteInventoryVisual(item, hidden: false);
                RestoreInteractableLayer(item);
                SetRootCollider(item, false);
                SetPuppet(item, true);
                MoveProxyToItem(item, kinematic: true, Vector3.zero);
                float nowUnscaled = Time.unscaledTime;
                _pendingDynamic.Add(new PendingDynamicRelease
                {
                    Item = item,
                    Frame = frame,
                    Vel = vel,
                    ReleaseAt = Time.time + 0.15f,
                    Reason = reason,
                    Entry = identity,
                    Scope = scope,
                    World = world,
                    AcceptedRevision = GetTrackedRevision(identity.InstanceId),
                    PreDropPlacementObservation = preDropPlacementObservation,
                    Boat = expectedBoat,
                    Pos = pos,
                    Rot = rot,
                    Gate = gate,
                    RetryAt = nowUnscaled + 0.15f,
                    CreatedAt = nowUnscaled,
                    NextWaitLogAt = nowUnscaled + PendingDeckDropDecision.ProlongedWaitLogDelaySeconds,
                });
                if (_byItem.TryGetValue(item, out var entry))
                {
                    entry.WasActive = true;
                    entry.ActiveQuietSeconds = 0f;
                    entry.HostMoving = true;
                    entry.HostMovingUntil = Mathf.Max(entry.HostMovingUntil, Time.time + 0.65f);
                    InvalidateLooseCache();
                }
                LogItemTransition("after pending-free " + reason, item);
                return true;
            }
            LogItemTransition("after pending-free " + reason, item);
            return false;
        }

        private static readonly List<Collider> RootColliders = new List<Collider>(4);

        private static bool IsTemplateMeshCollider(ShipItem item, Collider col)
        {
            if (!(col is MeshCollider mc) || mc.convex || mc.isTrigger || item == null) return false;
            return item.GetComponent<BoxCollider>() != null || item.GetComponent<CapsuleCollider>() != null;
        }

        // Prefabs such as oakum kegs and barrels carry both a Box/CapsuleCollider and a concave
        // MeshCollider on the root ShipItem. ShipItem.Awake() tries to mark every root collider as
        // a trigger, which Unity rejects for concave MeshColliders, leaving a solid collider on the
        // item's kinematic root Rigidbody for 3 FixedUpdates until ItemRigidbody.AddCollider() copies
        // its sharedMesh and destroys it. Disabling that template MeshCollider immediately prevents
        // fresh spawns on a boat (e.g. client belt withdrawals) from colliding with the boat's
        // dynamic hull while still letting AddCollider() read sharedMesh and destroy it normally.
        internal static void DisableTemplateMeshCollider(ShipItem item)
        {
            if (item == null) return;
            try
            {
                item.GetComponents(RootColliders);
                for (int i = 0; i < RootColliders.Count; i++)
                {
                    var col = RootColliders[i];
                    if (col != null && IsTemplateMeshCollider(item, col))
                        col.enabled = false;
                }
            }
            catch { }
            finally { RootColliders.Clear(); }
        }

        internal static void SetRootCollider(ShipItem item, bool enabled)
        {
            if (item == null) return;
            try
            {
                item.GetComponents(RootColliders);
                for (int i = 0; i < RootColliders.Count; i++)
                {
                    var col = RootColliders[i];
                    if (col == null) continue;
                    if (enabled && IsTemplateMeshCollider(item, col))
                    {
                        col.enabled = false;
                        continue;
                    }
                    col.enabled = enabled;
                }
            }
            catch { }
            finally { RootColliders.Clear(); }
        }

        private static bool HasEnabledRootCollider(ShipItem item)
        {
            if (item == null) return false;
            try
            {
                item.GetComponents(RootColliders);
                for (int i = 0; i < RootColliders.Count; i++)
                    if (RootColliders[i] != null && RootColliders[i].enabled) return true;
                return false;
            }
            catch { return false; }
            finally { RootColliders.Clear(); }
        }

        private static void RestoreInteractableLayer(ShipItem item)
        {
            try
            {
                // Мы меняем слой ТОЛЬКО у корня (layer 2 в руке, см. PrepareForRemotePose) —
                // и откатывать надо только его. Рекурсивный сброс всех детей в 0 выводил на
                // экран служебные меши, которые ваниль прячет нерендеримым слоем (мангал →
                // белый куб после взаимодействия клиента).
                if (item == null) return;
                if (item.gameObject.layer == 2) item.gameObject.layer = 0;
            }
            catch { }
        }

        /// <summary>Release a single item that a disconnected remote player was holding or hiding.</summary>
        private static void ReleaseRemoteActorItem(ShipItem item)
        {
            try
            {
                if (item == null) return;
                // A log burning in a stove stays the stove's child without a collider or physics.
                if (ItemComponents.InStove(item)) return;
                if (LocalHand(item)) return;
                item.held = null;
                if (item is ShipItemOar oar) Instance?.RecordRemoteOarAmount(oar, -1f);
                if (EnterCrateContents(item, "actor left")) return;
                SetRemoteInventoryVisual(item, hidden: false);
                RestoreInteractableLayer(item);
                if (item is ShipItemBroom) PrepareForRemotePose(item, false);
                SetRootCollider(item, true);
                ClearStaleHangFlags(item);
                // Lift dynamicColTimer so a MeshCollider item dropped from a disconnected player's
                // hand does not stay frozen mid-air under vanilla's sleeping-mesh idle guard.
                EnsureDynamicColTimer(SafeItemRigidbody(item), SupportWakePolicy.WakeDynamicTimerMin);
                SetPuppet(item, false, releaseToVanilla: true);
                WindicatorsCompat.SyncVisual(item, remoteHeld: false, inInventory: false, attached: false);
                MoveProxyToItem(item, kinematic: true, Vector3.zero, preserveCollisionMode: true);
                if (Instance != null && Instance._byItem.TryGetValue(item, out var entry))
                {
                    entry.NativeContainerReplica = false;
                    entry.ActiveQuietSeconds = 0f;
                    entry.HostMoving = true;
                    entry.HostMovingUntil = Mathf.Max(entry.HostMovingUntil, Time.time + 0.50f);
                    Instance.InvalidateLooseCache();
                }
            }
            catch { }
        }

        /// <summary>Session teardown (<see cref="Clear"/>): restore remote-held puppets, client puppets,
        /// and remote-hidden visuals without corrupting locally held, belt, crate, cargo, stove,
        /// wall-attached, or hanging items.</summary>
        private static void RestoreTeardownItem(ItemEntry entry)
        {
            try
            {
                var item = entry?.Item;
                if (item == null) return;
                if (ItemComponents.InStove(item)) return;

                bool wasContainerReplica = entry.NativeContainerReplica;
                entry.NativeContainerReplica = false;
                bool localHeld = LocalHand(item);
                bool inBelt = InPersonalInventory(item);
                bool inCrate = CrateIdOf(item) != 0;
                bool inCargo = CargoPortOf(item) >= 0;
                bool hanging = IsHanging(item);
                var irb = item.GetItemRigidbody();
                bool inContainerOrSlot = inBelt || inCrate || inCargo ||
                    (irb != null && (irb.GetCurrentBox() != null || irb.GetCurrentInventorySlot() != null));
                bool inStove = irb != null && irb.inStove;
                bool wallAttached = irb != null && irb.attached;
                bool protectedState = localHeld || inContainerOrSlot || hanging || inStove || wallAttached;

                if (protectedState)
                {
                    if (!localHeld)
                    {
                        if (item.held != null) item.held = null;
                        RestoreInteractableLayer(item);
                    }
                    if (inCrate || inCargo || (wasContainerReplica && !inBelt))
                        SetRootCollider(item, true);
                    RestoreHiddenVisualsOnly(item, restoreScale: !inBelt);
                    Instance?.SyncInstrumentHiddenState(item, hidden: false);
                    _puppetAwaitingStart.Remove(item);
                    if (irb != null)
                    {
                        if (!irb.enabled) irb.enabled = true;
                        var body = irb.GetBody();
                        if (body != null)
                        {
                            if (!body.detectCollisions) body.detectCollisions = true;
                            if (!body.isKinematic && UsesSpeculativeMesh(body))
                                body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
                        }
                        if (localHeld || (wallAttached && !inContainerOrSlot && !inStove && !hanging && !irb.disableCol))
                        {
                            irb.ToggleCollider(true);
                            irb.GetComponentsInChildren(true, PuppetColliders);
                            try
                            {
                                foreach (var col in PuppetColliders)
                                {
                                    if (col == null) continue;
                                    if (col.isTrigger) col.isTrigger = false;
                                    if (!col.enabled) col.enabled = true;
                                }
                            }
                            finally { PuppetColliders.Clear(); }
                        }
                    }
                    return;
                }

                bool wasHidden = _hiddenVisuals.ContainsKey(item);
                bool wasParked = entry.ParkedRemoteHand;
                entry.ParkedRemoteHand = false;
                bool wasPuppetOrRemote = wasHidden || wasParked || wasContainerReplica || entry.HolderNetId != 0 ||
                    (irb != null && !irb.enabled) || item.gameObject.layer == 2 || item.held != null;
                if (!wasPuppetOrRemote) return;

                item.held = null;
                if (item is ShipItemOar oar) Instance?.RecordRemoteOarAmount(oar, -1f);
                SetRemoteInventoryVisual(item, hidden: false);
                RestoreInteractableLayer(item);
                if (item is ShipItemBroom) PrepareForRemotePose(item, false);
                SetRootCollider(item, true);
                ClearStaleHangFlags(item);
                if (entry.HolderNetId != 0 || wasParked)
                    EnsureDynamicColTimer(irb, SupportWakePolicy.WakeDynamicTimerMin);
                SetPuppet(item, false, releaseToVanilla: true);
                WindicatorsCompat.SyncVisual(item, remoteHeld: false, inInventory: false, attached: false);
                MoveProxyToItem(item, kinematic: true, Vector3.zero, preserveCollisionMode: true);
            }
            catch { }
        }

        private static void LogItemTransition(string label, ShipItem item)
        {
            try
            {
                if (item == null)
                {
                    Plugin.Logger.LogInfo("[ItemSync] " + label + ": item=null");
                    return;
                }

                var irb = item.GetItemRigidbody();
                var body = irb != null ? irb.GetBody() : null;
                string inv = "-";
                try { inv = irb != null && irb.GetCurrentInventorySlot() != null ? irb.GetCurrentInventorySlot().name : "-"; } catch { }
                string onBoat = "?";
                try
                {
                    if (irb != null)
                    {
                        if (_fItemRigidbodyOnBoat == null)
                            _fItemRigidbodyOnBoat = typeof(ItemRigidbody).GetField("onBoat", BindingFlags.NonPublic | BindingFlags.Instance);
                        onBoat = _fItemRigidbodyOnBoat != null ? ((bool)_fItemRigidbodyOnBoat.GetValue(irb)).ToString() : "?";
                    }
                }
                catch { }

                Plugin.Logger.LogInfo("[ItemSync] " + label +
                    " '" + item.name + "'" +
                    " pos=" + item.transform.position.ToString("F2") +
                    " parent=" + (item.transform.parent != null ? item.transform.parent.name : "-") +
                    " boat=" + (item.currentActualBoat != null ? item.currentActualBoat.name : "-") +
                    " walk=" + (item.currentWalkCol != null ? item.currentWalkCol.name : "-") +
                    " slot=" + inv +
                    " irbEnabled=" + (irb != null ? irb.enabled.ToString() : "-") +
                    " rbKin=" + (body != null ? body.isKinematic.ToString() : "-") +
                    " rbDetect=" + (body != null ? body.detectCollisions.ToString() : "-") +
                    " onBoat=" + onBoat +
                    " scale=" + item.transform.localScale.ToString("F2"));
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] LogItemTransition: " + ex.Message);
            }
        }

        private static void PrepareLocalWithdrawPickup(ShipItem item)
        {
            try
            {
                if (item == null || item.held == null) return;
                RestoreLocalInventoryVisual(item, inInventory: false);

                Transform pointer = item.held.transform;
                if (pointer != null)
                {
                    Vector3 pos = pointer.position + pointer.forward * Mathf.Max(0.7f, item.holdDistance) + pointer.up * item.holdHeight;
                    Quaternion rot = pointer.rotation * Quaternion.Euler(item.heldRotationOffset, 0f, 0f);
                    item.transform.position = pos;
                    item.transform.rotation = rot;
                    item.transform.localScale = Vector3.one;
                }

                if (LocalPlayerBoat(resolveNow: true) == null && !IsItemInCurrentBoatEmbark(item))
                    EnsureWorldParentState(item);
                MoveProxyToItem(item, kinematic: true, Vector3.zero);
                var irb = item.GetItemRigidbody();
                if (irb != null) irb.transform.localScale = Vector3.one;
                ResetPointerBigItemCapture(item);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] PrepareLocalWithdrawPickup: " + ex.Message);
            }
        }

        private static FieldInfo _fPointerBigItemLocalPos;
        private static FieldInfo _fPointerDecolLocalPos;
        private static FieldInfo _fPointerBigItemLocalRot;

        /// <summary>
        /// Big-предметы ваниль держит НЕ у руки, а на смещении, захваченном в момент PickUpItem
        /// (GoPointer.bigItemLocalPos = pointer.InverseTransformPoint(item.pos) — «неси там, где взял»).
        /// При выгрузке из карго-телеги WithdrawItem сперва телепортирует предмет на +10 м от телеги, а
        /// «парковка» предмета вообще в точке вставки — захват происходит далеко впереди, и крейт так и
        /// едет в 10+ м перед игроком (наш телепорт к руке ваниль перетирает следующим же LateUpdate).
        /// Пере-захватываем смещение на нормальную дистанцию удержания.
        /// </summary>
        private static void ResetPointerBigItemCapture(ShipItem item)
        {
            try
            {
                if (item == null || item.held == null || !item.big) return;
                Transform p = item.held.transform;
                if (p == null) return;
                float dist = Mathf.Max(1.6f, item.holdDistance);   // ближе 0.6 ваниль сама сбрасывает decol («Close decol limit»)
                Vector3 holdPos = p.position + p.forward * dist + p.up * item.holdHeight;
                Quaternion holdRot = p.rotation * Quaternion.Euler(item.heldRotationOffset, 0f, 0f);
                item.transform.position = holdPos;
                item.transform.rotation = holdRot;
                item.transform.localScale = Vector3.one;
                var irb = item.GetItemRigidbody();
                if (irb != null) irb.transform.localScale = Vector3.one;
                if (_fPointerBigItemLocalPos == null)
                {
                    _fPointerBigItemLocalPos = typeof(GoPointer).GetField("bigItemLocalPos", BindingFlags.NonPublic | BindingFlags.Instance);
                    _fPointerDecolLocalPos = typeof(GoPointer).GetField("decolLocalPos", BindingFlags.NonPublic | BindingFlags.Instance);
                    _fPointerBigItemLocalRot = typeof(GoPointer).GetField("bigItemLocalRot", BindingFlags.NonPublic | BindingFlags.Instance);
                }
                Vector3 localPos = p.InverseTransformPoint(holdPos);
                if (_fPointerBigItemLocalPos != null) _fPointerBigItemLocalPos.SetValue(item.held, localPos);
                if (_fPointerDecolLocalPos != null) _fPointerDecolLocalPos.SetValue(item.held, localPos);
                if (_fPointerBigItemLocalRot != null) _fPointerBigItemLocalRot.SetValue(item.held, Quaternion.Inverse(p.rotation) * holdRot);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] ResetPointerBigItemCapture: " + ex.Message);
            }
        }

        private static void PrepareLocalPickupPose(GoPointer pointer, ShipItem item)
        {
            try
            {
                if (pointer == null || item == null) return;
                RestoreLocalInventoryVisual(item, inInventory: false);

                Transform p = pointer.transform;
                if (p != null && item.big)
                {
                    Vector3 pos;
                    Quaternion rot;
                    if (_fPointerBigItemLocalPos == null)
                    {
                        _fPointerBigItemLocalPos = typeof(GoPointer).GetField("bigItemLocalPos", BindingFlags.NonPublic | BindingFlags.Instance);
                        _fPointerDecolLocalPos = typeof(GoPointer).GetField("decolLocalPos", BindingFlags.NonPublic | BindingFlags.Instance);
                        _fPointerBigItemLocalRot = typeof(GoPointer).GetField("bigItemLocalRot", BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                    if (_fPointerBigItemLocalPos?.GetValue(pointer) is Vector3 localPos &&
                        localPos.sqrMagnitude > 0.01f && localPos.sqrMagnitude < 36f)
                    {
                        pos = p.TransformPoint(localPos);
                        rot = _fPointerBigItemLocalRot?.GetValue(pointer) is Quaternion localRot
                            ? p.rotation * localRot
                            : item.transform.rotation;
                    }
                    else
                    {
                        pos = p.position + p.forward * Mathf.Max(0.7f, item.holdDistance) + p.up * item.holdHeight;
                        rot = p.rotation * Quaternion.Euler(item.heldRotationOffset, 0f, 0f);
                    }
                    item.transform.position = pos;
                    item.transform.rotation = rot;
                }

                if (LocalPlayerBoat(resolveNow: true) == null && !IsItemInCurrentBoatEmbark(item))
                    EnsureWorldParentState(item);
                MoveProxyToItem(item, kinematic: true, Vector3.zero);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[ItemSync] PrepareLocalPickupPose: " + ex.Message);
            }
        }

        private void ConfigureNetFrame(ItemEntry e, CoordFrame frame, ushort boatIndex)
        {
            if (frame == CoordFrame.Boat)
            {
                // When the index will not resolve, HOLD the item instead of passing the value through.
                // p is boat-local; returning it unchanged reinterprets it as a world coordinate and
                // teleports the item to the floating origin (right at the local player). Standing still
                // for the frames the index is unavailable is the harmless failure.
                e.NetBoatIndex = boatIndex;
                e.NetBoat = null;
                e.NetBoatEpoch = -1;
                e.Net.ToWorldPos = e.BoatPosConverter;
                e.Net.ToWorldRot = e.BoatRotConverter;
            }
            else
            {
                e.NetBoatIndex = BoatLocator.NoBoat;
                e.NetBoat = null;
                e.NetBoatEpoch = -1;
                e.Net.ToWorldPos = CoordSpace.RealToLocal;
                e.Net.ToWorldRot = NetTransform.IdentityRot;
            }
        }

        private static void PrepareForRemotePose(ShipItem item, bool held)
        {
            if (item == null) return;
            if (held)
            {
                item.held = null;
                if (item.gameObject.layer != 2) item.gameObject.layer = 2;   // IgnoreRaycast while in a hand
            }
            else
            {
                if (item.held != null && !LocalHand(item)) item.held = null;
                if (item is ShipItemBroom) Instance?.ClearRemoteBroomState(item);
                if (item.gameObject.layer == 2)
                {
                    RestoreInteractableLayer(item);   // restore so the pointer can hit it again after inventory/held states
                }
            }
        }

        private const float MaxDropSpeed = 15f;        // clamp so a bad/teleport-derived velocity can't launch an item off the ship
        private const float SettleDepenetration = 1f;  // cap overlap-resolution speed so dropping into a pile can't fling the item away

        private static AccessTools.FieldRef<UISoundPlayer, AudioSource[]> _uiSources;
        private static AccessTools.FieldRef<UISoundPlayer, AudioClip[]> _uiClips;

        /// <summary>
        /// Runs a game method that plays one interface sound the local player must not hear (it is
        /// another player's action replayed here). UISoundPlayer.PlayUISound is too small to patch
        /// safely (Mono may inline it), so the interface sources are muted for the call and the one
        /// that started the clip is stopped before they are unmuted. Never throws on the sound side.
        /// </summary>
        private static void WithoutUiSound(UISounds sound, Action action)
        {
            AudioSource[] sources = null;
            bool[] muted = null;
            AudioClip clip = null;
            try
            {
                var player = UISoundPlayer.instance;
                if (player != null)
                {
                    if (_uiSources == null) _uiSources = AccessTools.FieldRefAccess<UISoundPlayer, AudioSource[]>("audioSources");
                    if (_uiClips == null) _uiClips = AccessTools.FieldRefAccess<UISoundPlayer, AudioClip[]>("uiSounds");
                    sources = _uiSources(player);
                    AudioClip[] clips = _uiClips(player);
                    clip = clips != null && (int)sound < clips.Length ? clips[(int)sound] : null;
                    if (sources != null && clip != null)
                    {
                        muted = new bool[sources.Length];
                        for (int i = 0; i < sources.Length; i++)
                            if (sources[i] != null) { muted[i] = sources[i].mute; sources[i].mute = true; }
                    }
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] UI sound mute: " + e.Message); muted = null; }

            try { action(); }
            finally
            {
                if (muted != null)
                {
                    try
                    {
                        for (int i = 0; i < sources.Length; i++)
                        {
                            var s = sources[i];
                            if (s == null) continue;
                            if (s.isPlaying && s.clip == clip && s.time < 0.1f) s.Stop();
                            s.mute = muted[i];
                        }
                    }
                    catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] UI sound unmute: " + e.Message); }
                }
            }
        }

        /// <summary>
        /// PhysX supports only speculative continuous detection on a kinematic body, and Unity logs
        /// a warning for every switch made with another mode. The game gives an item with a mesh
        /// collider ContinuousDynamic (ItemRigidbody.Start), so each puppet switch logged one; the
        /// mode goes back when the item returns to physics, or a fast throw could pass through a wall.
        /// </summary>
        private static void SetKinematic(Rigidbody body, bool kinematic)
        {
            if (kinematic)
            {
                if (body.collisionDetectionMode == CollisionDetectionMode.Continuous ||
                    body.collisionDetectionMode == CollisionDetectionMode.ContinuousDynamic)
                    body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
                body.isKinematic = true;
                return;
            }
            body.isKinematic = false;
            RestoreCargoCollisionMode(body);
        }

        private static bool UsesSpeculativeMesh(Rigidbody body)
            => body.collisionDetectionMode == CollisionDetectionMode.ContinuousSpeculative &&
               body.GetComponent<MeshCollider>() != null;

        private sealed class CargoCollisionMode
        {
            internal CollisionDetectionMode Value;
            internal bool DeferredMeshRelease;
        }

        private static readonly ConditionalWeakTable<Rigidbody, CargoCollisionMode> SleepingCargoModes =
            new ConditionalWeakTable<Rigidbody, CargoCollisionMode>();

        private static bool HoldsSleepingCargo(ShipItem item)
            => ScopedCargoFreeze.CargoSleeping(item) &&
               SleepSync.Instance?.Connected == true &&
               item != null && item.held == null && item.currentActualBoat != null && IsCargo(item);

        internal static void FreezeSleepingCargo(ItemRigidbody proxy, Rigidbody body)
        {
            if (!body.isKinematic && HoldsSleepingCargo(proxy.GetShipItem())) FreezeCargoBody(body);
        }

        private static void FreezeCargoBody(Rigidbody body, bool deferRelease = false)
        {
            // A puppet is already kinematic. A deferred release still owes it the same
            // dynamic mesh collision mode that SetKinematic(false) would restore, and any
            // deferred body (including Discrete/BoxCollider cargo) needs wake-up after sleep.
            bool speculativeMesh = UsesSpeculativeMesh(body);
            var mode = speculativeMesh
                ? CollisionDetectionMode.ContinuousDynamic
                : body.collisionDetectionMode;
            if (mode == CollisionDetectionMode.Continuous || mode == CollisionDetectionMode.ContinuousDynamic || deferRelease)
            {
                if (!SleepingCargoModes.TryGetValue(body, out var pending))
                {
                    pending = new CargoCollisionMode { Value = mode };
                    SleepingCargoModes.Add(body, pending);
                }
                pending.DeferredMeshRelease |= deferRelease;
            }
            if (body.isKinematic) return;
            body.velocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
            SetKinematic(body, true);
        }

        internal static bool HasDeferredMeshRelease(Rigidbody body)
            => SleepingCargoModes.TryGetValue(body, out var pending) && pending.DeferredMeshRelease;

        // Vanilla decides when an item can move again. Restore CCD only after it is dynamic.
        // Handles both sleeping cargo (saved in SleepingCargoModes) and formerly-puppeted
        // MeshCollider bodies downgraded to ContinuousSpeculative by SetKinematic(true).
        internal static bool RestoreCargoCollisionMode(Rigidbody body)
        {
            if (body == null || body.isKinematic) return false;
            if (SleepingCargoModes.TryGetValue(body, out var original))
            {
                SleepingCargoModes.Remove(body);
                if (body.collisionDetectionMode == CollisionDetectionMode.ContinuousSpeculative)
                    body.collisionDetectionMode = original.Value;
                return true;
            }
            if (UsesSpeculativeMesh(body))
            {
                body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
                return true;
            }
            return false;
        }

        private static AccessTools.FieldRef<ItemRigidbody, float> _refDynamicColTimer;
        private static FieldInfo _fDynamicColTimer;
        private static bool _dynamicColTimerRefTried;

        private static AccessTools.FieldRef<ItemRigidbody, bool> _refOutOfRange;
        private static FieldInfo _fOutOfRange;
        private static AccessTools.FieldRef<ItemRigidbody, float> _refFixedFramesSinceSpawn;
        private static FieldInfo _fFixedFramesSinceSpawn;
        private static bool _irbKinematicGuardRefsTried;

        private static readonly Collider[] _wakeOverlapHits = new Collider[96];
        private static readonly HashSet<ShipItem> _wakeVisited = new HashSet<ShipItem>();
        private int _recentSupportWakeObjectId;
        private int _recentSupportWakeFrame = -1;

        private static void EnsureDynamicColTimer(ItemRigidbody irb, float minSeconds)
        {
            if (irb == null) return;
            try
            {
                if (!_dynamicColTimerRefTried)
                {
                    _dynamicColTimerRefTried = true;
                    try { _refDynamicColTimer = AccessTools.FieldRefAccess<ItemRigidbody, float>("dynamicColTimer"); }
                    catch { _refDynamicColTimer = null; }
                    if (_refDynamicColTimer == null)
                    {
                        try { _fDynamicColTimer = typeof(ItemRigidbody).GetField("dynamicColTimer", BindingFlags.NonPublic | BindingFlags.Instance); }
                        catch { _fDynamicColTimer = null; }
                    }
                }
                if (_refDynamicColTimer != null)
                {
                    ref float timer = ref _refDynamicColTimer(irb);
                    if (timer < minSeconds) timer = minSeconds;
                }
                else if (_fDynamicColTimer != null)
                {
                    float current = (float)_fDynamicColTimer.GetValue(irb);
                    if (current < minSeconds) _fDynamicColTimer.SetValue(irb, minSeconds);
                }
            }
            catch { }
        }

        private static void ReadItemRigidbodyKinematicGuards(ItemRigidbody irb, out bool outOfRange, out float fixedFramesSinceSpawn)
        {
            outOfRange = false;
            fixedFramesSinceSpawn = SupportWakePolicy.MinFixedFramesSinceSpawn;
            if (irb == null) return;
            try
            {
                if (!_irbKinematicGuardRefsTried)
                {
                    _irbKinematicGuardRefsTried = true;
                    try { _refOutOfRange = AccessTools.FieldRefAccess<ItemRigidbody, bool>("outOfRange"); }
                    catch { _refOutOfRange = null; }
                    if (_refOutOfRange == null)
                    {
                        try { _fOutOfRange = typeof(ItemRigidbody).GetField("outOfRange", BindingFlags.NonPublic | BindingFlags.Instance); }
                        catch { _fOutOfRange = null; }
                    }
                    try { _refFixedFramesSinceSpawn = AccessTools.FieldRefAccess<ItemRigidbody, float>("fixedFramesSinceSpawn"); }
                    catch { _refFixedFramesSinceSpawn = null; }
                    if (_refFixedFramesSinceSpawn == null)
                    {
                        try { _fFixedFramesSinceSpawn = typeof(ItemRigidbody).GetField("fixedFramesSinceSpawn", BindingFlags.NonPublic | BindingFlags.Instance); }
                        catch { _fFixedFramesSinceSpawn = null; }
                    }
                }
                if (_refOutOfRange != null) outOfRange = _refOutOfRange(irb);
                else if (_fOutOfRange != null) outOfRange = (bool)_fOutOfRange.GetValue(irb);

                if (_refFixedFramesSinceSpawn != null) fixedFramesSinceSpawn = _refFixedFramesSinceSpawn(irb);
                else if (_fFixedFramesSinceSpawn != null) fixedFramesSinceSpawn = (float)_fFixedFramesSinceSpawn.GetValue(irb);
            }
            catch { }
        }

        internal void WakeSupportedItems(ShipItem support, bool includeSelf = false)
        {
            if (support == null || !SessionGateway.IsBubbleLeader()) return;
            try
            {
                int supportObjId = support.GetInstanceID();
                int frame = Time.frameCount;
                if (!includeSelf && _recentSupportWakeObjectId == supportObjId && _recentSupportWakeFrame == frame)
                    return;

                var supportIrb = support.itemRigidbodyC;
                if (supportIrb == null) return;

                _recentSupportWakeObjectId = supportObjId;
                _recentSupportWakeFrame = frame;

                Bounds bounds = default;
                bool hasBounds = false;
                supportIrb.GetComponentsInChildren(true, PuppetColliders);
                try
                {
                    for (int i = 0; i < PuppetColliders.Count; i++)
                    {
                        var col = PuppetColliders[i];
                        if (col == null || !col.enabled || col.isTrigger) continue;
                        var b = col.bounds;
                        if (b.size.sqrMagnitude <= 1e-6f) continue;
                        if (!hasBounds) { bounds = b; hasBounds = true; }
                        else bounds.Encapsulate(b);
                    }
                    if (!hasBounds)
                    {
                        for (int i = 0; i < PuppetColliders.Count; i++)
                        {
                            var col = PuppetColliders[i];
                            if (col == null) continue;
                            var b = col.bounds;
                            if (b.size.sqrMagnitude <= 1e-6f) continue;
                            if (!hasBounds) { bounds = b; hasBounds = true; }
                            else bounds.Encapsulate(b);
                        }
                    }
                }
                finally { PuppetColliders.Clear(); }

                if (!hasBounds)
                {
                    float fallback = SupportWakePolicy.FallbackBoxSize;
                    bounds = new Bounds(supportIrb.transform.position, new Vector3(fallback, fallback, fallback));
                }

                SupportWakePolicy.ComputeQueryBox(
                    bounds.min.x, bounds.min.y, bounds.min.z,
                    bounds.max.x, bounds.max.y, bounds.max.z,
                    out float cx, out float cy, out float cz,
                    out float hx, out float hy, out float hz);
                var center = new Vector3(cx, cy, cz);
                var halfExtents = new Vector3(hx, hy, hz);

                Collider[] hits = _wakeOverlapHits;
                int count = Physics.OverlapBoxNonAlloc(center, halfExtents, _wakeOverlapHits,
                    Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
                bool usedScratch = true;
                if (count >= _wakeOverlapHits.Length)
                {
                    var overflow = Physics.OverlapBox(center, halfExtents, Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
                    if (overflow != null)
                    {
                        hits = overflow;
                        count = overflow.Length;
                        usedScratch = false;
                    }
                }
                try
                {
                    if (includeSelf && _wakeVisited.Add(support))
                        WakeSupportedCandidate(support, support.currentActualBoat, isSelf: true);

                    int hitCount = Math.Min(count, hits.Length);
                    for (int i = 0; i < hitCount; i++)
                    {
                        var col = hits[i];
                        if (col == null) continue;
                        var upperIrb = col.GetComponentInParent<ItemRigidbody>();
                        if (upperIrb == null) continue;
                        var upper = upperIrb.GetShipItem();
                        if (upper == null || (!includeSelf && upper == support) || !_wakeVisited.Add(upper))
                            continue;
                        WakeSupportedCandidate(upper, support.currentActualBoat, isSelf: upper == support);
                    }
                }
                finally
                {
                    _wakeVisited.Clear();
                    Array.Clear(_wakeOverlapHits, 0, usedScratch ? Math.Min(count, _wakeOverlapHits.Length) : _wakeOverlapHits.Length);
                }
            }
            catch { }
        }

        private void WakeSupportedCandidate(ShipItem upper, Transform supportBoat, bool isSelf)
        {
            if (upper == null || _destroyingItems.Contains(upper)) return;
            var irb = upper.itemRigidbodyC;
            if (irb == null) return;
            var body = irb.GetBody();
            if (body == null) return;

            bool hasEntry = _byItem.TryGetValue(upper, out var entry);
            if (!SupportWakePolicy.ShouldWakeCandidate(
                sold: upper.sold,
                nailed: upper.nailed,
                locallyHeld: upper.held != null,
                activeInHierarchy: upper.gameObject.activeInHierarchy,
                sameBoatOrSelf: isSelf || upper.currentActualBoat == supportBoat,
                irbEnabled: irb.enabled,
                irbAttached: irb.attached,
                irbInStove: irb.inStove,
                inBox: irb.GetCurrentBox() != null,
                inInventorySlot: irb.GetCurrentInventorySlot() != null,
                hanging: IsHanging(upper) || HooksHangMoreCompat.IsAttached(upper) || HangingHammocksCompat.IsHung(upper),
                componentInStove: ItemComponents.InStove(upper),
                hasTrackedEntry: hasEntry,
                deckAuthorityHeld: hasEntry && DeckAuthorityHeld(entry),
                holderNetId: hasEntry ? entry.HolderNetId : 0u,
                trackedInventorySlot: hasEntry ? entry.InventorySlot : -1,
                trackedInStove: hasEntry && InStove(entry),
                crateId: hasEntry ? CrateIdOf(entry) : 0,
                cargoPort: hasEntry ? CargoPortOf(upper) : -1))
                return;

            bool gameSleeping = ScopedCargoFreeze.CargoSleeping(upper);
            if (SupportWakePolicy.ShouldDeferWakeForSleep(gameSleeping, HoldsSleepingCargo(upper)))
            {
                FreezeCargoBody(body, deferRelease: true);
                return;
            }

            EnsureDynamicColTimer(irb, SupportWakePolicy.WakeDynamicTimerMin);
            if (body.isKinematic)
            {
                ReadItemRigidbodyKinematicGuards(irb, out bool outOfRange, out float fixedFramesSinceSpawn);
                outOfRange = EffectiveOutOfRange(upper, irb, outOfRange);
                bool canUnlock = SupportWakePolicy.CanUnlockKinematicBody(
                    playing: GameState.playing,
                    recovering: GameState.recovering,
                    inShipyard: ScopedCargoFreeze.ShipyardFreeze(upper),
                    kinematicItemsTimer: Debugger.kinematicItemsTimer,
                    debugForceKinematicBoat: Debugger.debugForceKinematicBoat,
                    debugForceKinematic: irb.debugForceKinematic,
                    outOfRange: outOfRange,
                    fixedFramesSinceSpawn: fixedFramesSinceSpawn,
                    hasCollider: irb.GetComponentInChildren<Collider>() != null);
                if (canUnlock)
                    SetKinematic(body, false);
            }
            if (!body.isKinematic)
                body.WakeUp();

            if (entry != null)
            {
                entry.WasActive = true;
                entry.ActiveQuietSeconds = 0f;
                entry.HostMoving = true;
                entry.HostMovingUntil = Mathf.Max(entry.HostMovingUntil, Time.time + SupportWakePolicy.WakeHostMovingWindow);
                InvalidateLooseCache();
            }
        }

        internal static void OnDeferredMeshReleaseAwake(ItemRigidbody proxy, Rigidbody body)
        {
            if (body == null || body.isKinematic) return;
            try
            {
                body.WakeUp();
                var inst = Instance;
                if (inst == null || proxy == null) return;
                var item = proxy.GetShipItem();
                if (item != null && inst._byItem.TryGetValue(item, out var entry))
                {
                    entry.WasActive = true;
                    entry.ActiveQuietSeconds = 0f;
                    entry.HostMoving = true;
                    entry.HostMovingUntil = Mathf.Max(entry.HostMovingUntil, Time.time + SupportWakePolicy.WakeHostMovingWindow);
                    inst.InvalidateLooseCache();
                }
            }
            catch { }
        }

        private static void ComputeProxyPoseForItem(ShipItem item, out Vector3 pos, out Quaternion rot)
        {
            if (item.currentActualBoat != null && item.currentWalkCol != null)
            {
                Vector3 boatLocalPos = item.currentActualBoat.InverseTransformPoint(item.transform.position);
                Quaternion boatLocalRot = Quaternion.Inverse(item.currentActualBoat.rotation) * item.transform.rotation;
                pos = item.currentWalkCol.TransformPoint(boatLocalPos);
                rot = item.currentWalkCol.rotation * boatLocalRot;
            }
            else
            {
                pos = item.transform.position;
                rot = item.transform.rotation;
            }
        }

        private static void MoveProxyToItem(ShipItem item, bool kinematic, Vector3 vel, ItemRigidbody preloadedProxy = null,
            ushort acceptedDropBoat = BoatLocator.NoBoat, bool preserveCollisionMode = false)
        {
            try
            {
                if (!kinematic && Instance?.DeckAuthorityHeld(item) == true)
                {
                    kinematic = true;
                    vel = Vector3.zero;
                }
                var proxy = preloadedProxy != null ? preloadedProxy : (item != null ? item.GetItemRigidbody() : null);
                if (proxy == null) return;
                ComputeProxyPoseForItem(item, out Vector3 pos, out Quaternion rot);
                var pt = proxy.transform;
                if (!kinematic || (pt.position - pos).sqrMagnitude > 1e-8f || Quaternion.Angle(pt.rotation, rot) > 0.01f)
                    pt.SetPositionAndRotation(pos, rot);

                var body = proxy.GetBody();
                if (body == null) return;
                bool solid = kinematic && SolidCargo(item);
                // A kinematic puppet proxy is moved only when its item moved: items at rest on deck
                // then cost the physics/transform scene nothing each frame.
                bool sleepingCargo = !kinematic && HoldsSleepingCargo(item);
                bool wasKinematic = body.isKinematic;
                // Enforce vanilla kinematic guards (including recovery, sleep/load/shipyard,
                // unsold/nailed/held/attached/container, and colliderless newly-spawned proxies)
                // so forced drops or remote drops never flip a guarded body dynamic prematurely.
                bool holdKinematicForGuards = !kinematic && !sleepingCargo && !CanUnlockDynamicBody(item, proxy);
                if (sleepingCargo) FreezeCargoBody(body, deferRelease: true);
                else if (holdKinematicForGuards)
                {
                    if (!wasKinematic)
                    {
                        body.velocity = Vector3.zero;
                        body.angularVelocity = Vector3.zero;
                        SetKinematic(body, true);
                    }
                    if (item.sold && !item.nailed && item.held == null && !proxy.attached &&
                        !proxy.inStove && !ItemComponents.InStove(item) &&
                        proxy.GetCurrentBox() == null && proxy.GetCurrentInventorySlot() == null &&
                        !InPersonalInventory(item))
                        EnsureDynamicColTimer(proxy, SupportWakePolicy.WakeDynamicTimerMin);
                }
                else if (wasKinematic != kinematic) SetKinematic(body, kinematic);
                // While an item is in a hand (kinematic puppet) it must not push or collide with other
                // items on this machine — a kinematic body still shoves dynamic ones, so turn collision
                // detection off entirely; restore it when the item is freed to local physics. Free
                // cargo on a client stays solid as an obstacle for the hand (_solidCargo).
                bool wantDetect = !kinematic || solid;
                if (!preserveCollisionMode && body.detectCollisions != wantDetect) body.detectCollisions = wantDetect;
                // The drop pose can overlap the pile. Keep the correction speed capped even
                // when the body will only become dynamic after someone gets out of bed.
                if (!kinematic && !holdKinematicForGuards) body.maxDepenetrationVelocity = SettleDepenetration;
                if (sleepingCargo || holdKinematicForGuards) return;
                if (kinematic)
                {
                    if (!wasKinematic)
                    {
                        body.velocity = Vector3.zero;
                        body.angularVelocity = Vector3.zero;
                    }
                }
                else
                {
                    body.velocity = Vector3.ClampMagnitude(vel, MaxDropSpeed);
                    body.angularVelocity = Vector3.zero;
                    // One real accepted loose Drop, never the cart withdrawal, held replay,
                    // steady-state pose, or a zero-velocity handover of settled cargo.
                    if (acceptedDropBoat != BoatLocator.NoBoat && LooseSimulatedDeck(item, proxy, out ushort deck) &&
                        DeckDropScope.CanWake(acceptedDropBoat, deck, body.isKinematic))
                    {
                        EnsureDynamicColTimer(proxy, SupportWakePolicy.WakeDynamicTimerMin);
                        RestoreCargoCollisionMode(body);
                        body.WakeUp();
                    }
                }
            }
            catch { }
        }

        internal void RegisterLocalBoatItem(ShipItem item, ushort boatIndex)
        {
            if (item == null) return;
            item.sold = true;
            var saveable = item.GetComponent<SaveablePrefab>();
            if (saveable != null && saveable.instanceId == 0)
                saveable.RegisterToSave();
            EnsureBoatParentState(item, boatIndex);
            if (SessionGateway.IsBubbleLeader() && _baselineReady && saveable != null && saveable.instanceId > 0)
            {
                RefreshItems(force: true);
            }
        }

        private static readonly List<BoatEmbarkCollider> _embarkColScratch = new List<BoatEmbarkCollider>(4);

        private static Collider FirstEnabledRootCollider(ShipItem item)
        {
            if (item == null) return null;
            RootColliders.Clear();
            try
            {
                item.GetComponents(RootColliders);
                for (int i = 0; i < RootColliders.Count; i++)
                {
                    var c = RootColliders[i];
                    if (c != null && c.enabled && c.gameObject.activeInHierarchy)
                        return c;
                }
            }
            finally { RootColliders.Clear(); }
            return null;
        }

        private static bool IsItemInEmbarkCollider(ShipItem item, Collider embarkCollider)
        {
            if (item == null || embarkCollider == null || !embarkCollider.enabled || !embarkCollider.gameObject.activeInHierarchy)
                return false;
            try
            {
                Vector3 pos = item.transform.position;
                Collider itemCol = FirstEnabledRootCollider(item);
                if (itemCol != null)
                {
                    // Handover can run with autoSyncTransforms off. Bounds may still
                    // describe the previous pose, so use explicit poses where supported.
                    if (!(itemCol is MeshCollider imc && !imc.convex) &&
                        !(embarkCollider is MeshCollider emc && !emc.convex))
                    {
                        return Physics.ComputePenetration(
                            itemCol, pos, item.transform.rotation,
                            embarkCollider, embarkCollider.transform.position, embarkCollider.transform.rotation,
                            out _, out _);
                    }
                    return itemCol.bounds.Intersects(embarkCollider.bounds);
                }
                if (embarkCollider is BoxCollider box)
                {
                    Vector3 lp = embarkCollider.transform.InverseTransformPoint(pos) - box.center;
                    Vector3 half = box.size * 0.5f;
                    return Mathf.Abs(lp.x) <= half.x + 0.05f &&
                           Mathf.Abs(lp.y) <= half.y + 0.05f &&
                           Mathf.Abs(lp.z) <= half.z + 0.05f;
                }
                if (!(embarkCollider is MeshCollider mc && !mc.convex))
                    return (embarkCollider.ClosestPoint(pos) - pos).sqrMagnitude <= 0.0025f;
                return embarkCollider.bounds.Contains(pos);
            }
            catch { return false; }
        }

        private static bool IsItemInCurrentBoatEmbark(ShipItem item)
            => item != null && item.currentActualBoat != null && OwnEmbark(item, false) != null;

        // Repair stale player-volume bindings even outside the deck. A second item
        // volume on the same hull (e.g. cabin) can take over without re-entering it.
        private static Collider OwnEmbark(ShipItem item, bool shifting)
        {
            var current = CurrentEmbark.Get(item);
            if (ValidItemTrigger(current) && current.transform.parent == item.currentActualBoat &&
                (shifting || IsItemInEmbarkCollider(item, current))) return current;

            var match = FindBoatEmbarkCollider(item.currentActualBoat, item, out bool overlaps);
            var col = match != null ? match.GetComponent<Collider>() : null;
            if (current != col) CurrentEmbark.Set(item, col);
            return shifting || overlaps ? col : null;
        }

        private static void SyncBoatEmbarkTrigger(ShipItem item)
        {
            if (item == null || item.currentActualBoat == null) return;
            var stayed = StayedEmbark.Get(item);
            var own = OwnEmbark(item, false);
            if (item.held != null && ValidItemTrigger(stayed) &&
                stayed.transform.parent != item.currentActualBoat && IsItemInEmbarkCollider(item, stayed))
                return;
            if (stayed != own)
            {
                StayedEmbark.Set(item, own);
                item.frameCounter = 0;
            }
        }

        /// <summary>
        /// Ensure a client-held item's vanilla embark trigger field (<c>currentlyStayedEmbarkCol</c>)
        /// matches its actual physical overlap with the boat's <c>BoatEmbarkCollider</c>.
        /// Without this, an item placed on a boat via <see cref="EnsureBoatParentState"/> (where
        /// <c>ShipItem.ExtraFixedUpdate</c> was suppressed while remote-puppeted) keeps
        /// <c>currentlyStayedEmbarkCol == null</c>, so 2 FixedUpdates after pickup vanilla calls
        /// <c>ExitBoat()</c>, dropping <c>currentWalkCol</c> to null and moving <see cref="HeldItemProbe"/>
        /// out of <c>walkCol</c> into world space (no red outline / no deck/wall collision).
        /// </summary>
        internal static void SyncHeldBoatMembership(ShipItem item)
        {
            if (item == null || item.held == null) return;
            try
            {
                if (item.currentActualBoat != null)
                {
                    SyncBoatEmbarkTrigger(item);
                    return;
                }

                Transform playerBoat = GameState.currentBoat;
                if (playerBoat == null) return;
                BoatEmbarkCollider embark = FindBoatEmbarkCollider(playerBoat, item, requireOverlap: true);
                if (embark != null && embark.walkCollider != null)
                {
                    ushort boatIdx = BoatLocator.IndexOf(playerBoat);
                    if (boatIdx != BoatLocator.NoBoat)
                        EnsureBoatParentState(item, boatIdx);
                }
            }
            catch { }
        }

        private static BoatEmbarkCollider FindBoatEmbarkCollider(Transform boat, ShipItem item, bool requireOverlap = false)
        {
            var best = FindBoatEmbarkCollider(boat, item, out bool overlaps);
            return requireOverlap && !overlaps ? null : best;
        }

        private static BoatEmbarkCollider FindBoatEmbarkCollider(Transform boat, ShipItem item, out bool overlaps)
        {
            overlaps = false;
            if (boat == null) return null;
            BoatEmbarkCollider best = null;
            var bestRank = ItemEmbarkPolicy.Volume.Invalid;
            bool hasItemTag = false;
            _embarkColScratch.Clear();
            try
            {
                boat.GetComponentsInChildren(true, _embarkColScratch);
                for (int i = 0; i < _embarkColScratch.Count; i++)
                {
                    var candidate = _embarkColScratch[i];
                    if (candidate == null) continue;
                    bool itemTag = candidate.CompareTag("EmbarkCol");
                    hasItemTag |= itemTag;
                    var rank = ItemEmbarkPolicy.Rank(candidate.walkCollider != null, itemTag,
                        candidate.CompareTag("EmbarkColPlayer"));
                    if (rank == ItemEmbarkPolicy.Volume.Invalid || rank < bestRank) continue;
                    var col = candidate.GetComponent<Collider>();
                    if (col == null) continue;
                    bool contains = IsItemInEmbarkCollider(item, col);
                    bool direct = candidate.transform.parent == boat;
                    if (!ItemEmbarkPolicy.Prefer(rank, contains, direct, bestRank, overlaps,
                        best != null && best.transform.parent == boat)) continue;
                    best = candidate;
                    bestRank = rank;
                    overlaps = contains;
                    if (itemTag && contains && direct) break;
                }
            }
            finally { _embarkColScratch.Clear(); }
            // Only boats without an item tag may use a modded or player fallback.
            if (hasItemTag && bestRank != ItemEmbarkPolicy.Volume.Item)
            {
                overlaps = false;
                return null;
            }
            return best;
        }

        private static void EnsureBoatParentState(ShipItem item, ushort boatIndex)
        {
            if (item == null) return;
            try
            {
                Transform boat = BoatLocator.FindByIndex(boatIndex);
                if (boat == null) return;

                BoatEmbarkCollider embark = FindBoatEmbarkCollider(boat, item, out bool overlaps);
                if (embark == null || embark.walkCollider == null) return;

                Transform prevBoat = item.currentActualBoat;
                item.currentActualBoat = boat;
                item.currentWalkCol = embark.walkCollider;
                item.transform.parent = boat;

                var embarkCollider = embark.GetComponent<Collider>();
                CurrentEmbark.Set(item, embarkCollider);
                StayedEmbark.Set(item, overlaps ? embarkCollider : null);
                item.frameCounter = 0;

                var saveable = item.GetComponent<SaveablePrefab>();
                var boatSaveable = boat.parent != null ? boat.parent.GetComponent<SaveableObject>() : null;
                if (saveable != null && boatSaveable != null)
                    saveable.SetParentObject(boatSaveable.sceneIndex);

                var irb = item.itemRigidbodyC;
                if (irb == null) return;
                if (_fItemRigidbodyOnBoat == null)
                    _fItemRigidbodyOnBoat = typeof(ItemRigidbody).GetField("onBoat", BindingFlags.NonPublic | BindingFlags.Instance);
                bool onBoat = _fItemRigidbodyOnBoat != null && (bool)_fItemRigidbodyOnBoat.GetValue(irb);
                bool wrongBoat = onBoat && ((prevBoat != null && prevBoat != boat) || irb.transform.parent != embark.walkCollider);
                if (wrongBoat)
                {
                    var prevMass = prevBoat != null && prevBoat.parent != null ? prevBoat.parent.GetComponent<BoatMass>() : null;
                    if (prevMass != null) prevMass.RemoveItem(irb);
                    onBoat = false;
                }
                if (!onBoat)
                {
                    if (irb.GetBody() == null)
                    {
                        // ItemRigidbody.Start() has not run yet: move the proxy into walkCol now so it
                        // never sits in world space inside the boat hull, and defer BoatMass.AddItem to
                        // OnItemRigidbodyStart once the Rigidbody exists.
                        irb.transform.parent = embark.walkCollider;
                        ComputeProxyPoseForItem(item, out Vector3 proxyPos, out Quaternion proxyRot);
                        irb.transform.SetPositionAndRotation(proxyPos, proxyRot);
                        if (_fItemRigidbodyOnBoat != null) _fItemRigidbodyOnBoat.SetValue(irb, true);
                    }
                    else
                    {
                        irb.EnterBoat();
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ItemSync] Failed to parent item to boat: " + e.Message);
            }
        }

        private static void EnsureWorldParentState(ShipItem item)
        {
            if (item == null) return;
            try
            {
                if (_mShipItemExitBoat == null)
                    _mShipItemExitBoat = typeof(ShipItem).GetMethod("ExitBoat", BindingFlags.NonPublic | BindingFlags.Instance);
                // Vanilla's ShipItem.EnterHouse runs once, on trigger enter. An item RESTING in a house gets
                // no second enter, so undoing its membership here would be permanent: the host would then
                // save it as a loose world item and destroy it by distance instead of caching it with the
                // house. A copy in a remote hand has its root collider off (EnterRemoteHeldVisual) and gets
                // a fresh enter when the drop re-enables it, so only an enabled collider keeps the house.
                // Only the host's membership decides the save and the house cache.
                Transform house = Instance != null && SessionGateway.IsBubbleLeader() ? RestingHouseOf(item) : null;

                if (item.currentActualBoat != null && _mShipItemExitBoat != null)
                    _mShipItemExitBoat.Invoke(item, null);

                Transform world = FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null;
                if (house != null)
                {
                    item.transform.parent = house;
                    var irb = item.GetItemRigidbody();
                    if (irb != null && world != null) irb.transform.parent = world;
                }
                else if (world != null)
                {
                    item.transform.parent = world;
                    var irb = item.GetItemRigidbody();
                    if (irb != null) irb.transform.parent = world;
                }

                item.currentActualBoat = null;
                item.currentWalkCol = null;
                CurrentEmbark.Set(item, null);
                StayedEmbark.Set(item, null);

                var itemRb = item.GetItemRigidbody();
                if (itemRb != null)
                {
                    if (_fItemRigidbodyOnBoat == null)
                        _fItemRigidbodyOnBoat = typeof(ItemRigidbody).GetField("onBoat", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_fItemRigidbodyOnBoat != null)
                        _fItemRigidbodyOnBoat.SetValue(itemRb, false);
                }

                var saveable = item.GetComponent<SaveablePrefab>();
                if (saveable != null && house != null)
                    saveable.SetParentObject(house.GetComponent<SaveableObject>().sceneIndex);
                else if (saveable != null && saveable.GetParentObject() != -3)
                    saveable.SetParentObject(-1);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[ItemSync] Failed to unparent item from boat: " + e.Message);
            }
        }

        internal bool TryGetTrackedItemId(Component comp, out uint itemId)
        {
            itemId = 0u;
            if (comp == null) return false;
            ShipItem shipItem = comp as ShipItem;
            if (shipItem == null) shipItem = comp.GetComponent<ShipItem>();
            if (shipItem == null) shipItem = comp.GetComponentInParent<ShipItem>();
            if (shipItem != null)
            {
                int sid = InstanceIdOf(shipItem);
                if (sid > 0) { itemId = (uint)sid; return true; }
            }
            SaveablePrefab sav = comp as SaveablePrefab;
            if (sav == null) sav = comp.GetComponent<SaveablePrefab>();
            if (sav == null) sav = comp.GetComponentInParent<SaveablePrefab>();
            if (sav != null && sav.instanceId > 0)
            {
                itemId = (uint)sav.instanceId;
                return true;
            }
            return false;
        }

        internal ushort GetTrackedItemSupportBoat(uint itemId)
        {
            if (itemId == 0u || itemId > int.MaxValue) return BoatLocator.NoBoat;
            ShipItem item = FindByInstanceId((int)itemId);
            if (item == null) return BoatLocator.NoBoat;
            if (item.held != null) return BoatLocator.NoBoat;
            Transform boat = item.currentActualBoat;
            if (boat == null) return BoatLocator.NoBoat;
            ushort idx = BoatLocator.IndexOf(boat);
            if (idx == 0 || idx == BoatLocator.NoBoat) return BoatLocator.NoBoat;
            if (SessionGateway.IsDedicatedActive && !SessionGateway.IsDedicatedBubbleBoat(idx))
                return BoatLocator.NoBoat;
            return idx;
        }

        internal bool CanLocalControlItem(uint itemId)
        {
            Runtime.CoopBehaviour coop = Runtime.CoopBehaviour.Instance;
            IAuthorityContext auth = coop != null ? coop.Authority : null;
            if (auth == null || !auth.HasBubbleAssignment)
                return DedicatedItemPolicy.CanControlUnassigned(HasWorldServerItemContext);

            ushort boatIdx = GetTrackedItemSupportBoat(itemId);
            if (boatIdx != BoatLocator.NoBoat)
                return !DeckAuthorityHeld(boatIdx) && auth.SimulatesBoat(boatIdx);

            if (itemId > 0u && itemId <= int.MaxValue && _byInstanceId.TryGetValue((int)itemId, out ItemEntry entry))
            {
                uint myNet = SessionGateway.LocalNetId();
                if (entry.HolderNetId != 0u && entry.HolderNetId == myNet)
                    return true;
            }
            return auth.IsBubbleLeader;
        }

        internal bool TrySetModItemPoseSafe(uint itemId, Vector3 worldPos, Quaternion worldRot, bool kinematic)
        {
            if (itemId == 0u || itemId > int.MaxValue) return false;
            ShipItem item = FindByInstanceId((int)itemId);
            if (item == null || DeckAuthorityHeld(item)) return false;
            item.transform.SetPositionAndRotation(worldPos, worldRot);

            bool isRemotePuppet = !CanLocalControlItem(itemId);
            if (isRemotePuppet)
            {
                MoveProxyToItem(item, true, Vector3.zero);
            }
            else
            {
                ItemRigidbody proxy = item.GetItemRigidbody();
                if (proxy != null)
                {
                    ComputeProxyPoseForItem(item, out Vector3 proxyPos, out Quaternion proxyRot);
                    proxy.transform.SetPositionAndRotation(proxyPos, proxyRot);
                    Rigidbody body = proxy.GetBody();
                    if (body != null)
                    {
                        if (body.isKinematic != kinematic)
                            SetKinematic(body, kinematic);
                        if (kinematic)
                        {
                            body.velocity = Vector3.zero;
                            body.angularVelocity = Vector3.zero;
                        }
                    }
                }
            }
            Physics.SyncTransforms();
            return true;
        }

        /// <summary>The island house (game 0.39) a free item belongs to through vanilla's own trigger
        /// (<c>ShipItem.EnterHouse</c>: parent = the "House" trigger, parentObject = its sceneIndex), or null.</summary>
        private static Transform RestingHouseOf(ShipItem item)
        {
            var parent = item.transform.parent;
            if (parent == null || !parent.CompareTag("House")) return null;
            if (!HasEnabledRootCollider(item)) return null;
            var saveable = item.GetComponent<SaveablePrefab>();
            var house = parent.GetComponent<SaveableObject>();
            return saveable != null && house != null && saveable.GetParentObject() == house.sceneIndex ? parent : null;
        }
    }
}
