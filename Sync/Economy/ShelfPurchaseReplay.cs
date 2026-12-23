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

        public void Record(ShopTakenMsg message, float now)
        {
            int remaining = Math.Min(ShopTakenMsg.RespawnMs, message.RemainingMs);
            if (remaining <= 0) return;
            double expiresAt = now + remaining / 1000d;
            int index = Find(message.PrefabIndex, message.Pos, now);
            if (index >= 0)
            {
                var existing = _entries[index];
                existing.ExpiresAt = _keepEarliest ? Math.Min(existing.ExpiresAt, expiresAt) : Math.Max(existing.ExpiresAt, expiresAt);
                _entries[index] = existing;
                return;
            }
            if (_entries.Count >= 256) _entries.RemoveAt(0);
            _entries.Add(new Entry { PrefabIndex = message.PrefabIndex, Pos = message.Pos, ExpiresAt = expiresAt });
        }

        public float RemainingSeconds(int prefabIndex, Vector3 pos, float now)
        {
            int index = Find(prefabIndex, pos, now);
            return index < 0 ? 0f : (float)(_entries[index].ExpiresAt - now);
        }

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
