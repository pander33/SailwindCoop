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
                if (go == null || directory.directory[id] != go) return false;
                var saved = go.GetComponent<SaveablePrefab>();
                if (saved == null || saved.prefabIndex != id) return false;
                var item = go.GetComponent<ShipItem>();
                var behaviour = assembly.GetType(NavigationTypes[i], false);
                var component = behaviour != null ? go.GetComponent(behaviour) : null;
                // The vendor adds a separate MonoBehaviour to the bundled native ShipItem (or ShipItemLight).
                if (item == null || item.GetType().Assembly != typeof(ShipItem).Assembly || behaviour == null ||
                    component == null || component.GetType() != behaviour ||
                    (directory.shipItems != null && id < directory.shipItems.Length && directory.shipItems[id] != null &&
                     directory.shipItems[id] != item)) return false;
            }
            return true;
        }

        internal static bool WorldContentSlot(PrefabsDirectory directory, int id, GameObject template,
            string name, System.Type itemType, int amount, bool requireDirectory)
        {
            if (id <= 0 || (requireDirectory && !SharedPrefabRegistry.IsReady(directory)) || template == null ||
                string.IsNullOrWhiteSpace(name) || template.name != name) return false;
            var saved = template.GetComponent<SaveablePrefab>();
            var item = template.GetComponent<ShipItem>();
            if (saved == null || saved.prefabIndex != id || item == null ||
                item.GetType() != itemType || item.amount != amount) return false;
            var native = directory != null && directory.directory != null && id < directory.directory.Length
                ? directory.directory[id] : null;
            var cached = directory != null && directory.shipItems != null && id < directory.shipItems.Length
                ? directory.shipItems[id] : null;
            // A fresh title may have empty slots. It may never substitute a different object.
            return (native == template || (!requireDirectory && native == null)) &&
                (cached == item || (!requireDirectory && cached == null));
        }

        internal static bool FlaresTemplates(GameObject[] owned)
        {
            if (owned == null || owned.Length != 8) return false;
            for (int i = 0; i < owned.Length; i++)
            {
                int id = ModConsumable.FirstBox + i;
                var go = owned[i];
                if (go == null) return false;
                var saved = go.GetComponent<SaveablePrefab>();
                if (saved == null || saved.prefabIndex != id) return false;
                var item = go.GetComponent<ShipItem>();
                if (item == null || item.amount != (i < 4 ? ModConsumable.Capacity : 1)) return false;
            }
            return true;
        }

        internal static bool Flares(PrefabsDirectory dir, GameObject[] owned)
        {
            if (!FlaresTemplates(owned) || dir == null || dir.directory == null || dir.shipItems == null ||
                dir.directory.Length < ModConsumable.FirstUnit + 4 || dir.shipItems.Length < ModConsumable.FirstUnit + 4) return false;
            for (int i = 0; i < owned.Length; i++)
            {
                int id = ModConsumable.FirstBox + i;
                var go = owned[i];
                var item = go.GetComponent<ShipItem>();
                if (dir.directory[id] != go || dir.shipItems[id] != item) return false;
            }
            return true;
        }
    }
}
