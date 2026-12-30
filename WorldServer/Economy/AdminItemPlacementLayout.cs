using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal static class AdminItemPlacementLayout
    {
        private static readonly int[] PierOffsets = { 0, 1, -1, 2, -2 };

        internal static List<Vector3> Occupied(WorldDatabase db, Guid vesselId, uint exceptItem)
        {
            var result = new List<Vector3>();
            void Include(ItemRecord item)
            {
                if (item == null || item.ItemId == exceptItem || item.ParentItemId != 0 || item.VesselId != vesselId) return;
                if (item.Placement == ItemPlacementKind.Fixture || item.Placement ==
                    (vesselId == Guid.Empty ? ItemPlacementKind.WorldShore : ItemPlacementKind.VesselDeck))
                    result.Add(item.LocalPos);
            }
            foreach (var item in db.Items.Values)
            {
                Include(item);
                Include(item?.BeforeSale);
            }
            return result;
        }

        private static bool Clear(Vector3 point, IReadOnlyList<Vector3> taken)
        {
            if (taken == null) return true;
            for (int i = 0; i < taken.Count; i++)
            {
                Vector3 delta = point - taken[i];
                if (Math.Abs(delta.y) < .65f && delta.x * delta.x + delta.z * delta.z < .55f * .55f) return false;
            }
            return true;
        }

        internal static bool TryPier(Vector3 origin, Vector3 along, IReadOnlyList<Vector3> occupied,
            IReadOnlyList<Vector3> reservedPositions, out Vector3 pos)
        {
            along.y = 0;
            along = along.sqrMagnitude > .0001f ? along.normalized : Vector3.right;
            Vector3 across = Vector3.Cross(along, Vector3.up);
            for (int layer = 0; layer < 2; layer++)
            for (int row = 0; row < 4; row++)
            foreach (int column in PierOffsets)
            {
                pos = origin + (along * column + across * PierOffsets[row]) * .85f + Vector3.up * (.75f * layer);
                if (Clear(pos, occupied) && Clear(pos, reservedPositions)) return true;
            }
            pos = default;
            return false;
        }

        internal static bool TryDeck(int prefab, IReadOnlyList<Vector3> occupied, IReadOnlyList<Vector3> reservedPositions,
            out Vector3 pos, out string layoutWarning)
        {
            bool known = WorldPortCatalog.TryGetVanillaDeckBounds(prefab, out float halfX, out float minZ,
                out float maxZ, out float deckY);
            layoutWarning = known ? "" : "unknown_hull_use_pier";
            if (!known) { halfX = .75f; minZ = maxZ = 0; deckY = .5f; }
            for (int layer = 0; layer < 2; layer++)
            for (int i = 0; i <= 2 * halfX / .75f; i++)
            for (int j = 0; j <= (maxZ - minZ) / .75f; j++)
            {
                // Expand from the centre so a single move stays near the established drop point.
                float Offset(int n) => ((n + 1) / 2) * (n % 2 == 0 ? -.75f : .75f);
                var local = new Vector3(Offset(i), deckY + layer * .7f, Offset(j));
                WorldPortCatalog.ConvertHullLocalToBodyLocal(prefab, local, Quaternion.identity, out pos, out _);
                if (Clear(pos, occupied) && Clear(pos, reservedPositions)) return true;
            }
            pos = default;
            return false;
        }
    }
}
