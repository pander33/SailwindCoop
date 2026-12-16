using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal static class DedicatedItemPolicy
    {
        internal static bool CanControlUnassigned(bool dedicated, bool legacyControl)
            => !dedicated && legacyControl;

        internal static bool Superseded(ClientItemLedger ledger, uint id, uint revision, uint tracked)
            => (ledger != null && ledger.TryGet(id, out var state) &&
                (state.IsTombstone || state.Revision > revision)) || tracked > System.Math.Max(1u, revision);

        // Dedicated WalletState is not correlated with the trade GUID. Even an optimistic
        // same-session balance may already have been replaced by the server snapshot.
        internal static bool CanReverseRejectedCargoWallet(bool dedicated, bool knownPersonalDelta)
            => !dedicated && knownPersonalDelta;

        // A leader's in-memory trade journal is not a Dedicated persistence acknowledgement.
        internal static bool AwaitingPersistence(bool dedicated, bool pendingWorldWrite)
            => dedicated || pendingWorldWrite;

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
        internal const int Capacity = 4096;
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
