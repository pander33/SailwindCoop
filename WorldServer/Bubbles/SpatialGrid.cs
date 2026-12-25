using System;
using System.Collections.Generic;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// 2000 m spatial hash over real-space (X, Z) coordinates for O(N) cluster candidate pruning.
    /// Grid cells never act as authority boundaries.
    /// </summary>
    public sealed class SpatialGrid
    {
        public const float DefaultCellSize = 2000f;

        private struct Entry
        {
            public int Index;
            public int CellX;
            public int CellZ;
        }

        private readonly float _cellSize;
        private readonly float _invCellSize;
        private readonly Dictionary<long, List<int>> _cells = new Dictionary<long, List<int>>();
        // Reuse storage by insertion order. Only the current step needs a coordinate index.
        private readonly List<List<int>> _buckets = new List<List<int>>();
        private readonly List<Entry> _entries = new List<Entry>();

        public SpatialGrid(float cellSizeMeters = DefaultCellSize)
        {
            _cellSize = cellSizeMeters > 1f ? cellSizeMeters : DefaultCellSize;
            _invCellSize = 1f / _cellSize;
        }

        public float CellSize => _cellSize;

        public void Clear()
        {
            _cells.Clear();
            _entries.Clear();
        }

        public void Add(int itemIndex, float realX, float realZ)
        {
            int cx = FloorToCell(realX * _invCellSize);
            int cz = FloorToCell(realZ * _invCellSize);
            long key = PackCellKey(cx, cz);

            if (!_cells.TryGetValue(key, out List<int> bucket))
            {
                int slot = _cells.Count;
                if (slot == _buckets.Count) _buckets.Add(new List<int>(4));
                bucket = _buckets[slot];
                bucket.Clear();
                _cells[key] = bucket;
            }
            bucket.Add(itemIndex);
            _entries.Add(new Entry { Index = itemIndex, CellX = cx, CellZ = cz });
        }

        public void ForEachNeighborCandidatePair(Action<int, int> onPair)
        {
            if (onPair == null) return;

            for (int e = 0; e < _entries.Count; e++)
            {
                Entry entry = _entries[e];
                int idxA = entry.Index;

                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        long key = PackCellKey(entry.CellX + dx, entry.CellZ + dz);
                        if (!_cells.TryGetValue(key, out List<int> bucket)) continue;

                        for (int b = 0; b < bucket.Count; b++)
                        {
                            int idxB = bucket[b];
                            if (idxA < idxB)
                                onPair(idxA, idxB);
                        }
                    }
                }
            }
        }

        public static long PackCellKey(int cx, int cz)
        {
            return ((long)cx << 32) | (uint)cz;
        }

        private static int FloorToCell(float value)
        {
            int i = (int)Math.Floor(value);
            return i;
        }
    }
}
