using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal sealed class NativeChopBatch<T>
    {
        internal readonly List<T> Products = new List<T>();
        internal void Track(T product) => Products.Add(product);
        internal bool AllAddressable(Func<T, int> idOf)
        {
            if (Products.Count == 0) return false;
            var ids = new HashSet<int>();
            foreach (var product in Products)
            {
                // A third-party component can throw while its clone is initializing. The
                // generic Harmony prefix fails open on exceptions; this destructive cut must not.
                int id;
                try { id = idOf(product); } catch (Exception) { return false; }
                if (id <= 0 || !ids.Add(id)) return false;
            }
            return true;
        }

        // A hook can throw after Instantiate but before DestroyItem. The scope finalizer
        // still runs: a list of products alone is not a successful conversion.
        internal bool CanPublish(bool sourceConsumed, Action<T> discard)
        {
            if (sourceConsumed) return true;
            foreach (var product in Products) discard(product);
            return false;
        }
    }
}