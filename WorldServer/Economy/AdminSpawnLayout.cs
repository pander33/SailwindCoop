using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Where items given by an operator appear: close to the player on a deck, so that nothing goes overboard,
    /// and in rows around the player ashore. The server knows other items there, not walls or terrain.
    /// </summary>
    internal static class AdminSpawnLayout
    {
        private const float MinStep = 1.25f, Gap = 0.35f, Height = 0.3f;

        /// <summary>Null when fewer than <paramref name="count"/> places are free.</summary>
        internal static Vector3[] Find(Vector3 anchor, bool deck, int count, float footprint, Func<Vector3, bool> taken)
        {
            // On a deck, keep small items tightly grouped around the player and stack wider furniture vertically
            // at the player's spot so multi-item grants never extend past a narrow hull's rail.
            float step = Math.Max(MinStep, footprint + Gap);
            var candidates = deck ? (footprint > 1f ? DeckStacked() : Deck(MinStep)) : Shore(step);
            var found = new List<Vector3>(count);
            foreach (var offset in candidates)
            {
                if (found.Count == count) break;
                var place = anchor + offset;
                if (!taken(place)) found.Add(place);
            }
            return found.Count == count ? found.ToArray() : null;
        }

        private static IEnumerable<Vector3> Deck(float step)
        {
            for (int layer = 0; layer < 3; layer++)
                for (int cell = 0; cell < 4; cell++)
                    yield return new Vector3((cell & 1) == 0 ? step / 2 : -step / 2, Height + layer, cell < 2 ? step / 2 : -step / 2);
        }

        private static IEnumerable<Vector3> DeckStacked()
        {
            for (int layer = 0; layer < 6; layer++)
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
