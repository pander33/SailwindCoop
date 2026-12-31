using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Each suppressed trigger stays eligible until its own exit. Check geometry
    // again when leaving the current hull rather than trusting old overlap.
    internal sealed class ItemEmbarkNeighbors<T> where T : class
    {
        private readonly List<T> _active = new List<T>(2);

        internal void Remember(T candidate)
        {
            _active.Remove(candidate);
            _active.Add(candidate);
        }

        internal void Forget(T candidate) => _active.Remove(candidate);

        internal T FindOverlap(Predicate<T> overlaps)
        {
            for (int i = _active.Count - 1; i >= 0; i--)
                if (overlaps(_active[i])) return _active[i];
            return null;
        }
    }

    // Rank the whole hull before requiring overlap. A point inside only the player
    // volume is outside the item deck, even if the player volume was enumerated first.
    internal static class ItemEmbarkPolicy
    {
        internal enum Volume { Invalid, Player, Modded, Item }
        internal enum Action { Vanilla, Ignore, KeepOwn, Transfer, Leave }

        internal static Volume Rank(bool hasWalk, bool itemTag, bool playerTag) =>
            !hasWalk ? Volume.Invalid : itemTag ? Volume.Item : playerTag ? Volume.Player : Volume.Modded;

        internal static bool Prefer(Volume rank, bool contains, bool direct, Volume best, bool overlaps, bool bestDirect)
        {
            if (rank == Volume.Invalid) return false;
            if (rank != best) return rank > best;
            if (contains != overlaps) return contains;
            return direct && !bestDirect;
        }

        internal static Action Enter(bool valid, bool foreign, bool held, bool insideOwn, bool shifting)
        {
            if (!valid) return Action.Ignore;
            return foreign && !held && (insideOwn || shifting) ? Action.KeepOwn : Action.Vanilla;
        }

        internal static bool ShouldResolveExit(bool valid, bool matchesStayed, bool own)
            => valid && (own || matchesStayed);

        // A held item may deliberately target the next boat before leaving the first.
        // A loose item gets that target only once it has actually cleared its own deck.
        internal static Action Resolve(bool held, bool targetingForeign, bool insideOwn, bool shifting,
            bool insideNeighbor)
        {
            if (held && targetingForeign) return Action.Vanilla;
            if (insideOwn || shifting) return Action.KeepOwn;
            return insideNeighbor ? Action.Transfer : Action.Leave;
        }
    }
}
