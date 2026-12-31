using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal enum BeltRepairAction { Wait, Superseded, Insert, FinishNative, BindPointer, Complete }

    internal enum RemoteActorDepartureAction : byte
    {
        ParkBelt = 0,
        ParkHand = 1,
        ReleaseToWorld = 2,
    }

    internal static class DedicatedItemPolicy
    {
        // Leaving a bubble in Dedicated/Embedded mode is a visibility change, not proof of a
        // drop or disconnect: the holder may still carry the item in another bubble. Only park
        // the local replica until the server confirms a free release or replays the hand.
        internal static RemoteActorDepartureAction ClassifyRemoteActorDeparture(bool dedicatedActive, int inventorySlot)
        {
            if (!dedicatedActive) return RemoteActorDepartureAction.ReleaseToWorld;
            return inventorySlot >= 0 ? RemoteActorDepartureAction.ParkBelt : RemoteActorDepartureAction.ParkHand;
        }

        // A manifest can describe an existing item but cannot create its server row.
        // Only replay a blocked first publication for the same object on the same deck.
        internal static bool MayResumeDeckSpawn(ClientItemLedger ledger, int id, object original, object current,
            ushort boat, ushort currentBoat, bool simulatesBoat) =>
            id > 0 && original != null && ReferenceEquals(original, current) &&
            boat != 0 && boat != ushort.MaxValue && boat == currentBoat && simulatesBoat &&
            ledger != null && !ledger.TryGet((uint)id, out _);

        // Resolve the outermost enclosing crate so a child's deck-authority boat matches
        // its parent crate even when the child itself has no currentActualBoat.
        internal static T ResolveCrateRoot<T>(T item, System.Func<T, int> crateIdOf, System.Func<int, T> lookupById, int maxDepth = 8)
            where T : class
        {
            var current = item;
            for (int depth = 0; depth < maxDepth && current != null; depth++)
            {
                int crateId = crateIdOf(current);
                if (crateId <= 0) break;
                var parent = lookupById(crateId);
                if (parent == null || ReferenceEquals(parent, current)) break;
                current = parent;
            }
            return current;
        }

        internal static void RetainOwnHandTracking<T>(Dictionary<T, uint> hands, uint local, List<T> scratch)
        {
            scratch.Clear();
            foreach (var hand in hands)
                if (hand.Value != local) scratch.Add(hand.Key);
            foreach (var other in scratch) hands.Remove(other);
            scratch.Clear();
        }

        // A replay starts or advances remote hand playback, but it does not
        // change who holds the item or rewind a stream already ahead of it.
        internal static bool MaySeedRemoteHand(uint holder, int slot, long? bufferedTick, uint source, long sourceTick) =>
            holder != 0 && holder == source && slot < 0 && AdvancesRemoteHandSample(bufferedTick, sourceTick);

        private static bool AdvancesRemoteHandSample(long? bufferedTick, long sourceTick) =>
            !bufferedTick.HasValue || bufferedTick.Value < sourceTick;

        // Only a replay of the same hand revision can be discarded before state
        // admission. A new revision/holder must still reach normal admission.
        internal static bool IsDuplicateLeaderHandSnapshot(uint revision, uint holder, long? bufferedTick,
            uint sourceRevision, uint source, long sourceTick) =>
            revision == sourceRevision && holder == source && !AdvancesRemoteHandSample(bufferedTick, sourceTick);

        internal static BeltRepairAction BeltRepair(object item, object occupant, object target,
            object physical, bool nativeComplete)
        {
            if (physical != null && !ReferenceEquals(physical, target)) return BeltRepairAction.Superseded;
            if (item == null || target == null || (occupant != null && !ReferenceEquals(occupant, item)))
                return BeltRepairAction.Wait;
            if (physical == null) return BeltRepairAction.Insert;
            if (!nativeComplete) return BeltRepairAction.FinishNative;
            return occupant == null ? BeltRepairAction.BindPointer : BeltRepairAction.Complete;
        }

        // Native joints and cooking slots can impose their own rotation.
        internal static bool DeckPositionMatches(float distanceSq)
            => distanceSq >= 0f && distanceSq <= 0.035f * 0.035f;

        // Absolute quaternion dot accepts equivalent q and -q.
        internal static bool WallProxyAligned(float distanceSq, float rotationDot)
            => DeckPositionMatches(distanceSq) &&
               System.Math.Abs(rotationDot) >= 0.999f && System.Math.Abs(rotationDot) <= 1.001f;

        // A cold restore has no ItemStateMsg. A revision copied into a live entry by
        // deck reconciliation alone cannot establish the original placement.
        internal static bool ColdDeckBaseline(ClientItemLedger ledger, ushort boat, uint id, uint revision)
            => boat != 0 && boat != ushort.MaxValue && revision != 0 && ledger != null &&
               ledger.TryGet(id, out var saved) && saved.IsBaseline && !saved.IsTombstone &&
               saved.BoatIndex == boat && saved.ParentItemId == 0 && saved.Revision == revision;

        internal static bool WallContactMatches(float distanceSq, float normalDot)
            => distanceSq >= 0f && distanceSq <= 0.035f * 0.035f &&
               normalDot >= 0.985f && normalDot <= 1.001f;

        internal static bool CanControlUnassigned(bool dedicated) => !dedicated;

        // A ready follower cannot author native contents from a private, provisional,
        // evicted or replacement crate. Forward only the exact known shared instance.
        internal static bool CanRequestUnseal(bool baselineReady, bool knownHostId, object crate, object registeredCrate,
            int id, int prefab) => baselineReady && knownHostId && crate != null &&
                ReferenceEquals(crate, registeredCrate) && id > 0 && prefab > 0;

        internal static bool Superseded(ClientItemLedger ledger, uint id, uint revision, uint tracked)
            => (ledger != null && ledger.TryGet(id, out var state) &&
                (state.IsTombstone || state.Revision > revision)) || tracked > System.Math.Max(1u, revision);

        // A live object is not proof that its authoritative spatial parent has
        // loaded. Retry only the exact frozen instance, never an id reused by a
        // replacement, an accepted live state or an intervening local pickup.
        internal static bool MayRetryPlacement(object expected, object current, int prefab, int currentPrefab,
            bool claimed, bool acceptedState)
            => expected != null && ReferenceEquals(expected, current) && prefab == currentPrefab &&
               !claimed && !acceptedState;

        // A retransmission of an already saved revision can supply missing
        // dependencies, but cannot change that revision's placement identity.
        internal static bool MatchesDeferredPlacement(uint saved, uint incoming, int savedCrate, int savedCarrier,
            int incomingCrate, int incomingCarrier, bool compatibleAnchor)
            => incoming > saved || (incoming == saved && compatibleAnchor &&
                savedCrate == incomingCrate && savedCarrier == incomingCarrier);

        // BoatLocalItems owns only the rows actually present in its native cache.
        // Reserve an absent id once for this manifest (including duplicate rows).
        internal static bool ReserveColdDeckSpawn(HashSet<int> represented, int id, bool live, bool unavailable)
            => id > 0 && !live && !unavailable && represented.Add(id);

        // Dedicated WalletState is not correlated with the trade GUID. Even an optimistic
        // same-session balance may already have been replaced by the server snapshot.
        internal static bool CanReverseRejectedCargoWallet(bool dedicated, bool knownPersonalDelta)
            => !dedicated && knownPersonalDelta;

        // Preserve the full profile record without resubmitting an already applied trade
        // to the next leader. Only P2P receives a subsequent local save acknowledgement.
        internal static bool StageForReconciliation<T>(bool dedicated, List<T> pending, List<T> review, T trade)
        {
            if (!dedicated || !pending.Remove(trade)) return false;
            review.Add(trade);
            return true;
        }
    }

    // One slot per instance, round-robin: an unloaded island cannot starve loaded roots.
    // The per-tick scan is bounded even when no object is ready. Merely waiting for an
    // island is not a failed spawn and must not expire a record during a long voyage.
    internal sealed class DeferredBootstrapSpawns<T>
    {
        // The source format bounds distinct IDs. Allocate only for rows actually deferred.
        internal int Capacity;
        internal void SetCapacity(int capacity)
        {
            if (capacity <= 0) throw new System.ArgumentOutOfRangeException(nameof(capacity));
            if (_byId.Count > capacity) Clear(); // a smaller connection must not inherit the previous larger cut
            Capacity = capacity;
        }
        internal DeferredBootstrapSpawns(int capacity)
        {
            if (capacity <= 0) throw new System.ArgumentOutOfRangeException(nameof(capacity));
            Capacity = capacity;
        }
        internal const int ScanBudget = 64;
        internal const int SpawnBudget = 16;
        internal const int MaxAttempts = 8;
        private readonly LinkedList<int> _order = new LinkedList<int>();
        private readonly Dictionary<int, Entry> _byId = new Dictionary<int, Entry>();

        private sealed class Entry
        {
            internal LinkedListNode<int> Node;
            internal T Value;
            internal int Attempts;
        }

        internal int Count => _byId.Count;
        internal bool ContainsKey(int id) => _byId.ContainsKey(id);
        internal bool TryGetValue(int id, out T value) => TryGet(id, out value);

        internal bool Enqueue(int id, T value)
        {
            if (!_byId.TryGetValue(id, out var entry))
            {
                if (_byId.Count >= Capacity) return false;
                entry = new Entry { Node = _order.AddLast(id) };
                _byId.Add(id, entry);
            }
            entry.Value = value;
            entry.Attempts = 0;
            return true;
        }

        internal bool TryGet(int id, out T value)
        {
            if (_byId.TryGetValue(id, out var entry))
            {
                value = entry.Value;
                return true;
            }
            value = default;
            return false;
        }

        internal int Rotate(out T value)
        {
            var node = _order.First;
            _order.RemoveFirst();
            _order.AddLast(node);
            value = _byId[node.Value].Value;
            return node.Value;
        }

        internal bool BeginAttempt(int id)
        {
            if (!_byId.TryGetValue(id, out var entry)) return false;
            if (++entry.Attempts <= MaxAttempts) return true;
            Remove(id);
            return false;
        }

        internal void Remove(int id)
        {
            if (!_byId.TryGetValue(id, out var entry)) return;
            _order.Remove(entry.Node);
            _byId.Remove(id);
        }

        internal void Clear()
        {
            _order.Clear();
            _byId.Clear();
        }
    }
}
