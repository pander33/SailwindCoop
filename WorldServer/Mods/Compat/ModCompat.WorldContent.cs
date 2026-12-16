using System;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        internal WorldContentCatalog WorldContent { get; private set; }

        internal void ConfigureWorldContent(WorldContentCatalog catalog)
        {
            if (catalog == null || WorldContent != null) throw new InvalidOperationException("Bad world content catalog configuration.");
            lock (_modApiLock)
            {
                int requiredCount = _pinnedModApis.Length;
                foreach (var package in catalog.Mods.Values)
                    if (!Array.Exists(_pinnedModApis, row => row.ModId == package.Registration.ModId)) requiredCount++;
                foreach (var package in catalog.Mods.Values)
                {
                    var record = package.Registration;
                    foreach (var inventory in _pinnedCaps)
                        if (string.Equals(inventory.Guid, record.ModGuid, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(inventory.Version, record.ModVersion, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Existing inventory pin conflicts with world content version: " + record.ModGuid);
                    foreach (string spec in _config.RequiredModGuids ?? new System.Collections.Generic.List<string>())
                    {
                        if (string.IsNullOrWhiteSpace(spec)) continue;
                        ParseRequiredSpec(spec, out string guid, out string version);
                        if (string.Equals(guid, record.ModGuid, StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrEmpty(version) && !string.Equals(version, record.ModVersion, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Required mod version conflicts with world content version: " + record.ModGuid);
                    }
                }
                if (requiredCount > HelloExtMsg.MaxClientModApis)
                    throw new InvalidDataException("World content catalog exceeds the ModApi registration limit.");
                foreach (var pinned in _pinnedModApis)
                {
                    if (catalog.Mods.TryGetValue(pinned.ModId, out var package) && !package.Matches(pinned))
                        throw new InvalidDataException("World content mod conflicts with an existing ModApi pin: " + pinned.ModGuid);
                }
                WorldContent = catalog;
            }
        }

        private bool IsWorldContentRegistration(ModRegistrationRecord row) =>
            WorldContent != null && WorldContent.Mods.TryGetValue(row.ModId, out var package) && package.Matches(row);
    }
}
