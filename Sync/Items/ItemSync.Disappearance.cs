using System.Collections.Generic;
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
        }

        private readonly DeferredBootstrapSpawns<LostItemProjection> _projectionLosses =
            new DeferredBootstrapSpawns<LostItemProjection>();
        private float _nextProjectionResync, _nextProjectionLossLog;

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

        private void ObserveItemLeavingRegistry(ItemEntry entry, bool isLeader)
        {
            var cause = entry.Disappearance;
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
            var loss = new LostItemProjection { Cause = cause, PrefabIndex = entry.PrefabIndex, ReadyAt = Time.unscaledTime + 0.1f };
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

        private bool MayRecreateLostProjection(int id, int prefab, LostItemProjection loss)
        {
            var camera = Camera.main;
            return loss.PrefabIndex == prefab && camera != null && ProjectionInReach(loss, camera.transform.position) &&
                (loss.Cause == ItemDisappearance.RangeEviction || !CachedLocalItemIds().Contains(id));
        }

        private static bool ProjectionInReach(LostItemProjection loss, Vector3 viewer)
        {
            if (Time.unscaledTime < loss.ReadyAt) return false; // allow native end-of-frame destruction
            if (!loss.HasPosition) return true;
            if (!CoordSpace.Ready) return false;
            Transform boat = loss.Frame == CoordFrame.Boat ? BoatLocator.FindByIndex(loss.Boat) : null;
            if (loss.Frame == CoordFrame.Boat && boat == null) return false;
            Vector3 pos = boat != null ? boat.TransformPoint(loss.WirePos) : CoordSpace.RealToLocal(loss.WirePos);
            return (viewer - pos).sqrMagnitude <= ProjectionRestoreRadius * ProjectionRestoreRadius;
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
