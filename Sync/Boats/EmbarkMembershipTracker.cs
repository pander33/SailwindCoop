using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure spatial trigger membership tracker for <c>PlayerEmbarkerNew</c>.
    /// Vanilla Sailwind collapses overlapping embark zones into two single slots
    /// (<c>currentBoat</c> and <c>currentSmallCol</c>) and ignores <c>EmbarkColPlayer</c>
    /// exits, which leaves <c>currentBoat</c> stuck on a passing boat after sailing away.
    /// Tracking active triggers in MRU order lets ship-to-ship stepping work while two
    /// boats overlap, yet restores the remaining/embarked boat as soon as the neighbor leaves.
    /// </summary>
    internal sealed class EmbarkMembershipTracker<TTrigger, TBoat>
        where TTrigger : class
        where TBoat : class
    {
        private readonly struct Entry
        {
            public readonly TTrigger Trigger;
            public readonly TBoat Boat;

            public Entry(TTrigger trigger, TBoat boat)
            {
                Trigger = trigger;
                Boat = boat;
            }
        }

        private readonly List<Entry> _big = new List<Entry>(4);
        private readonly List<Entry> _small = new List<Entry>(4);
        private readonly Func<TTrigger, bool> _isTriggerAlive;
        private readonly Func<TBoat, bool> _isBoatAlive;

        public EmbarkMembershipTracker(
            Func<TTrigger, bool> isTriggerAlive = null,
            Func<TBoat, bool> isBoatAlive = null)
        {
            _isTriggerAlive = isTriggerAlive;
            _isBoatAlive = isBoatAlive;
        }

        public int BigCount => _big.Count;
        public int SmallCount => _small.Count;

        private bool TriggerAlive(TTrigger trigger) =>
            trigger != null && (_isTriggerAlive == null || _isTriggerAlive(trigger));

        private bool BoatAlive(TBoat boat) =>
            boat != null && (_isBoatAlive == null || _isBoatAlive(boat));

        private bool EntryAlive(Entry e) => TriggerAlive(e.Trigger) && BoatAlive(e.Boat);

        public void Clear()
        {
            _big.Clear();
            _small.Clear();
        }

        public void Enter(TTrigger trigger, TBoat boat, bool isSmall)
        {
            if (!TriggerAlive(trigger) || !BoatAlive(boat)) return;
            Upsert(_big, trigger, boat);
            if (isSmall) Upsert(_small, trigger, boat);
        }

        public bool Exit(TTrigger trigger, out TBoat exitedBoat, out bool wasSmall)
        {
            exitedBoat = null;
            wasSmall = false;
            if (trigger == null) return false;

            bool removedBig = RemoveTrigger(_big, trigger, out TBoat bigBoat);
            bool removedSmall = RemoveTrigger(_small, trigger, out TBoat smallBoat);
            exitedBoat = BoatAlive(bigBoat) ? bigBoat : (BoatAlive(smallBoat) ? smallBoat : null);
            wasSmall = removedSmall;
            return removedBig || removedSmall;
        }

        public bool ContainsBoat(TBoat boat)
        {
            if (!BoatAlive(boat)) return false;
            for (int i = _big.Count - 1; i >= 0; i--)
                if (EntryAlive(_big[i]) && ReferenceEquals(_big[i].Boat, boat))
                    return true;
            return false;
        }

        public bool ContainsSmallBoat(TBoat boat)
        {
            if (!BoatAlive(boat)) return false;
            for (int i = _small.Count - 1; i >= 0; i--)
                if (EntryAlive(_small[i]) && ReferenceEquals(_small[i].Boat, boat))
                    return true;
            return false;
        }

        public bool ContainsSmallTrigger(TTrigger trigger)
        {
            if (!TriggerAlive(trigger)) return false;
            for (int i = _small.Count - 1; i >= 0; i--)
                if (EntryAlive(_small[i]) && ReferenceEquals(_small[i].Trigger, trigger))
                    return true;
            return false;
        }

        public bool RemoveBoat(TBoat boat)
        {
            if (boat == null) return false;
            bool removed = false;
            for (int i = _big.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_big[i].Boat, boat) || !EntryAlive(_big[i]))
                {
                    _big.RemoveAt(i);
                    removed = true;
                }
            }
            for (int i = _small.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_small[i].Boat, boat) || !EntryAlive(_small[i]))
                {
                    _small.RemoveAt(i);
                    removed = true;
                }
            }
            return removed;
        }

        public bool Prune(Func<TTrigger, TBoat, bool> isValid)
        {
            if (isValid == null || (_big.Count == 0 && _small.Count == 0)) return false;
            bool removed = false;
            for (int i = _big.Count - 1; i >= 0; i--)
            {
                if (!EntryAlive(_big[i]) || !isValid(_big[i].Trigger, _big[i].Boat))
                {
                    _big.RemoveAt(i);
                    removed = true;
                }
            }
            for (int i = _small.Count - 1; i >= 0; i--)
            {
                if (!EntryAlive(_small[i]) || !isValid(_small[i].Trigger, _small[i].Boat))
                {
                    _small.RemoveAt(i);
                    removed = true;
                }
            }
            return removed;
        }

        /// <summary>
        /// Allocation-free prune overload taking caller state via value parameter so hot-path
        /// callers can pass a cached static delegate without capturing closures.
        /// </summary>
        public bool Prune<TState>(TState state, Func<TTrigger, TBoat, TState, bool> isValid)
        {
            if (isValid == null || (_big.Count == 0 && _small.Count == 0)) return false;
            bool removed = false;
            for (int i = _big.Count - 1; i >= 0; i--)
            {
                if (!EntryAlive(_big[i]) || !isValid(_big[i].Trigger, _big[i].Boat, state))
                {
                    _big.RemoveAt(i);
                    removed = true;
                }
            }
            for (int i = _small.Count - 1; i >= 0; i--)
            {
                if (!EntryAlive(_small[i]) || !isValid(_small[i].Trigger, _small[i].Boat, state))
                {
                    _small.RemoveAt(i);
                    removed = true;
                }
            }
            return removed;
        }

        /// <summary>
        /// Replaces tracked membership after a scripted teleport/sit frame switch so triggers
        /// from the previous boat or dock cannot linger.
        /// </summary>
        public void ReplaceWithSingle(TTrigger bigTrigger, TTrigger smallTrigger, TBoat boat)
        {
            Clear();
            if (!BoatAlive(boat)) return;
            if (TriggerAlive(bigTrigger)) Upsert(_big, bigTrigger, boat);
            if (TriggerAlive(smallTrigger))
            {
                Upsert(_big, smallTrigger, boat);
                Upsert(_small, smallTrigger, boat);
            }
        }

        /// <summary>
        /// Picks a remaining active <c>EmbarkCol</c> trigger, preferring one on
        /// <paramref name="preferredBoat"/> (usually <c>GameState.currentBoat</c>) and otherwise
        /// taking the most recently entered active <c>EmbarkCol</c>.
        /// </summary>
        public bool TryResolveSmall(TBoat preferredBoat, out TTrigger trigger, out TBoat boat)
        {
            if (BoatAlive(preferredBoat))
            {
                for (int i = _small.Count - 1; i >= 0; i--)
                {
                    if (EntryAlive(_small[i]) && ReferenceEquals(_small[i].Boat, preferredBoat))
                    {
                        trigger = _small[i].Trigger;
                        boat = _small[i].Boat;
                        return true;
                    }
                }
            }

            for (int i = _small.Count - 1; i >= 0; i--)
            {
                if (EntryAlive(_small[i]))
                {
                    trigger = _small[i].Trigger;
                    boat = _small[i].Boat;
                    return true;
                }
            }

            trigger = null;
            boat = null;
            return false;
        }

        /// <summary>
        /// Resolves which boat <c>PlayerEmbarkerNew.currentBoat</c> should target.
        /// Preserves <paramref name="currentTarget"/> while its trigger still actively contains
        /// the observer (so stepping from boat A to boat B works), and otherwise falls back to
        /// the most recently entered remaining active boat or <paramref name="embarkedBoat"/>.
        /// </summary>
        public bool TryResolveBoat(TBoat currentTarget, bool currentTargetStillActive, TBoat embarkedBoat, out TBoat resolvedBoat)
        {
            if (BoatAlive(currentTarget) && currentTargetStillActive)
            {
                resolvedBoat = currentTarget;
                return true;
            }

            for (int i = _big.Count - 1; i >= 0; i--)
            {
                if (EntryAlive(_big[i]))
                {
                    resolvedBoat = _big[i].Boat;
                    return true;
                }
            }

            if (BoatAlive(embarkedBoat))
            {
                resolvedBoat = embarkedBoat;
                return true;
            }

            resolvedBoat = null;
            return false;
        }

        public bool TryGetMostRecentTriggerForBoat(TBoat boat, out TTrigger trigger)
        {
            if (BoatAlive(boat))
            {
                for (int i = _big.Count - 1; i >= 0; i--)
                {
                    if (EntryAlive(_big[i]) && ReferenceEquals(_big[i].Boat, boat))
                    {
                        trigger = _big[i].Trigger;
                        return true;
                    }
                }
            }
            trigger = null;
            return false;
        }

        private static void Upsert(List<Entry> list, TTrigger trigger, TBoat boat)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(list[i].Trigger, trigger))
                    list.RemoveAt(i);
            }
            list.Add(new Entry(trigger, boat));
        }

        private static bool RemoveTrigger(List<Entry> list, TTrigger trigger, out TBoat boat)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(list[i].Trigger, trigger))
                {
                    boat = list[i].Boat;
                    list.RemoveAt(i);
                    return true;
                }
            }
            boat = null;
            return false;
        }
    }

    /// <summary>
    /// Pure policy rules for disembark filtering and clone-vessel evacuation.
    /// </summary>
    internal static class EmbarkStabilityPolicy
    {
        public const int WaterLayer = 4;
        public const int WalkColsLayer = 8;
        public const int PlayerLayer = 11;
        public const int HullPlayerColliderLayer = 12;
        public const int SmallItemsLayer = 18;
        public const int ShipItemSubcolliderLayer = 20;
        public const int SailShadowColLayer = 24;
        public const int DisabledItemLayer = 26;

        /// <summary>
        /// Returns true when a non-trigger collider touched by <c>observer embarker col</c>
        /// is a portable item, an <c>ItemRigidbody</c> physics proxy, a detached boat anchor,
        /// a boat/walkCol/sail-shadow/player/disabled collider missed by vanilla's parent-only
        /// checks, rather than walkable land/pier geometry, and therefore must not trigger
        /// vanilla <c>PlayerDisembark()</c>.
        /// </summary>
        public static bool ShouldSuppressSpuriousDisembark(
            bool isTrigger,
            int layer,
            bool isAnchor,
            bool isPickupableItem,
            bool isItemRigidbody,
            bool isBoatOrWalkColTagged = false,
            bool isUnderWalkColAncestor = false)
        {
            if (isTrigger) return false;
            if (layer == WalkColsLayer || layer == HullPlayerColliderLayer) return false;
            return isAnchor || isPickupableItem || isItemRigidbody ||
                   isBoatOrWalkColTagged || isUnderWalkColAncestor ||
                   layer == PlayerLayer ||
                   layer == SmallItemsLayer ||
                   layer == ShipItemSubcolliderLayer ||
                   layer == SailShadowColLayer ||
                   layer == DisabledItemLayer;
        }

        /// <summary>
        /// Distinguishes whether the local player is genuinely embarked on a vessel being torn
        /// down versus merely having a stale <c>PlayerEmbarkerNew.currentBoat</c> /
        /// <c>debugOutCurrentBoat</c> pointer to it while standing on another boat.
        /// </summary>
        public static bool ShouldEvacuateLocalPlayerFromVessel(
            bool forceDisembarkAll,
            bool controllerOnVessel,
            bool observerOnVessel,
            bool gameStateBoatOnVessel)
        {
            return forceDisembarkAll || controllerOnVessel || observerOnVessel || gameStateBoatOnVessel;
        }
    }
}
