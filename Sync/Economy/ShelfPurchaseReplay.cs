using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal sealed class ShelfPurchaseReplay
    {
        internal const float PositionTolerance = NativeShelfGeometry.LegacyShelfPositionTolerance;
        private readonly List<Entry> _entries = new List<Entry>();

        private struct Entry
        {
            public int PrefabIndex;
            public Vector3 Pos;
            public double ExpiresAt;
        }

        private readonly bool _keepEarliest;

        public ShelfPurchaseReplay(bool keepEarliest = false) => _keepEarliest = keepEarliest;

        public bool HasEntries => _entries.Count != 0;

        public int Record(ShopTakenMsg message, float now)
        {
            int remaining = Math.Min(ShopTakenMsg.RespawnMs, message.RemainingMs);
            if (remaining <= 0) return 0;
            double expiresAt = now + remaining / 1000d;
            int index = Find(message.PrefabIndex, message.Pos, now);
            if (index >= 0)
            {
                var existing = _entries[index];
                existing.ExpiresAt = _keepEarliest ? Math.Min(existing.ExpiresAt, expiresAt) : Math.Max(existing.ExpiresAt, expiresAt);
                _entries[index] = existing;
                return RemainingMilliseconds(existing, now);
            }
            if (_entries.Count >= 256) _entries.RemoveAt(0);
            _entries.Add(new Entry { PrefabIndex = message.PrefabIndex, Pos = message.Pos, ExpiresAt = expiresAt });
            return remaining;
        }

        public float RemainingSeconds(int prefabIndex, Vector3 pos, float now)
        {
            int index = Find(prefabIndex, pos, now);
            return index < 0 ? 0f : (float)(_entries[index].ExpiresAt - now);
        }

        // Snapshot the remaining duration, never the original purchase or an absolute
        // Unity timestamp (the joining client has a different time origin).
        public IEnumerable<ShopTakenMsg> Pending(float now)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                if (entry.ExpiresAt <= now)
                {
                    _entries.RemoveAt(i);
                    continue;
                }
                yield return new ShopTakenMsg
                {
                    PrefabIndex = entry.PrefabIndex, Pos = entry.Pos,
                    RemainingMs = RemainingMilliseconds(entry, now)
                };
            }
        }

        private static int RemainingMilliseconds(Entry entry, float now) =>
            (int)Math.Min(ShopTakenMsg.RespawnMs, Math.Ceiling((entry.ExpiresAt - now) * 1000d));

        private int Find(int prefabIndex, Vector3 pos, float now)
        {
            int best = -1;
            float bestDistance = PositionTolerance * PositionTolerance;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                if (entry.ExpiresAt <= now)
                {
                    _entries.RemoveAt(i);
                    if (best > i) best--;
                    continue;
                }
                if (entry.PrefabIndex != prefabIndex) continue;
                if (SessionGateway.SupportsShelfReservations && prefabIndex < 390 &&
                    !NativeShelfGeometry.Same(entry.Pos, pos)) continue;
                float distance = (entry.Pos - pos).sqrMagnitude;
                if (!(distance < bestDistance)) continue;
                best = i;
                bestDistance = distance;
            }
            return best;
        }

        public void Clear() => _entries.Clear();
    }
}
