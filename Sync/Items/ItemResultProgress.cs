using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal enum ItemResultSection { Identity, CreatedState, Changed, Hull, Rainbow, Weather, Consumed, RejectedCreation }
    internal enum ItemApplyStatus { Applied, Pending, Fault }

    internal enum ItemDisappearance { Unknown, RangeEviction, NativeDestruction, PrivateBelt, LocalCachePack }

    internal static class ItemDisappearancePolicy
    {
        // BoatLocalItems sets SaveablePrefab.parentObject to -2 when packing a boat's deck items
        // out of range (>1000 m) and -3 when caching items on sinking. ShipItem.ProcessSaveable
        // destroys -2 unconditionally, but only destroys -3 during (recovering || debugRecoveryFlag)
        // && eyesFullyClosed; surviving salvaged items in the water retain parentObject == -3 until
        // re-embarking and must still retire normally when eaten, sold, or consumed.
        internal static bool IsNativeCacheParent(int parentObject, bool sinkingPackWindow)
            => parentObject == -2 || (parentObject == -3 && sinkingPackWindow);

        internal static ItemDisappearance FromNativeDestroy(bool rangeEviction, bool rangeHookBound, bool gameplayRemoval)
            => FromNativeDestroy(rangeEviction, localCachePack: false, rangeHookBound, gameplayRemoval);

        internal static ItemDisappearance FromNativeDestroy(bool rangeEviction, bool localCachePack, bool rangeHookBound, bool gameplayRemoval)
            => localCachePack ? ItemDisappearance.LocalCachePack :
                rangeEviction ? ItemDisappearance.RangeEviction :
                rangeHookBound || gameplayRemoval ? ItemDisappearance.NativeDestruction : ItemDisappearance.Unknown;

        internal static bool RetiresSharedIdentity(bool leader, ItemDisappearance cause)
            => leader && (cause == ItemDisappearance.NativeDestruction || cause == ItemDisappearance.PrivateBelt);

        // A bubble leader must never publish a passive spawn or downgrade a boat-supported item
        // to CoordFrame.World for a vessel outside its simulated bubble (e.g. a Prewarming hull
        // whose BoatLocalItems unpacked at <=1000 m). A hull the server does not track (an unpurchased
        // showroom boat) can never join a bubble: items on it are ordinary shore items in World frame.
        internal static bool CanAuthorPassiveBoatSpawn(bool dedicatedActive, ushort supportBoat, ushort noBoat,
            bool simulatedBoat, bool knownVessel)
            => !dedicatedActive || supportBoat == noBoat || simulatedBoat || !knownVessel;

        // Letting go of an item must reach the server from any deck, otherwise it stays in the hand there.
        internal static bool HoldsForeignBoatPose(bool foreignBoat, bool hasSentPose, uint sentHolder)
            => foreignBoat && !(hasSentPose && sentHolder != 0);

        // Unparented WorldShore items (item.transform.parent == null) do not translate during
        // FloatingOriginManager.NewShift, while their itemRigidbody (child of _shifting world)
        // does. Once outOfRange suppresses ItemRigidbody.FixedUpdate's copy back to item.transform,
        // itemRigidbody remains the only origin-shifted world pose. A wall-mounted item (a lamp hook
        // itself) or a tool on a hook is no exception: in range vanilla also copies body -> visual.
        internal static bool ShouldUseShiftedWorldProxy(bool usePlayerFrame, bool held, bool sold,
            bool onBoat, bool hasVisualParent, bool proxyEnabled, bool proxyShiftedByOrigin, bool outOfRange,
            bool inBox, bool inSlot, bool inStove)
            => !usePlayerFrame && !held && sold && !onBoat && !hasVisualParent &&
               proxyEnabled && proxyShiftedByOrigin && outOfRange && !inBox && !inSlot && !inStove;

        // Packing a deck takes up to two frames: BoatLocalItems marks the item -2, then DestroyItem() runs
        // ExitBoat() and the object lives on, off the boat and unhooked, until the end of the frame.
        // Published then, a deck item would be stored as a loose shore item.
        internal static bool IsLeavingScene(bool destroying, int parentObject)
            => destroying || IsNativeCacheParent(parentObject, sinkingPackWindow: false);

        internal static bool SpawnNotOlder(uint revision, long tick, uint minimumRevision, long minimumTick)
            => revision > minimumRevision || (revision == minimumRevision && tick >= minimumTick);

        internal static bool CanHydrateColdShore(bool authoritative, bool liveCurrent, bool near, bool reserved)
            => authoritative && liveCurrent && near && !reserved;

        internal static bool ProjectionPoseInReach(bool validatedSpawn, bool spawnInReach, bool oldProjectionInReach)
            => validatedSpawn ? spawnInReach : oldProjectionInReach;
    }

    internal struct ItemMembershipReconcileRequest
    {
        private bool _queued;
        private float _nextAt;
        internal void Queue() => _queued = true;

        internal bool TakeWhenReady(float now, bool hasPending, bool canRequest)
        {
            if (!hasPending) _queued = false;
            if (!_queued || !canRequest || now < _nextAt) return false;
            _queued = false;
            _nextAt = now + 5f;
            return true;
        }
    }

    internal enum CrateRetryDecision { Discard, Reject, Apply }

    internal static class CrateRetryFence
    {
        internal static CrateRetryDecision Decide(bool subjectCurrent, bool actorCurrent,
            bool sourceUnchanged, float now, float deadline)
        {
            if (!subjectCurrent || !actorCurrent) return CrateRetryDecision.Discard;
            return !sourceUnchanged || now >= deadline ? CrateRetryDecision.Reject : CrateRetryDecision.Apply;
        }

        internal static bool RecordProjectionFault(ref int faults, bool faulted, int limit)
            => faulted && faults < limit && ++faults == limit;
    }
    internal sealed class ItemMembership<T> where T : class
    {
        private readonly HashSet<T> unfinished = new HashSet<T>();
        internal ItemApplyStatus Apply(T item, Func<bool> complete, Func<bool> ready, Action apply, Action<Exception> fault)
        {
            try
            {
                if (!unfinished.Contains(item) && complete()) return ItemApplyStatus.Applied;
                if (!ready()) return ItemApplyStatus.Pending;
                unfinished.Add(item);
                apply();
                if (!complete()) return ItemApplyStatus.Pending;
                unfinished.Remove(item);
                return ItemApplyStatus.Applied;
            }
            catch (Exception error) { fault(error); return ItemApplyStatus.Fault; }
        }
        internal void Clear() => unfinished.Clear();
    }

    internal static class ItemTargetReadiness
    {
        internal static bool Binding(bool required, bool component, bool addressed, bool target, bool slot)
            => !required || (component && (!addressed || (target && slot)));
    }
    internal static class ItemOperationWaiting
    {
        internal static void RemoveActor<T>(Dictionary<ulong, T> waiting, uint actor)
        {
            foreach (var key in new List<ulong>(waiting.Keys))
                if ((uint)(key >> 32) == actor) waiting.Remove(key);
        }
    }
    internal sealed class ItemResultProgress
    {
        private readonly HashSet<ulong> done = new HashSet<ulong>();
        internal bool Applying { get; private set; }
        internal bool Completed { get; private set; }
        internal bool Begin()
        {
            if (Applying || Completed) return false;
            Applying = true;
            return true;
        }
        internal bool TryApply(ItemResultSection section, int index, Func<bool> apply, Action<Exception> fault)
        {
            ulong key = ((ulong)section << 32) | (uint)index;
            if (done.Contains(key)) return true;
            try
            {
                if (!apply()) return false;
                done.Add(key);
                return true;
            }
            catch (Exception error) { fault(error); return false; }
        }
        internal void End(bool complete) { Applying = false; Completed = complete; }
    }
}
