using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal enum ItemResultSection { Identity, CreatedState, Changed, Hull, Rainbow, Weather, Consumed, RejectedCreation }
    internal enum ItemApplyStatus { Applied, Pending, Fault }

    internal enum ItemDisappearance { Unknown, RangeEviction, NativeDestruction, PrivateBelt }

    internal static class ItemDisappearancePolicy
    {
        internal static ItemDisappearance FromNativeDestroy(bool rangeEviction, bool rangeHookBound, bool gameplayRemoval)
            => rangeEviction ? ItemDisappearance.RangeEviction :
                rangeHookBound || gameplayRemoval ? ItemDisappearance.NativeDestruction : ItemDisappearance.Unknown;

        internal static bool RetiresSharedIdentity(bool leader, ItemDisappearance cause)
            => leader && (cause == ItemDisappearance.NativeDestruction || cause == ItemDisappearance.PrivateBelt);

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
