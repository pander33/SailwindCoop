using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Secondary embark frames are local geometry, not independent WorldServer vessels.
    // Reserve all roots before allocating frames in registry order. Skip even unloaded
    // clone roots so a distant manifest can never resolve to a local secondary hull.
    internal sealed class BoatHullIds
    {
        private readonly HashSet<ushort> _used = new HashSet<ushort>();
        private int _next = ushort.MaxValue - 1;

        internal void ReserveRoot(int scene)
        {
            if (scene >= 0 && scene < ushort.MaxValue) _used.Add((ushort)scene);
        }

        internal ushort AllocateSecondary(int scene, int sub, bool clone)
        {
            // Keep the usual clone-local frame IDs. Do not spill into the next root.
            if (clone && sub < BoatSlots.Stride && scene + sub < ushort.MaxValue &&
                _used.Add((ushort)(scene + sub)))
                return (ushort)(scene + sub);

            while (_next >= BoatSlots.CloneStart)
            {
                ushort id = (ushort)_next--;
                if ((id - BoatSlots.CloneStart) % BoatSlots.Stride != 0 && _used.Add(id))
                    return id;
            }
            return ushort.MaxValue;
        }
    }
}
