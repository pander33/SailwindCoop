using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal sealed class ItemAuthoring<T> where T : class
    {
        private sealed class Request
        {
            internal T Item;
            internal int Prefab;
            internal int HostId;
            internal bool Sold;
            internal Guid TradeAuthor;
            internal bool DurableSale;
        }
        private readonly Dictionary<uint, Request> requests = new Dictionary<uint, Request>();
        internal bool Contains(T item)
        {
            foreach (var request in requests.Values)
                if (request.HostId == 0 && ReferenceEquals(request.Item, item)) return true;
            return false;
        }
        internal void Add(uint request, T item, int prefab, Guid tradeAuthor = default(Guid))
            => requests.Add(request, new Request { Item = item, Prefab = prefab, TradeAuthor = tradeAuthor });
        internal T Resolve(uint requester, uint localPlayer, uint request, int prefab, int hostId)
        {
            if (requester != localPlayer || request == 0 || !requests.TryGetValue(request, out var pending) ||
                pending.Prefab != prefab || (pending.HostId != 0 && pending.HostId != hostId)) return null;
            return pending.Item;
        }
        internal void Bind(uint request, int hostId) => requests[request].HostId = hostId;
        internal T Reject(uint request)
        {
            if (!requests.TryGetValue(request, out var pending) || pending.HostId != 0) return null;
            requests.Remove(request);
            return pending.Item;
        }

        internal bool HasPendingDurableSale(uint requester, uint localPlayer, uint request, int prefab, out Guid author)
        {
            author = Guid.Empty;
            if (requester != localPlayer || request == 0 || !requests.TryGetValue(request, out var pending) ||
                !pending.Sold || !pending.DurableSale || pending.Prefab != prefab || pending.TradeAuthor == Guid.Empty)
                return false;
            author = pending.TradeAuthor;
            return true;
        }

        internal void CancelSold(Guid author)
        {
            if (author == Guid.Empty) return;
            foreach (var request in requests.Values)
                if (request.TradeAuthor == author)
                {
                    request.Sold = false;
                    request.DurableSale = false;
                    return;
                }
        }
        internal bool MarkSoldBeforeBind(T item, int prefab)
            => MarkSoldBeforeBind(item, prefab, false, out _);

        internal bool MarkSoldBeforeBind(T item, int prefab, bool durable, out Guid author)
        {
            author = Guid.Empty;
            if (item == null) return false;
            foreach (var request in requests.Values)
            {
                if (request.HostId != 0 || request.Prefab != prefab || !ReferenceEquals(request.Item, item)) continue;
                if (request.Sold) return true;
                author = request.TradeAuthor;
                request.Sold = true;
                request.DurableSale = durable && author != Guid.Empty;
                return true;
            }
            return false;
        }

        internal bool TakeSoldBeforeBind(uint requester, uint localPlayer, uint request, int prefab, int hostId)
            => TakeSoldBeforeBind(requester, localPlayer, request, prefab, hostId, out _);

        internal bool TakeSoldBeforeBind(uint requester, uint localPlayer, uint request, int prefab, int hostId, out bool durableSale)
            => TakeSoldBeforeBind(requester, localPlayer, request, prefab, hostId, out durableSale, out _);

        internal bool TakeSoldBeforeBind(uint requester, uint localPlayer, uint request, int prefab, int hostId,
            out bool durableSale, out Guid author)
        {
            durableSale = false;
            author = Guid.Empty;
            if (requester != localPlayer || request == 0 || hostId <= 0 ||
                !requests.TryGetValue(request, out var pending) || !pending.Sold || pending.Prefab != prefab) return false;
            durableSale = pending.DurableSale;
            author = pending.TradeAuthor;
            return requests.Remove(request);
        }

        /// <summary>True while this request is held and its item still exists: a spawn naming it is
        /// that item's host copy and must wait for it rather than create a second one.</summary>
        internal bool Awaits(uint request, System.Func<T, bool> exists)
            => requests.TryGetValue(request, out var pending) && exists(pending.Item);
        /// <summary>Items still waiting for the leader's answer. Their requests are forgotten: this player
        /// leads now and publishes them itself. A request whose item was already sold is kept for its receipt.</summary>
        internal List<T> TakeUnanswered(System.Func<T, bool> mayPublish)
        {
            var items = new List<T>();
            var taken = new List<uint>();
            foreach (var pair in requests)
                if (pair.Value.HostId == 0 && !pair.Value.Sold && mayPublish(pair.Value.Item))
                {
                    items.Add(pair.Value.Item);
                    taken.Add(pair.Key);
                }
            foreach (uint request in taken) requests.Remove(request);
            return items;
        }
        internal void Clear() => requests.Clear();
        internal int Count => requests.Count;
        /// <summary>Drops the requests that already have a host id and whose item no longer exists:
        /// nothing can resolve to them again. A request still waiting for its id is kept.</summary>
        internal void Prune(System.Func<T, bool> exists)
        {
            List<uint> gone = null;
            foreach (var pair in requests)
                if (pair.Value.HostId != 0 && !exists(pair.Value.Item)) (gone ?? (gone = new List<uint>())).Add(pair.Key);
            if (gone != null) foreach (uint request in gone) requests.Remove(request);
        }
    }

    /// <summary>
    /// How long each host item has waited for a local counterpart. A wait that goes on is said once
    /// in the log, and from then on the item is retried once a second instead of every frame.
    /// </summary>
    internal sealed class SpawnWait
    {
        internal const float ReportAfter = 10f, SlowRetry = 1f;
        private sealed class Entry { internal float Since, Tried; internal bool Reported; }
        private readonly Dictionary<int, Entry> entries = new Dictionary<int, Entry>();
        /// <summary>True when the item is to be tried now. <paramref name="report"/> is true once per wait.</summary>
        internal bool Due(int id, float now, out bool report)
        {
            report = false;
            if (!entries.TryGetValue(id, out var entry)) { entries[id] = new Entry { Since = now, Tried = now }; return true; }
            if (now - entry.Since < ReportAfter) { entry.Tried = now; return true; }
            if (!entry.Reported) { entry.Reported = report = true; }
            if (now - entry.Tried < SlowRetry) return false;
            entry.Tried = now; return true;
        }
        internal void Remove(int id) => entries.Remove(id);
        internal void Clear() => entries.Clear();
        internal int Count => entries.Count;
    }

    internal static class ItemBaseline
    {
        internal static bool CanMatch(bool baselinePacket, bool baselineObject, bool shared, bool awaitingAuthor)
            => baselinePacket && baselineObject && !shared && !awaitingAuthor;
        internal static bool Ready(bool playing, bool loading, int count, float elapsed, float settle)
            => playing && !loading && count >= 0 && elapsed >= settle;
    }

    internal sealed class ItemSaveIdentity
    {
        private readonly Dictionary<int, int> prefabs = new Dictionary<int, int>();
        internal IEnumerable<KeyValuePair<int, int>> Entries => prefabs;
        internal void Add(int id, int prefab) => prefabs[id] = prefab;
        internal void Remove(int id) => prefabs.Remove(id);
        internal bool Contains(int id, int prefab) => prefabs.TryGetValue(id, out var saved) && saved == prefab;
        internal void Clear() => prefabs.Clear();
        internal int Count => prefabs.Count;
    }
}
