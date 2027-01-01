using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private const float ProjectionRestoreRadius = 700f;
        private const float ItemProjectionResyncInterval = 5f;
        private const int ProjectionResyncAttempts = 2;

        private sealed class LostItemProjection
        {
            internal ItemDisappearance Cause;
            internal int PrefabIndex, Requests;
            internal float ReadyAt;
            internal bool HasPosition;
            internal CoordFrame Frame;
            internal ushort Boat;
            internal Vector3 WirePos;
            internal uint MinimumRevision, SpawnBubble, SpawnEpoch;
            internal long MinimumTick;
            internal ulong SpawnSession;
            internal SpawnObjectMsg VerifiedSpawn;
            internal NetPeer SpawnPeer;
        }

        private readonly DeferredBootstrapSpawns<LostItemProjection> _projectionLosses =
            new DeferredBootstrapSpawns<LostItemProjection>(JoinBootstrapCodec.LegacyMaxItems);
        private float _nextProjectionResync, _nextProjectionLossLog;

        internal bool HasEvictedSharedChartIdentity(int id, int prefab)
        {
            if (id <= 0 || prefab <= 0 || !_hostIds.Contains(id) || _tombstones.Contains(id) ||
                _localClaimed.Contains(id) || !_projectionLosses.TryGet(id, out var loss) ||
                loss.Cause != ItemDisappearance.RangeEviction || loss.PrefabIndex != prefab)
                return false;
            if (!SessionGateway.IsDedicatedActive) return true;
            if (loss.Frame == CoordFrame.Boat && !SessionGateway.IsDedicatedBubbleBoat(loss.Boat))
                return false;
            return ItemDedicatedBridge.IsAuthoritativeLiveItem(id);
        }

        internal static Transform ResolveWorldPoseTransform(ShipItem item, bool usePlayerFrame, bool held, bool syncVisualToProxy)
        {
            if (item == null) return null;
            var proxy = item.itemRigidbodyC;
            var proxyTransform = proxy != null ? proxy.transform : null;
            var origin = FloatingOriginManager.instance;
            bool proxyShiftedByOrigin = proxyTransform != null && origin != null && proxyTransform.parent == origin.transform;
            bool outOfRange = false;
            if (proxy != null) ReadItemRigidbodyKinematicGuards(proxy, out outOfRange, out _);
            if (proxy != null && ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(
                    usePlayerFrame: usePlayerFrame,
                    held: held,
                    sold: item.sold,
                    onBoat: item.currentActualBoat != null || item.currentWalkCol != null,
                    hasVisualParent: item.transform.parent != null,
                    proxyEnabled: proxy.enabled && proxy.gameObject.activeInHierarchy,
                    proxyShiftedByOrigin: proxyShiftedByOrigin,
                    outOfRange: outOfRange,
                    inBox: proxy.GetCurrentBox() != null,
                    inSlot: proxy.GetCurrentInventorySlot() != null,
                    inStove: proxy.inStove))
            {
                if (syncVisualToProxy)
                    item.transform.SetPositionAndRotation(proxyTransform.position, proxyTransform.rotation);
                return proxyTransform;
            }
            if (syncVisualToProxy && !held && !usePlayerFrame) FollowShoreLampHook(item);
            return item.transform;
        }

        // A hung lamp's own body stays where the lamp left the hand, so its hook is the only shifted anchor.
        // Same placement as HangableItem.LateUpdate, which has not run yet when a pose is read in Update.
        private static void FollowShoreLampHook(ShipItem item)
        {
            if (item.currentActualBoat != null || item.itemRigidbodyC == null || !item.itemRigidbodyC.inStove) return;
            var hook = ReadVanillaLampSocketClaim(item);
            if (hook == null || hook.held != null || hook.currentActualBoat != null) return;
            ResolveWorldPoseTransform(hook, usePlayerFrame: false, held: false, syncVisualToProxy: true);
            item.transform.position = NativeHangPosition(hook);
        }

        // The object is already gone for the shared world, although Unity destroys it at the end of the frame.
        private bool IsLeavingScene(ItemEntry entry)
            => ItemDisappearancePolicy.IsLeavingScene(_destroyingItems.Contains(entry.Item),
                entry.Saveable != null ? entry.Saveable.GetParentObject() : 0);

        internal bool TryCapturePreDestroyEvictionPos(ShipItem item, out Vector3 realPos)
        {
            realPos = Vector3.zero;
            if (item == null || !CoordSpace.Ready) return false;
            bool remoteHeld = _byItem.TryGetValue(item, out var entry) && entry.HolderNetId != 0;
            Transform poseT = ResolveWorldPoseTransform(item, usePlayerFrame: false,
                held: item.held != null || remoteHeld, syncVisualToProxy: false);
            if (poseT == null) return false;
            realPos = CoordSpace.LocalToReal(poseT.position);
            return true;
        }

        internal bool RetainAuthoritativeProjection(ShipItem item, bool economyCleanup)
        {
            if (!SessionGateway.IsGameplayConnected() || item == null || !_byItem.TryGetValue(item, out var entry) ||
                _tombstones.Contains(entry.InstanceId) || !IsCurrentItemEntry(entry)) return false;
            // The economy simulator can be a bubble follower. Its local range cleanup
            // must not settle an outstanding loan on a still-live world item.
            bool isLeader = SessionGateway.IsBubbleLeader();
            bool retain = isLeader || (economyCleanup && EconomyOverhaulCompat.LocalFinanced(item));
            if (retain)
                ResolveWorldPoseTransform(item, usePlayerFrame: false,
                    held: item.held != null || entry.HolderNetId != 0, syncVisualToProxy: isLeader);
            return retain;
        }

        internal void ObserveCompletedItemDestruction(ShipItem item, bool rangeEviction, bool localCachePack,
            bool rangeHookBound, bool gameplayRemoval, bool hasPreDestroyEvictionPos = false,
            Vector3 preDestroyEvictionRealPos = default(Vector3))
        {
            if (item == null || !_byItem.TryGetValue(item, out var entry) ||
                InteractionContext.Source == InteractionSource.Baseline) return;
            entry.Disappearance = ItemDisappearancePolicy.FromNativeDestroy(rangeEviction, localCachePack, rangeHookBound,
                gameplayRemoval || ReferenceEquals(item, _consumingItem) || _operationApplying);
            if (entry.Disappearance == ItemDisappearance.LocalCachePack) _destroyingItems.Add(item);
            if (rangeEviction && !localCachePack)
            {
                if (hasPreDestroyEvictionPos)
                {
                    entry.HasEvictionPosition = true;
                    entry.EvictionRealPos = preDestroyEvictionRealPos;
                }
                else if (CoordSpace.Ready)
                {
                    Transform poseT = ResolveWorldPoseTransform(item, usePlayerFrame: false,
                        held: item.held != null || entry.HolderNetId != 0, syncVisualToProxy: false);
                    entry.HasEvictionPosition = true;
                    entry.EvictionRealPos = CoordSpace.LocalToReal(poseT.position);
                }
            }
        }

        internal List<ShipItem> CaptureStoveFuelDestruction(ShipItemStove stove)
        {
            if (!IsHostSession || stove == null || DeckAuthorityHeld(stove) ||
                InteractionContext.Source == InteractionSource.Baseline || !_byItem.TryGetValue(stove, out var parent) ||
                parent.InstanceId <= 0 || _tombstones.Contains(parent.InstanceId) || !IsCurrentItemEntry(parent))
                return null;
            List<ShipItem> result = null;
            foreach (var nativeFuel in stove.GetComponentsInChildren<StoveFuel>(true))
            {
                var item = nativeFuel != null ? nativeFuel.GetComponent<ShipItem>() : null;
                if (item == null || !_byItem.TryGetValue(item, out var entry) || entry.InstanceId <= 0 ||
                    _tombstones.Contains(entry.InstanceId) || !IsCurrentItemEntry(entry) ||
                    !ItemComponents.TryGetBoundFuelStove(item, out var bound) || bound != stove)
                    continue;
                (result ??= new List<ShipItem>()).Add(item);
            }
            return result;
        }

        internal void ObserveDestroyedStoveFuel(List<ShipItem> fuel)
        {
            if (fuel == null) return;
            foreach (var item in fuel)
            {
                // The successful native DestroyItem scheduled Unity to destroy the subtree.
                // Its child receives neither a DestroyItem postfix nor a SaveablePrefab unregister.
                if (item == null || !_byItem.TryGetValue(item, out var entry) || !IsCurrentItemEntry(entry)) continue;
                entry.Disappearance = ItemDisappearance.NativeDestruction;
                try { item.GetComponent<SaveablePrefab>()?.Unregister(); }
                catch (Exception fault)
                {
                    Plugin.Logger.LogWarning("[ItemSync] Stove fuel unregister #" + entry.InstanceId + ": " + fault.Message);
                }
            }
        }

        private void ObserveItemLeavingRegistry(ItemEntry entry, bool isLeader)
        {
            var cause = entry.Disappearance;
            if (entry.InstanceId > 0 && NativeLampSession?.RestageNativeLampLocalEviction((uint)entry.InstanceId) == true)
                cause = ItemDisappearance.RangeEviction; // An active typed link is not a native retirement receipt.
            if (cause == ItemDisappearance.Unknown && isLeader && !SessionGateway.IsDedicatedActive &&
                entry.Item != null && InPersonalInventory(entry.Item))
                cause = ItemDisappearance.PrivateBelt;
            if (ItemDisappearancePolicy.RetiresSharedIdentity(isLeader, cause))
            {
                BroadcastDespawn(entry);
                return;
            }

            // Remove only the local binding. Keep ownership, identity and save
            // membership; vanilla may simply have packed the object into a cache.
            _registry.Remove(entry.NetId);
            if ((entry.Item != null && cause != ItemDisappearance.RangeEviction) ||
                _tombstones.Contains(entry.InstanceId) || _localClaimed.Contains(entry.InstanceId) ||
                (cause != ItemDisappearance.RangeEviction && cause != ItemDisappearance.Unknown))
                return;
            if (!isLeader && !_hostIds.Contains(entry.InstanceId) &&
                !ItemDedicatedBridge.IsAuthoritativeLiveItem(entry.InstanceId)) return;

            var pose = entry.RemotePose ?? entry.AppliedRemoteState;
            var loss = new LostItemProjection
            {
                Cause = cause, PrefabIndex = entry.PrefabIndex, ReadyAt = Time.unscaledTime + 0.1f,
                MinimumRevision = Math.Max(entry.Revision, entry.Gate.Version), MinimumTick = pose?.Tick ?? long.MinValue,
            };
            if (entry.HasEvictionPosition)
            {
                loss.HasPosition = true;
                loss.Frame = CoordFrame.World;
                loss.WirePos = entry.EvictionRealPos;
            }
            else if (pose != null || entry.HasHostSentPose)
            {
                loss.HasPosition = true;
                loss.Frame = pose?.Frame ?? entry.HostSentFrame;
                loss.Boat = pose?.BoatIndex ?? entry.HostSentBoatIndex;
                loss.WirePos = pose?.Pos ?? entry.HostSentPos;
            }
            bool queued = _projectionLosses.Enqueue(entry.InstanceId, loss);
            if (!queued) ReportItemQueueOverflow(entry.InstanceId, "projection recovery");
            else if (cause == ItemDisappearance.Unknown && Time.unscaledTime >= _nextProjectionLossLog)
            {
                _nextProjectionLossLog = Time.unscaledTime + 5f;
                Plugin.Logger.LogWarning("[ItemSync] Lost local item projection #" + entry.InstanceId +
                    "; retained world identity (awaiting manifest/cache).");
            }
        }

        private void ObserveProjectionSpawn(SpawnObjectMsg spawn, NetPeer peer)
        {
            // Not a general pose override: only a real, loose-world SpawnObject
            // admitted from the current host/server can supersede an eviction point.
            if (peer == null || !SessionGateway.IsFromServer(peer) ||
                !_projectionLosses.TryGet(spawn.InstanceId, out var loss) || loss.PrefabIndex != spawn.PrefabIndex ||
                !spawn.Sold || spawn.Attached || spawn.Nailed || spawn.HolderNetId != 0 ||
                spawn.CrateId != 0 || spawn.CargoPort >= 0 || spawn.InventorySlot >= 0 ||
                !ItemDisappearancePolicy.SpawnNotOlder(spawn.Revision, spawn.Tick, loss.MinimumRevision, loss.MinimumTick) ||
                !LooseSpawnFrameAllowed(spawn)) return;

            var coop = SessionGateway.IsDedicatedPlaying ? Runtime.CoopBehaviour.Instance : null;
            if (coop != null && (coop.Dedicated == null || coop.Authority?.HasBubbleAssignment != true ||
                !SessionGateway.IsServerPushInDedicated(peer))) return;
            if (loss.VerifiedSpawn != null && ProjectionSpawnSourceCurrent(loss) &&
                !ItemDisappearancePolicy.SpawnNotOlder(spawn.Revision, spawn.Tick,
                    loss.VerifiedSpawn.Revision, loss.VerifiedSpawn.Tick)) return;

            loss.VerifiedSpawn = spawn;
            loss.SpawnPeer = peer;
            loss.SpawnSession = coop?.Dedicated?.SessionId ?? 0;
            loss.SpawnBubble = coop?.Authority?.ActiveBubbleId ?? 0;
            loss.SpawnEpoch = coop?.Authority?.ActiveBubbleEpoch ?? 0;
        }

        private bool ProjectionSpawnSourceCurrent(LostItemProjection loss)
        {
            if (loss.SpawnPeer == null || !SessionGateway.IsFromServer(loss.SpawnPeer)) return false;
            if (!SessionGateway.IsDedicatedPlaying) return loss.SpawnSession == 0;
            var coop = Runtime.CoopBehaviour.Instance;
            return loss.SpawnSession != 0 && coop?.Dedicated?.SessionId == loss.SpawnSession &&
                coop.Authority?.ActiveBubbleId == loss.SpawnBubble && coop.Authority.ActiveBubbleEpoch == loss.SpawnEpoch;
        }

        private bool LooseSpawnFrameAllowed(SpawnObjectMsg spawn)
        {
            var pos = spawn.Pos;
            var rot = spawn.Rot;
            if (!FiniteProjectionValue(pos.x) || !FiniteProjectionValue(pos.y) || !FiniteProjectionValue(pos.z) ||
                !FiniteProjectionValue(rot.x) || !FiniteProjectionValue(rot.y) || !FiniteProjectionValue(rot.z) ||
                !FiniteProjectionValue(rot.w)) return false;
            if (spawn.Frame == CoordFrame.World)
                return spawn.BoatIndex == 0 || spawn.BoatIndex == BoatLocator.NoBoat;
            return spawn.Frame == CoordFrame.Boat && spawn.BoatIndex != 0 && spawn.BoatIndex != BoatLocator.NoBoat &&
                SessionGateway.IsDedicatedBubbleBoat(spawn.BoatIndex);
        }

        private static bool FiniteProjectionValue(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        // A non-baseline, direct world-frame snapshot is a server witness of a
        // current loose shore row, not a tombstone revocation or a leader's pose
        // manifest. It also recovers the item for the current leader if the native
        // scene discarded it before our registry observed the loaded identity.
        private bool TryApplyNearbyShoreSnapshot(SpawnObjectMsg msg, NetPeer peer)
        {
            if (!NearbyShoreHydrationSnapshot.IsSnapshot(msg) ||
                peer == null || !SessionGateway.IsServerPushInDedicated(peer)) return false;

            var coop = Runtime.CoopBehaviour.Instance;
            if (!SessionGateway.IsGameplayConnected() || coop?.Authority?.HasBubbleAssignment != true || coop.Authority.LeaderNetId == 0 ||
                !GameState.playing || GameState.currentlyLoading || !_baselineReady || !CoordSpace.Ready) return true;
            var id = msg.InstanceId;
            var ledger = coop.Dedicated?.ItemLedger;
            bool liveCurrent = ledger != null && ledger.TryGet((uint)id, out var row) && !row.IsTombstone &&
                row.Revision == msg.Revision && row.BoatIndex == 0 && row.ParentItemId == 0 &&
                GetTrackedRevision(id) <= msg.Revision;
            if (!liveCurrent || _tombstones.Contains(id) || _localClaimed.Contains(id) || _serverBeltIds.Contains(id) ||
                _restoringItems.ContainsKey(id) || _pendingDedicatedBootstrapSpawns.TryGet(id, out _) ||
                _pendingBootstrapMemberships.TryGet(id, out _)) return true;
            if (_pendingStates.TryGetValue(id, out var state) &&
                !ItemDisappearancePolicy.SpawnNotOlder(msg.Revision, msg.Tick, state.Revision, state.Tick) ||
                _pendingSpawns.TryGetValue(id, out var spawn) &&
                !ItemDisappearancePolicy.SpawnNotOlder(msg.Revision, msg.Tick, spawn.Revision, spawn.Tick)) return true;

            var camera = Camera.main;
            bool near = camera != null && LooseSpawnFrameAllowed(msg) &&
                (camera.transform.position - CoordSpace.RealToLocal(msg.Pos)).sqrMagnitude <=
                    SailwindCoop.WorldServer.WorldServerHost.NearbyShoreHydrationRadius *
                    SailwindCoop.WorldServer.WorldServerHost.NearbyShoreHydrationRadius;
            if (!near) return true;
            if (_byInstanceId.TryGetValue(id, out var existing))
            {
                // An existing exact native replica is never moved/rendered twice by this
                // replay. Don't bind a local pickup or pending operation as free cargo.
                if (existing != null && existing.PrefabIndex == msg.PrefabIndex && IsCurrentItemEntry(existing) &&
                    !_pendingClientItems.Contains(existing.Item) && !IsOperationCreated(existing.Item) &&
                    !existing.PendingDrop && existing.HolderNetId == 0 && existing.InventorySlot < 0 &&
                    !LocalHand(existing.Item) && !InPersonalInventory(existing.Item))
                {
                    if (existing.ParkedRemoteHand)
                        QueueRestoredItem(msg);
                    else
                        RecordHostSharedId(id);
                }
                return true;
            }
            // A saved identity with a different prefab means a conflicting generation;
            // never remap it or evict cached native objects to manufacture this replica.
            foreach (var saved in _saveIdentity.Entries)
                if (saved.Key == id && saved.Value != msg.PrefabIndex) return true;
            if (_projectionLosses.TryGet(id, out var loss))
            {
                // The verified newest pose and native destroy end-of-frame fence
                // still apply to this same ID, even on a direct server replay.
                ObserveProjectionSpawn(msg, peer);
                if (!ReferenceEquals(loss.VerifiedSpawn, msg) || !MayRecreateLostProjection(id, msg.PrefabIndex, loss, msg))
                    return true;
            }
            var cached = CachedLocalItemIds(failClosed: true);
            bool reserved = SaveablePrefab.existingInstanceIds?.Contains(id) == true || cached == null || cached.Contains(id);
            if (!ItemDisappearancePolicy.CanHydrateColdShore(true, liveCurrent, near, reserved)) return true;
            // Awake can precede the network index, and a native object in that
            // window must not be remapped or cloned (even with a mismatched prefab).
            foreach (var other in ShipItemRegistry.Active())
                if (other != null && InstanceIdOf(other) == id) return true;
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                var item = SpawnClientItem(id, msg.PrefabIndex, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot,
                    msg.Amount, msg.Health, msg.Sold, msg.Nailed);
                if (item == null) return true;
                var bound = BindClientSpawn(item, id, msg.PrefabIndex, confirmedGrant: true);
                if (bound == null || bound.Item != item || bound.PrefabIndex != msg.PrefabIndex)
                {
                    _destroyingItems.Add(item);
                    try { item.GetComponent<SaveablePrefab>()?.Unregister(); }
                    catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] Failed to unregister unbound shore item: " + e.Message); }
                    UnityEngine.Object.Destroy(item.gameObject);
                    return true;
                }
                RecordHostSharedId(id);
                _saveIdentity.Add(id, msg.PrefabIndex);
                _lastLoadedSaveIdentity.Add(id, msg.PrefabIndex);
                _seededServerRevisions[id] = msg.Revision;
                _projectionLosses.Remove(id);
                bound.Revision = Math.Max(bound.Revision, msg.Revision);
                ApplyScalarState(item, msg.Amount, msg.Health, msg.Sold, msg.Nailed);
                ObserveConfirmedRodWear(bound, msg.Revision, msg.Health);
                ApplyMissionIndex(item, id, msg.MissionIndex);
                ItemComponents.RestoreSavedValues(item, new SailwindCoop.WorldServer.ItemRecord {
                    Amount = msg.Amount, Health = msg.Health, ExtraValues = msg.Extras });
                if (!SessionGateway.IsBubbleLeader())
                {
                    var initial = new ItemStateMsg {
                        InstanceId = id, PrefabIndex = msg.PrefabIndex, Revision = msg.Revision, Tick = msg.Tick,
                        Frame = msg.Frame, BoatIndex = BoatLocator.NoBoat, Pos = msg.Pos, Rot = msg.Rot,
                        Amount = msg.Amount, Health = msg.Health, Sold = true, CargoPort = -1, InventorySlot = -1,
                        Extras = msg.Extras, Details = msg.Details };
                    if (TryApplyItemState(initial) != ItemApplyStatus.Applied) QueueState(initial);
                }
                else
                {
                    // The leader keeps its native body and does not apply the follower's initial state.
                    // This snapshot is proven loose, so fold the same vendor visual on both copies.
                    WindicatorsCompat.SyncVisual(item, remoteHeld: false, inInventory: false, attached: false);
                }
                _pendingSpawns.Remove(id);
                _spawnWait.Remove(id);
                Remember("nearby shore hydration id=" + id);
            }
            return true;
        }

        private bool MayRecreateLostProjection(int id, int prefab, LostItemProjection loss, SpawnObjectMsg spawn)
        {
            if (loss.PrefabIndex != prefab || Time.unscaledTime < loss.ReadyAt) return false;
            var camera = Camera.main;
            if (camera == null) return false;
            var viewer = camera.transform.position;
            bool knownSpawn = spawn != null && ReferenceEquals(spawn, loss.VerifiedSpawn);
            // Once a queued snapshot loses its sender's lease, do not resurrect
            // it through the old-position fallback.
            if (knownSpawn && (!ProjectionSpawnSourceCurrent(loss) || !LooseSpawnFrameAllowed(spawn))) return false;
            bool verified = knownSpawn;
            if (spawn != null &&
                (!ItemDisappearancePolicy.SpawnNotOlder(spawn.Revision, spawn.Tick, loss.MinimumRevision, loss.MinimumTick) ||
                 (loss.VerifiedSpawn != null && ProjectionSpawnSourceCurrent(loss) &&
                    !ItemDisappearancePolicy.SpawnNotOlder(spawn.Revision, spawn.Tick,
                        loss.VerifiedSpawn.Revision, loss.VerifiedSpawn.Tick)))) return false;
            bool inReach = ItemDisappearancePolicy.ProjectionPoseInReach(verified,
                verified && WirePoseInReach(spawn.Frame, spawn.BoatIndex, spawn.Pos, viewer),
                !verified && ProjectionInReach(loss, viewer));
            // Even a live spawn must not duplicate a replica held by a native cache.
            return inReach && ((loss.Cause == ItemDisappearance.RangeEviction && !verified) ||
                !CachedLocalItemIds().Contains(id));
        }

        private static bool ProjectionInReach(LostItemProjection loss, Vector3 viewer)
        {
            if (Time.unscaledTime < loss.ReadyAt) return false; // allow native end-of-frame destruction
            return !loss.HasPosition || WirePoseInReach(loss.Frame, loss.Boat, loss.WirePos, viewer);
        }

        private static bool WirePoseInReach(CoordFrame frame, ushort boatIndex, Vector3 pos, Vector3 viewer)
        {
            if (!CoordSpace.Ready) return false;
            var boat = frame == CoordFrame.Boat ? BoatLocator.FindByIndex(boatIndex) : null;
            if (frame == CoordFrame.Boat && boat == null) return false;
            Vector3 local = boat != null ? boat.TransformPoint(pos) : CoordSpace.RealToLocal(pos);
            return (viewer - local).sqrMagnitude <= ProjectionRestoreRadius * ProjectionRestoreRadius;
        }

        private void RetryItemProjectionLosses()
        {
            if (!IsClientSession || !_baselineReady || GameState.currentlyLoading || !GameState.playing ||
                _projectionLosses.Count == 0 || Time.unscaledTime < _nextProjectionResync) return;
            _nextProjectionResync = Time.unscaledTime + ItemProjectionResyncInterval;
            var camera = Camera.main;
            if (camera == null) return;
            var viewer = camera.transform.position;
            HashSet<int> cached = null;
            bool request = false;
            int scans = System.Math.Min(_projectionLosses.Count, DeferredBootstrapSpawns<LostItemProjection>.ScanBudget);
            for (int i = 0; i < scans && _projectionLosses.Count != 0; i++)
            {
                int id = _projectionLosses.Rotate(out var loss);
                if (_tombstones.Contains(id) || _localClaimed.Contains(id) ||
                    _byInstanceId.TryGetValue(id, out var live) && IsCurrentItemEntry(live))
                {
                    _projectionLosses.Remove(id);
                    continue;
                }
                if (loss.Requests >= ProjectionResyncAttempts) continue;
                if (loss.Cause != ItemDisappearance.RangeEviction &&
                    (cached ??= CachedLocalItemIds()).Contains(id)) continue;
                if (!ProjectionInReach(loss, viewer)) continue;
                loss.Requests++;
                request = true;
            }
            // The existing connected-session ready request asks the authority for
            // a complete manifest. Do not invent a wire action or a local pose.
            if (request) SendReadyPing();
        }

        private void ClearItemProjectionLosses()
        {
            _projectionLosses.Clear();
            _nextProjectionResync = _nextProjectionLossLog = 0f;
        }
    }
}
