using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Live proof at the native boundary. In particular, IDs or a previous scene's Unity references alone are insufficient.
    internal static class NativeContentBindings
    {
        private static readonly string[] NavigationTypes = { "KemyNavTools.InclinometerPhysics", "KemyNavTools.CompassPhysics", "KemyNavTools.BinnaclePhysics" };

        internal static bool Navigation(PrefabsDirectory directory, GameObject[] owned, Assembly assembly)
        {
            if (owned == null || owned.Length != 3 || directory == null || directory.directory == null ||
                directory.directory.Length <= KemyNavigationWire.LastPrefab || assembly == null) return false;
            for (int i = 0; i < owned.Length; i++)
            {
                int id = KemyNavigationWire.FirstPrefab + i;
                var go = owned[i];
                if (go == null || directory.directory[id] != go || go.GetComponent<SaveablePrefab>()?.prefabIndex != id) return false;
                var item = go.GetComponent<ShipItem>();
                var behaviour = assembly.GetType(NavigationTypes[i], false);
                // The vendor adds a separate MonoBehaviour to the bundled native ShipItem (or ShipItemLight).
                if (item == null || item.GetType().Assembly != typeof(ShipItem).Assembly || behaviour == null ||
                    go.GetComponent(behaviour)?.GetType() != behaviour ||
                    (directory.shipItems != null && id < directory.shipItems.Length && directory.shipItems[id] != null &&
                     directory.shipItems[id] != item)) return false;
            }
            return true;
        }

        internal static bool Flares(PrefabsDirectory dir, GameObject[] owned)
        {
            if (owned == null || owned.Length != 8 || dir == null || dir.directory == null || dir.shipItems == null ||
                dir.directory.Length < ModConsumable.FirstUnit + 4 || dir.shipItems.Length < ModConsumable.FirstUnit + 4) return false;
            for (int i = 0; i < owned.Length; i++)
            {
                int id = ModConsumable.FirstBox + i;
                var go = owned[i];
                if (go == null || dir.directory[id] != go || go.GetComponent<SaveablePrefab>()?.prefabIndex != id) return false;
                var item = go.GetComponent<ShipItem>();
                if (item == null || dir.shipItems[id] != item || item.amount != (i < 4 ? ModConsumable.Capacity : 1)) return false;
            }
            return true;
        }
    }
}
