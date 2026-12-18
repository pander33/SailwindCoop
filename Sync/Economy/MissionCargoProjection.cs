using System;

namespace SailwindCoop.Sync
{
    // One authenticated crew journal. Membership constrains a bound slot even
    // when an old/delayed item update presents the same prefab and numeric slot.
    internal sealed class MissionCargoProjection
    {
        private uint[][] _exactItems;

        internal bool HasExactItems => _exactItems != null;

        internal void Clear() => _exactItems = null;

        internal void Update(Guid[] previous, Guid[] next, uint[][] exact)
        {
            if (next == null) return;
            if (exact != null)
            {
                _exactItems = (uint[][])exact.Clone();
                return;
            }
            // An older notice cannot resurrect cached members of a different
            // generation or erase known members of the unchanged generation.
            if (_exactItems != null)
                for (int i = 0; i < next.Length; i++)
                    if (next[i] != previous[i]) _exactItems[i] = null;
        }

        internal bool Permits(int slot, int itemId, Guid generation) =>
            generation == Guid.Empty || !HasExactItems || Has(slot, itemId);

        internal int ResolveSlot(int itemId, int advertisedSlot, bool hasAttribution, int savedSlot,
            bool local, bool legacySameCrew, Guid[] generations)
        {
            if (itemId <= 0) return -1;
            if (hasAttribution)
                return local && savedSlot >= 0 && savedSlot < generations.Length &&
                    Permits(savedSlot, itemId, generations[savedSlot]) ? savedSlot : -1;
            if (HasExactItems) return -1; // wait for authoritative ownership, never infer it
            // Only older servers' same-crew relays can use their legacy slot.
            // In particular, never infer from the Good prefab's serialized 0.
            return legacySameCrew && advertisedSlot >= 0 && advertisedSlot < generations.Length ? advertisedSlot : -1;
        }

        private bool Has(int slot, int itemId) =>
            itemId > 0 && _exactItems[slot] != null && Array.IndexOf(_exactItems[slot], (uint)itemId) >= 0;
    }
}
