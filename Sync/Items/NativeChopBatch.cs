using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Receiver transaction: no row is published before every prepared after-image and the one
    // authoritative source removal exist. A failed stage owns (and unwinds) only its own clones.
    internal static class NativeChopReplay
    {
        internal static TResult[] TryCommit<T, TResult>(int count, Func<int, T> create, Func<int, T, TResult> prepare,
            Func<T, TResult, bool> stillReady, Func<bool> consume, Action<T> discard, Action<Exception> report) where T : class where TResult : class
        {
            if (count < 1) return null;
            var staged = new T[count];
            var results = new TResult[count];
            bool committed = false;
            try
            {
                for (int i = 0; i < count; ++i)
                {
                    if ((staged[i] = create(i)) == null || (results[i] = prepare(i, staged[i])) == null) return null;
                }
                // A later clone's registration hook can invalidate an earlier candidate.
                for (int i = 0; i < count; ++i)
                    if (!stillReady(staged[i], results[i])) return null;
                committed = consume();
                return committed ? results : null;
            }
            catch (Exception ex) { report(ex); return null; }
            finally
            {
                if (!committed)
                    for (int i = count - 1; i >= 0; --i)
                        if (staged[i] != null)
                            try { discard(staged[i]); } catch (Exception ex) { report(ex); }
            }
        }
    }

    // Native Unregister removes the save row and reserved id but leaves its fields intact.
    // A provisional chop must therefore witness both live memberships, not just an id.
    internal static class NativeChopRegistration
    {
        internal static bool HasLiveRegistration<T>(T save, int id, List<T> rows, List<int> ids) where T : class
        {
            if (ReferenceEquals(save, null) || id <= 0 || rows == null || ids == null || !ids.Contains(id)) return false;
            foreach (var row in rows)
                if (ReferenceEquals(row, save)) return true;
            return false;
        }
    }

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

        internal bool LocalRemovalQueued { get; private set; }

        // Only the original native body calls this. Recheck the products after the
        // remaining DestroyItem prefixes ran; a cancelled prefix never reaches here.
        internal bool TryQueueLocalRemoval(Func<T, int> idOf, Action queue)
        {
            if (LocalRemovalQueued) return true;
            if (!AllAddressable(idOf)) return false;
            queue();
            LocalRemovalQueued = true;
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