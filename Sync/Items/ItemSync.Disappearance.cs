using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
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
            new DeferredBootstrapSpawns<LostItemProjection>();
        private float _nextProjectionResync, _nextProjectionLossLog;

        internal bool HasEvictedSharedChartIdentity(int id, int prefab)
        {
            if (id <= 0 || prefab <= 0 || !_hostIds.Contains(id) || _tombstones.Contains(id) ||
                _localClaimed.Contains(id) || !_projectionLosses.TryGet(id, out var loss) ||
                loss.Cause != ItemDisappearance.RangeEviction || loss.PrefabIndex != prefab)
                return false;
            if (!SessionGateway.IsDedicatedActive) return true;
            if (loss.Frame == CoordFrame.Boat && !SessionGateway.IsDedicatedBubbleBoat(_net, loss.Boat))
                return false;
            return ItemDedicatedBridge.IsAuthoritativeLiveItem(id);
        }

        internal bool RetainAuthoritativeProjection(ShipItem item)
            => IsHostSession && item != null && _byItem.TryGetValue(item, out var entry) &&
                !_tombstones.Contains(entry.InstanceId) && IsCurrentItemEntry(entry);

        internal void ObserveCompletedItemDestruction(ShipItem item, bool rangeEviction, bool rangeHookBound, bool gameplayRemoval)
        {
            if (item == null || !_byItem.TryGetValue(item, out var entry) ||
                InteractionContext.Source == InteractionSource.Baseline) return;
            entry.Disappearance = ItemDisappearancePolicy.FromNativeDestroy(rangeEviction, rangeHookBound,
                gameplayRemoval || ReferenceEquals(item, _consumingItem) || _operationApplying);
            if (rangeEviction && CoordSpace.Ready)
            {
                entry.HasEvictionPosition = true;
                entry.EvictionRealPos = CoordSpace.LocalToReal(item.transform.position);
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
                cause = ItemDisappearance.ClassicPrivateBelt;
            if (ItemDisappearancePolicy.RetiresSharedIdentity(isLeader, cause))
            {
                BroadcastDespawn(entry);
                return;
            }

            // Remove only the local binding. Keep ownership, identity and save
            // membership; vanilla may simply have packed the object into a cache.
            _net.Registry.Remove(entry.NetId);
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
            if ((cause == ItemDisappearance.Unknown || !queued) && Time.unscaledTime >= _nextProjectionLossLog)
            {
                _nextProjectionLossLog = Time.unscaledTime + 5f;
                Plugin.Logger.LogWarning("[ItemSync] Lost local item projection #" + entry.InstanceId +
                    "; retained world identity (" + (queued ? "awaiting manifest/cache" : "reconciliation queue full") + ").");
            }
        }

        private void ObserveProjectionSpawn(SpawnObjectMsg spawn, NetPeer peer)
        {
            // Not a general pose override: only a real, loose-world SpawnObject
            // admitted from the current host/server can supersede an eviction point.
            if (peer == null || !SessionGateway.IsFromServerOrHost(_net, peer) ||
                !_projectionLosses.TryGet(spawn.InstanceId, out var loss) || loss.PrefabIndex != spawn.PrefabIndex ||
                !spawn.Sold || spawn.Attached || spawn.Nailed || spawn.HolderNetId != 0 ||
                spawn.CrateId != 0 || spawn.CargoPort >= 0 || spawn.InventorySlot >= 0 ||
                !ItemDisappearancePolicy.SpawnNotOlder(spawn.Revision, spawn.Tick, loss.MinimumRevision, loss.MinimumTick) ||
                !LooseSpawnFrameAllowed(spawn)) return;

            var coop = SessionGateway.IsDedicatedPlaying ? Runtime.CoopBehaviour.Instance : null;
            if (coop != null && (coop.Dedicated == null || coop.Authority?.HasBubbleAssignment != true ||
                !SessionGateway.IsServerPushInDedicated(_net, peer))) return;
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
            if (loss.SpawnPeer == null || !SessionGateway.IsFromServerOrHost(_net, loss.SpawnPeer)) return false;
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
                SessionGateway.IsDedicatedBubbleBoat(_net, spawn.BoatIndex);
        }

        private static bool FiniteProjectionValue(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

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
