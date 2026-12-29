using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Where items given by an operator appear: directly above the accepted player's support column
    /// on a deck, and in rows around the player ashore. The headless server knows item occupancy,
    /// not arbitrary native walk-collider floor geometry.
    /// </summary>
    internal static class AdminSpawnLayout
    {
        private const float MinStep = 1.25f, Gap = 0.35f, Height = 0.3f;

        /// <summary>Null when fewer than <paramref name="count"/> places are free.</summary>
        internal static Vector3[] Find(Vector3 anchor, bool deck, int count, float footprint, Func<Vector3, bool> taken)
        {
            // Even a small horizontal offset can cross a tapering bow or rail.
            // Keep the accepted player's support X/Z, and use only the previous
            // low three-layer approach. If that column is full, refuse the batch
            // rather than extrapolating a floor or creating a high falling tower.
            float step = Math.Max(MinStep, footprint + Gap);
            var candidates = deck ? DeckColumn() : Shore(step);
            var found = new List<Vector3>(count);
            foreach (var offset in candidates)
            {
                if (found.Count == count) break;
                var place = anchor + offset;
                if (!taken(place)) found.Add(place);
            }
            return found.Count == count ? found.ToArray() : null;
        }

        private static IEnumerable<Vector3> DeckColumn()
        {
            for (int layer = 0; layer < 3; layer++)
                yield return new Vector3(0f, Height + layer, 0f);
        }

        private static IEnumerable<Vector3> Shore(float step)
        {
            for (int row = 0; row < 4; row++)
                for (int side = 1; side >= -1; side -= 2)
                    for (int column = 0; column < 5; column++)
                        // 0, 1, -1, 2, -2: the places straight ahead first.
                        yield return new Vector3((column % 2 == 0 ? -1 : 1) * ((column + 1) / 2) * step, Height, side * (1.3f + row * step));
        }
    }
}
