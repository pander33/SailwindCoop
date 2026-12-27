using System;
using SailwindCoop.Net;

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

        // Presentation must use both a real local ownership row and the current
        // authenticated journal, not a serialized prefab slot or recycled slot.
        internal bool CanPresentMission(int itemId, int prefab, int nativeSlot, bool known, int savedSlot,
            bool local, bool publicCargo, bool canonical, Guid[] generations, MissionEntry[] journal, out MissionEntry accepted)
        {
            accepted = default;
            if (!known || !local || itemId <= 0 || nativeSlot < 0 || generations == null || nativeSlot >= generations.Length ||
                nativeSlot != savedSlot || journal == null) return false;
            if (canonical && generations[nativeSlot] != Guid.Empty && !HasExactItems) return false;
            // Imported ownerless Public cargo is not evidence that this crew owns
            // a reused native journal slot. Only exact canonical membership can
            // prove that relation; ordinary gameplay maintains its legacy policy.
            if (publicCargo && (!canonical || generations[nativeSlot] == Guid.Empty || !HasExactItems)) return false;
            if (ResolveSlot(itemId, -1, known, savedSlot, local, false, generations) != nativeSlot) return false;
            foreach (var row in journal)
            {
                if (row.MissionIndex != nativeSlot) continue;
                if (row.GoodPrefabIndex != prefab || row.GoodCount <= 0 || row.DeliveredGoods >= row.GoodCount)
                    return false;
                accepted = row;
                return true;
            }
            return false;
        }

        private bool Has(int slot, int itemId) =>
            itemId > 0 && _exactItems[slot] != null && Array.IndexOf(_exactItems[slot], (uint)itemId) >= 0;
    }
}
