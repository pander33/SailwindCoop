using System;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private WorldContentCatalog _worldContent;

        private void PrepareWorldContentCatalog()
        {
            string path = Path.Combine(_worldDir, WorldContentCatalog.FileName);
            Database.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out byte[] pin);
            if (!File.Exists(path))
            {
                if (pin != null)
                    throw new InvalidDataException("This world requires its pinned world content catalog.");
                return;
            }

            var catalog = WorldContentCatalog.Read(path, ItemCatalog);
            if (pin == null)
            {
                foreach (var item in Database.Items.Values)
                    if (catalog.Prefabs.ContainsKey(item.PrefabIndex))
                        throw new InvalidDataException("The world content catalog conflicts with an existing item prefab.");
            }
            else
            {
                if (pin.Length != catalog.Digest.Length)
                    throw new InvalidDataException("Invalid world content pin.");
                for (int i = 0; i < pin.Length; ++i)
                    if (pin[i] != catalog.Digest[i])
                        throw new InvalidDataException("World content catalog differs from the pinned file. Restore the original catalog.");
            }

            // The operator's file, not any joining client, selects and pins the policy.
            ModCompat.ConfigureWorldContent(catalog);
            if (pin == null)
            {
                Database.Sidecars.Add(WorldContentCatalog.PinKey, catalog.Digest);
                if (WriteAndPruneCheckpoint(adminBaseline: true) == null)
                    throw new IOException("Unable to checkpoint the world content catalog.");
            }
            // Only a parsed, exact pinned catalog reaches this point. Both launch shells use this
            // composition; nothing is loaded from a guest or from a managed plugin assembly.
            foreach (var package in catalog.Mods.Values)
                if (package.Repair != null)
                    Economy.RegisterModWorldRecipe(package.Registration.ModId, package.Registration.SchemaVersion, package.Repair.Build);
            _worldContent = catalog;
            EmitLog("[Mods] Pinned World Content v" + catalog.SchemaVersion + " catalog loaded.");
        }

        internal bool IsWorldContentPrefab(int prefab) =>
            _worldContent != null && _worldContent.Prefabs.ContainsKey(prefab);

        private bool UsesWorldContentCatalog(WorldClientSession session, uint modId)
        {
            return session?.ModApis != null && _worldContent != null &&
                _worldContent.Mods.TryGetValue(modId, out var mod) && Array.Exists(session.ModApis, mod.Matches);
        }

        internal bool IsManagedConsumablePrefab(WorldClientSession session, int prefab) =>
            IsWorldContentPrefab(prefab) || (ModConsumable.IsPrefab(prefab) && UsesConsumableCatalog(session));
    }
}
