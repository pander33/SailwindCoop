using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Reads from a prefab what <see cref="SaveablePrefab.PrepareSaveData"/> would save for a fresh copy of it.
    /// Nothing is instantiated.
    /// </summary>
    internal static class ItemTemplateReader
    {
        internal const int MaxIndex = 65535;

        /// <summary>Null when the prefab is not a saved ship item.</summary>
        internal static ItemTemplate Read(int index, GameObject prefab)
        {
            if (prefab == null) return null;
            var item = prefab.GetComponent<ShipItem>();
            var saveable = prefab.GetComponent<SaveablePrefab>();
            if (item == null || saveable == null) return null;

            var result = new ItemTemplate
            {
                Prefab = index,
                SavedId = saveable.prefabIndex,
                Component = item.GetType().Name,
                Name = Clean(string.IsNullOrEmpty(item.name) ? prefab.name : item.name),
                Category = item.category.ToString(),
                Health = item.health,
                Amount = item.amount,
                Footprint = Footprint(prefab.transform),
            };
            // The same order as PrepareSaveData: soup and kettle overwrite the food values.
            var food = prefab.GetComponent<FoodState>();
            if (food != null) result.HasExtras = AnyExtra(food.dried, food.smoked, food.salted, food.spoiled);
            if (item is ShipItemSoup soup)
            {
                result.Health = soup.currentWater;
                result.Amount = soup.currentEnergy;
                result.HasExtras = AnyExtra(soup.currentUncookedEnergy, soup.currentSpoiled, soup.currentSalted,
                    soup.currentVitamins, soup.currentProtein);
            }
            else if (item is ShipItemKettle kettle)
            {
                result.Health = kettle.currentWater;
                result.Amount = (float)kettle.currentTeaType;
                result.HasExtras = AnyExtra(kettle.currentTeaAmount, kettle.currentCookedTeaAmount);
            }
            return result;
        }

        internal static List<ItemTemplate> ReadAll()
        {
            var result = new List<ItemTemplate>();
            var directory = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.directory : null;
            if (directory == null) return result;
            for (int i = 1; i < directory.Length && i <= MaxIndex; i++)
            {
                var template = Read(i, directory[i]);
                if (template != null) result.Add(template);
            }
            return result;
        }

        // The exported catalog is tab-separated, so both sides compare names without tabs and line breaks.
        private static string Clean(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();

        private static bool AnyExtra(params float[] values)
        {
            foreach (float value in values)
                if (value != 0f) return true;
            return false;
        }

        // Collider bounds are zero on an inactive prefab, so the size comes from the meshes.
        private static float Footprint(Transform root)
        {
            bool any = false;
            Vector3 min = Vector3.zero, max = Vector3.zero;
            Quaternion toRoot = Quaternion.Inverse(root.rotation);
            foreach (var filter in root.GetComponentsInChildren<MeshFilter>(true))
            {
                if (filter.sharedMesh == null) continue;
                Bounds bounds = filter.sharedMesh.bounds;
                for (int corner = 0; corner < 8; corner++)
                {
                    var sign = new Vector3((corner & 1) == 0 ? -1f : 1f, (corner & 2) == 0 ? -1f : 1f, (corner & 4) == 0 ? -1f : 1f);
                    Vector3 point = toRoot * (filter.transform.TransformPoint(bounds.center + Vector3.Scale(bounds.extents, sign)) - root.position);
                    min = any ? Vector3.Min(min, point) : point;
                    max = any ? Vector3.Max(max, point) : point;
                    any = true;
                }
            }
            return any ? Mathf.Max(max.x - min.x, max.z - min.z) : 1f;
        }
    }
}
