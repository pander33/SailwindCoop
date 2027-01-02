using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // A vendor's per-sail source field may point directly at a shared renderer material.
    // Only the exact owning sail may mutate that reference. If the source is also the
    // currently worn base (paint still pending), both references must follow the copy;
    // an already baked canvas must remain installed for the vendor's repaint.
    internal static class SailColorSourceOwnership
    {
        internal static T ResolveWritable<T>(T source, T worn, bool ownsSource, Func<T, T> copy, out T nextWorn)
            where T : class
        {
            T writable = ownsSource ? source : copy(source);
            nextWorn = EqualityComparer<T>.Default.Equals(worn, source) ? writable : worn;
            return writable;
        }
    }
}
