using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal enum OrphanHandDecision : byte
    {
        /// <summary>Item is legitimately held, belted, in a pending transition, or owned elsewhere — clear strikes.</summary>
        Healthy = 0,
        /// <summary>Item is destroyed or now lives in a container/cart/stove/hook — prune stale _localHeld without sending Drop.</summary>
        PruneOnly = 1,
        /// <summary>Item appears orphaned this tick but has not reached the recovery threshold yet.</summary>
        Strike = 2,
        /// <summary>Item remained orphaned past the consecutive strike and elapsed-time thresholds — synthesize Drop.</summary>
        SynthesizeDrop = 3,
    }

    /// <summary>
    /// Pure, Unity-free decision policy for detecting locally-tracked hand items whose
    /// <c>GoPointer</c> hold was lost without a corresponding <c>ItemSync.NotifyDrop</c>
    /// (e.g. forced drops under <see cref="InteractionContext.Suppressed"/> or third-party mods).
    /// </summary>
    internal static class OrphanHandWatchdogPolicy
    {
        /// <summary>Consecutive pose ticks required before synthesizing a Drop recovery.</summary>
        internal const int StrikeThreshold = 3;

        /// <summary>Minimum cumulative elapsed seconds across consecutive strikes before recovery.</summary>
        internal const float MinOrphanSeconds = 0.18f;

        internal static bool CanRun(bool isConnectedSession, bool isPlaying, bool currentlyLoading, uint localNetId)
            => isConnectedSession && isPlaying && !currentlyLoading && localNetId != 0u;

        /// <summary>
        /// Decides whether a bubble-leader drop must hand the item back to vanilla kinematic physics
        /// (<c>SetPuppet(item, false, releaseToVanilla: true)</c>) instead of forcing
        /// <c>body.isKinematic = false</c> immediately. Prevents forced/recovery/unsafe-state drops
        /// from violating vanilla and WS1 kinematic safety guards.
        /// </summary>
        internal static bool ShouldReleaseLeaderDropToVanilla(
            bool forcedDrop,
            bool sold,
            bool nailed,
            bool attached,
            bool holdsSleepingCargo,
            bool playing,
            bool currentlyLoading,
            bool recovering,
            bool sleeping,
            bool inBed,
            bool inShipyard,
            float kinematicItemsTimer)
            => forcedDrop ||
               !sold || nailed || attached || holdsSleepingCargo ||
               !playing || currentlyLoading || recovering ||
               sleeping || inBed || inShipyard ||
               kinematicItemsTimer > 0f;

        internal static OrphanHandDecision ClassifyCandidate(
            bool itemDestroyed,
            bool isPointerHeld,
            bool hasHeldPointer,
            bool inPersonalInventory,
            bool isPendingTransition,
            bool pendingDrop,
            uint entryHolderNetId,
            uint localNetId,
            bool inContainerOrStove)
        {
            if (itemDestroyed)
                return OrphanHandDecision.PruneOnly;

            if (isPointerHeld || hasHeldPointer || inPersonalInventory)
                return OrphanHandDecision.Healthy;

            if (isPendingTransition)
                return OrphanHandDecision.Healthy;

            if (inContainerOrStove)
                return OrphanHandDecision.PruneOnly;

            if (pendingDrop || entryHolderNetId != localNetId)
                return OrphanHandDecision.Healthy;

            return OrphanHandDecision.Strike;
        }
    }

    /// <summary>
    /// Pure per-item strike tracker paired with <see cref="OrphanHandWatchdogPolicy"/>.
    /// Keeps zero Unity references so it can be exercised directly in RuntimeSmoke.
    /// </summary>
    internal sealed class OrphanHandWatchdog<TKey>
    {
        private struct StrikeState
        {
            public int Strikes;
            public float ElapsedSeconds;
            public int LastGeneration;
        }

        private readonly Dictionary<TKey, StrikeState> _tracked = new Dictionary<TKey, StrikeState>();
        private readonly List<TKey> _staleScratch = new List<TKey>();
        private int _generation;

        internal int TrackedCount => _tracked.Count;

        internal int GetStrikes(TKey key)
            => !ReferenceEquals(key, null) && _tracked.TryGetValue(key, out var state) ? state.Strikes : 0;

        internal void BeginSweep()
        {
            if (++_generation == 0) _generation = 1;
        }

        internal OrphanHandDecision Observe(
            TKey key,
            float dtSeconds,
            bool itemDestroyed,
            bool isPointerHeld,
            bool hasHeldPointer,
            bool inPersonalInventory,
            bool isPendingTransition,
            bool pendingDrop,
            uint entryHolderNetId,
            uint localNetId,
            bool inContainerOrStove)
        {
            var decision = OrphanHandWatchdogPolicy.ClassifyCandidate(
                itemDestroyed: itemDestroyed,
                isPointerHeld: isPointerHeld,
                hasHeldPointer: hasHeldPointer,
                inPersonalInventory: inPersonalInventory,
                isPendingTransition: isPendingTransition,
                pendingDrop: pendingDrop,
                entryHolderNetId: entryHolderNetId,
                localNetId: localNetId,
                inContainerOrStove: inContainerOrStove);

            if (decision == OrphanHandDecision.Healthy || decision == OrphanHandDecision.PruneOnly)
            {
                if (!ReferenceEquals(key, null)) _tracked.Remove(key);
                return decision;
            }

            if (ReferenceEquals(key, null))
                return OrphanHandDecision.PruneOnly;

            _tracked.TryGetValue(key, out var state);
            state.Strikes++;
            state.ElapsedSeconds += dtSeconds > 0f ? dtSeconds : 0f;
            state.LastGeneration = _generation;

            if (state.Strikes >= OrphanHandWatchdogPolicy.StrikeThreshold &&
                state.ElapsedSeconds >= OrphanHandWatchdogPolicy.MinOrphanSeconds)
            {
                _tracked.Remove(key);
                return OrphanHandDecision.SynthesizeDrop;
            }

            _tracked[key] = state;
            return OrphanHandDecision.Strike;
        }

        internal void EndSweep()
        {
            if (_tracked.Count == 0) return;
            _staleScratch.Clear();
            foreach (var kv in _tracked)
            {
                if (kv.Value.LastGeneration != _generation)
                    _staleScratch.Add(kv.Key);
            }
            for (int i = 0; i < _staleScratch.Count; i++)
                _tracked.Remove(_staleScratch[i]);
            _staleScratch.Clear();
        }

        internal void Forget(TKey key)
        {
            if (!ReferenceEquals(key, null))
                _tracked.Remove(key);
        }

        internal void Clear()
        {
            _tracked.Clear();
            _staleScratch.Clear();
            _generation = 0;
        }
    }

    public sealed partial class ItemSync
    {
        private readonly OrphanHandWatchdog<ShipItem> _orphanHandWatchdog = new OrphanHandWatchdog<ShipItem>();
        private readonly List<ShipItem> _orphanCandidates = new List<ShipItem>(4);
        private readonly List<ShipItem> _orphanPrune = new List<ShipItem>(4);
        private readonly List<ShipItem> _orphanRecover = new List<ShipItem>(4);
        private uint _orphanWatchdogLastNetId;
        private bool _orphanWatchdogLastLeader;

        internal void ClearOrphanHandWatchdog()
        {
            _orphanHandWatchdog.Clear();
            _orphanCandidates.Clear();
            _orphanPrune.Clear();
            _orphanRecover.Clear();
            _orphanWatchdogLastNetId = 0u;
            _orphanWatchdogLastLeader = false;
        }

        private void ForgetOrphanHandItem(ShipItem item)
        {
            _orphanHandWatchdog.Forget(item);
        }

        private void StepOrphanHandWatchdog(ShipItem currentPointerHeld, float dt)
        {
            uint myNetId = SessionGateway.LocalNetId();
            if (!OrphanHandWatchdogPolicy.CanRun(
                isConnectedSession: IsConnectedSession,
                isPlaying: GameState.playing,
                currentlyLoading: GameState.currentlyLoading,
                localNetId: myNetId))
            {
                if (_orphanHandWatchdog.TrackedCount > 0)
                    _orphanHandWatchdog.Clear();
                return;
            }

            bool isLeader = SessionGateway.IsBubbleLeader();
            if (_orphanWatchdogLastNetId != myNetId || _orphanWatchdogLastLeader != isLeader)
            {
                _orphanHandWatchdog.Clear();
                _orphanWatchdogLastNetId = myNetId;
                _orphanWatchdogLastLeader = isLeader;
            }

            _orphanCandidates.Clear();
            if (_localHeld.Count > 0)
            {
                foreach (var kv in _localHeld)
                {
                    if (kv.Value == myNetId)
                        _orphanCandidates.Add(kv.Key);
                }
            }

            // A promoted bubble leader or a demoted member whose Drop was lost can retain
            // HolderNetId == myNetId on an entry even when _localHeld no longer lists it.
            if (_heldEntries.Count > 0)
            {
                for (int i = 0; i < _heldEntries.Count; i++)
                {
                    var e = _heldEntries[i];
                    if (e != null && e.HolderNetId == myNetId && e.InventorySlot < 0 &&
                        e.Item != null && !_localHeld.ContainsKey(e.Item) &&
                        !_deferredRejectedDrops.ContainsKey(e.InstanceId))
                    {
                        _orphanCandidates.Add(e.Item);
                    }
                }
            }

            if (_orphanCandidates.Count == 0)
            {
                if (_orphanHandWatchdog.TrackedCount > 0)
                    _orphanHandWatchdog.Clear();
                return;
            }

            _orphanPrune.Clear();
            _orphanRecover.Clear();
            _orphanHandWatchdog.BeginSweep();

            for (int i = 0; i < _orphanCandidates.Count; i++)
            {
                var item = _orphanCandidates[i];
                if (item == null)
                {
                    var destroyedDecision = _orphanHandWatchdog.Observe(
                        key: item,
                        dtSeconds: dt,
                        itemDestroyed: true,
                        isPointerHeld: false,
                        hasHeldPointer: false,
                        inPersonalInventory: false,
                        isPendingTransition: false,
                        pendingDrop: false,
                        entryHolderNetId: 0u,
                        localNetId: myNetId,
                        inContainerOrStove: false);
                    if (destroyedDecision == OrphanHandDecision.PruneOnly)
                        _orphanPrune.Add(item);
                    continue;
                }

                bool hasEntry = _byItem.TryGetValue(item, out var e) && IsCurrentItemEntry(e);
                bool isPointerHeld = ReferenceEquals(item, currentPointerHeld);
                bool hasHeldPointer = item.held != null;
                bool inPersonalInventory = !isPointerHeld && !hasHeldPointer && InPersonalInventory(item);
                bool isPendingTransition =
                    !hasEntry ||
                    e.Gate.Pending || e.PendingDropHandover ||
                    _deferredRejectedDrops.ContainsKey(e.InstanceId) ||
                    (_pendingPickupReassert.TryGetValue(item, out var pickupBoat) && DeckAuthorityHeld(pickupBoat)) ||
                    IsBeltProjectionPending(e.InstanceId) ||
                    _pendingBeltWithdrawals.Contains(item) ||
                    ReferenceEquals(_pendingHeldItem, item) ||
                    _localClaimed.Contains(e.InstanceId) ||
                    _pendingClientItems.Contains(item);

                bool inContainerOrStove = false;
                if (hasEntry && !isPointerHeld && !hasHeldPointer && !inPersonalInventory && !isPendingTransition)
                {
                    ResolveComponents(e);
                    var irb = item.itemRigidbodyC;
                    inContainerOrStove =
                        CrateIdOf(e) > 0 ||
                        CargoPortOf(item) >= 0 ||
                        InStove(e) ||
                        (irb != null && (irb.GetCurrentBox() != null || irb.GetCurrentInventorySlot() != null || irb.inStove)) ||
                        IsHanging(item) ||
                        HangingHammocksCompat.IsHung(item) ||
                        HooksHangMoreCompat.IsAttached(item);
                }

                var decision = _orphanHandWatchdog.Observe(
                    key: item,
                    dtSeconds: dt,
                    itemDestroyed: false,
                    isPointerHeld: isPointerHeld,
                    hasHeldPointer: hasHeldPointer,
                    inPersonalInventory: inPersonalInventory,
                    isPendingTransition: isPendingTransition,
                    pendingDrop: hasEntry && e.PendingDrop,
                    entryHolderNetId: hasEntry ? e.HolderNetId : 0u,
                    localNetId: myNetId,
                    inContainerOrStove: inContainerOrStove);

                if (decision == OrphanHandDecision.PruneOnly)
                    _orphanPrune.Add(item);
                else if (decision == OrphanHandDecision.SynthesizeDrop)
                    _orphanRecover.Add(item);
            }

            _orphanHandWatchdog.EndSweep();
            _orphanCandidates.Clear();

            for (int i = 0; i < _orphanPrune.Count; i++)
            {
                var pruned = _orphanPrune[i];
                if (!ReferenceEquals(pruned, null) &&
                    _localHeld.TryGetValue(pruned, out uint trackedHolder) &&
                    trackedHolder == myNetId)
                {
                    _localHeld.Remove(pruned);
                }
                if (isLeader && pruned != null && _byItem.TryGetValue(pruned, out var pe) &&
                    IsCurrentItemEntry(pe) && pe.HolderNetId == myNetId && pe.InventorySlot < 0)
                {
                    SetHolder(pe, 0u);
                }
            }
            _orphanPrune.Clear();

            for (int i = 0; i < _orphanRecover.Count; i++)
            {
                var item = _orphanRecover[i];
                if (item == null) continue;
                int instanceId = _byItem.TryGetValue(item, out var re) ? re.InstanceId : InstanceIdOf(item);
                Plugin.Logger.LogWarning("[ItemSync] Orphaned local hand item #" + instanceId + " '" + item.name + "' — synthesizing Drop recovery");
                NotifyForcedLocalDrop(null, item);
            }
            _orphanRecover.Clear();
        }
    }
}
