using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Pure live item-mod requirement planning shared by portable World Pack export
    // and Host This Game genesis staging. Never touches Unity or live game scenes.
    internal sealed class HostedPrefabRequirementPlan
    {
        internal readonly string[] Requirements;
        internal readonly ClientPrefabGroup[] SeedGroups;
        internal readonly ushort[] AnonymousSlots;
        internal bool HasAnonymousLocalSlots => AnonymousSlots.Length != 0;
        internal bool IsPortable => AnonymousSlots.Length == 0;

        private HostedPrefabRequirementPlan(string[] requirements, ClientPrefabGroup[] seedGroups, ushort[] anonymousSlots)
        {
            Requirements = requirements ?? Array.Empty<string>();
            SeedGroups = seedGroups ?? Array.Empty<ClientPrefabGroup>();
            AnonymousSlots = anonymousSlots ?? Array.Empty<ushort>();
        }

        internal static ClientPrefabGroup CloneGroup(ClientPrefabGroup group)
        {
            if (group == null) return null;
            return new ClientPrefabGroup
            {
                OwnerGuid = group.OwnerGuid ?? "",
                OwnerName = group.OwnerName ?? "",
                SampleItemName = group.SampleItemName ?? "",
                CatalogDigest = group.CatalogDigest,
                PrefabIndices = group.PrefabIndices == null ? Array.Empty<ushort>() : (ushort[])group.PrefabIndices.Clone(),
            };
        }

        internal static ClientPrefabGroup[] CloneGroups(ClientPrefabGroup[] groups)
        {
            if (groups == null || groups.Length == 0) return Array.Empty<ClientPrefabGroup>();
            var copy = new ClientPrefabGroup[groups.Length];
            for (int i = 0; i < groups.Length; i++) copy[i] = CloneGroup(groups[i]);
            return copy;
        }

        internal static ModCapabilityEntry[] CloneCapabilities(ModCapabilityEntry[] capabilities)
        {
            if (capabilities == null || capabilities.Length == 0) return Array.Empty<ModCapabilityEntry>();
            var copy = new ModCapabilityEntry[capabilities.Length];
            for (int i = 0; i < capabilities.Length; i++)
            {
                var entry = capabilities[i];
                copy[i] = entry == null ? null : new ModCapabilityEntry
                {
                    Guid = entry.Guid ?? "",
                    Version = entry.Version ?? "",
                    FeatureFlags = entry.FeatureFlags,
                };
            }
            return copy;
        }

        internal static int[] ExtractSavedNonVanillaIds(IEnumerable<int> savedIds)
        {
            var ids = new SortedSet<int>();
            if (savedIds != null)
            {
                foreach (int id in savedIds)
                {
                    if (!VanillaItemCatalog.Items.ContainsKey(id))
                        ids.Add(id);
                }
            }
            return ids.ToArray();
        }

        internal static HostedPrefabRequirementPlan Plan(
            IEnumerable<int> savedIds,
            ClientPrefabGroup[] groups,
            ModCapabilityEntry[] capabilities,
            string[] legacyRequirements,
            WorldContentCatalog catalog = null,
            bool allowAnonymousLocal = false)
        {
            var liveGroups = groups ?? Array.Empty<ClientPrefabGroup>();
            PrefabInventoryWire.Write(new NetDataWriter(), liveGroups);

            var contentMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var contentOwners = new Dictionary<int, string>();
            if (catalog != null)
            {
                foreach (var package in catalog.Mods.Values)
                    contentMods.Add(package.Registration.ModGuid);
                foreach (var pair in catalog.Prefabs)
                    contentOwners[pair.Key] = pair.Value.Mod.Registration.ModGuid;
            }

            foreach (var group in liveGroups)
            {
                bool isContentMod = group.OwnerGuid.Length != 0 && contentMods.Contains(group.OwnerGuid);
                foreach (ushort id in group.PrefabIndices)
                {
                    if (VanillaItemCatalog.Items.ContainsKey(id))
                        throw new InvalidDataException("Item catalog group '" + group.OwnerGuid + "' claimed vanilla prefab #" + id + ".");
                    if (contentOwners.TryGetValue(id, out string contentOwner))
                    {
                        if (group.OwnerGuid.Length == 0 || !string.Equals(group.OwnerGuid, contentOwner, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Item prefab #" + id + " is managed by World Content mod " + contentOwner +
                                " and cannot also be owned by '" + group.OwnerGuid + "'.");
                    }
                    else if (isContentMod)
                    {
                        throw new InvalidDataException("World Content mod " + group.OwnerGuid +
                            " reported undeclared item prefab #" + id + ".");
                    }
                }
            }

            // ImportedLegacyRequirements(requireLive: true) proved the exact
            // registered maps from the same saved IDs and live directory. Their
            // API owner GUID can differ from the loaded BepInEx plugin GUID.
            var maps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string spec in legacyRequirements ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(spec))
                    throw new InvalidDataException("Missing native item catalog requirement.");
                ServerModCompatCoordinator.ParseRequiredSpec(spec, out string guid, out string version);
                if (!ModIdHasher.IsValidModGuid(guid) ||
                    ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(guid) ||
                    contentMods.Contains(guid) ||
                    string.Equals(guid, KemyNavigationWire.Guid, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(guid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase) ||
                    !NativeContentAdmission.ReadMapQualifier(version, out uint map, out _) ||
                    map == 0 || maps.ContainsKey(guid))
                    throw new InvalidDataException("Invalid native item catalog requirement for " + guid + ".");
                maps.Add(guid, spec.Trim());
            }

            var needed = new HashSet<int>();
            if (savedIds != null)
            {
                foreach (int id in savedIds)
                {
                    if (VanillaItemCatalog.Items.ContainsKey(id) || contentOwners.ContainsKey(id))
                        continue;
                    if (id <= 0 || id > ushort.MaxValue)
                        throw new InvalidDataException("Unknown item prefab #" + id + ". Host this save with its item mods installed.");
                    needed.Add(id);
                }
            }

            var covered = new HashSet<int>();
            foreach (var group in liveGroups)
            {
                if (group.OwnerGuid.Length != 0 && contentMods.Contains(group.OwnerGuid)) continue;
                foreach (ushort id in group.PrefabIndices)
                    covered.Add(id);
            }
            foreach (int id in needed.OrderBy(x => x))
            {
                if (!covered.Contains(id))
                    throw new InvalidDataException("Unknown item prefab #" + id + ". Host this save with its item mods installed.");
            }

            if (!ServerModCompatCoordinator.NormalizeCapabilities(capabilities, out var pluginsByGuid, out _, out string capError))
                throw new InvalidDataException(capError);

            var requirements = new List<string>();
            var requiredGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seedGroups = new List<ClientPrefabGroup>();
            var anonymousSlots = new SortedSet<ushort>();

            foreach (var group in liveGroups)
            {
                if (group.OwnerGuid.Length != 0 && contentMods.Contains(group.OwnerGuid)) continue;
                bool used = false;
                foreach (ushort id in group.PrefabIndices)
                {
                    if (needed.Contains(id))
                    {
                        used = true;
                        break;
                    }
                }
                if (!used) continue;

                if (group.OwnerGuid.Length == 0)
                {
                    if (!allowAnonymousLocal)
                        throw new InvalidDataException("Cannot identify the installed item mod for prefab #" +
                            group.PrefabIndices.First(id => needed.Contains(id)) + ". Restore its item catalog before exporting.");
                    foreach (ushort id in group.PrefabIndices)
                        if (needed.Contains(id)) anonymousSlots.Add(id);
                    continue;
                }

                if (ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(group.OwnerGuid))
                    throw new InvalidDataException("Cannot identify the installed item mod for prefab #" +
                        group.PrefabIndices.First(id => needed.Contains(id)) + ". Restore its item catalog before exporting.");

                if (maps.TryGetValue(group.OwnerGuid, out string qualified))
                {
                    if (!requiredGuids.Add(group.OwnerGuid))
                        throw new InvalidDataException("Duplicate item mod requirement for " + group.OwnerGuid + ".");
                    requirements.Add(qualified);
                    maps.Remove(group.OwnerGuid);
                    seedGroups.Add(CloneGroup(group));
                    continue;
                }

                if (!pluginsByGuid.TryGetValue(group.OwnerGuid, out var plugin) || string.IsNullOrWhiteSpace(plugin.Version))
                    throw new InvalidDataException("Cannot identify the installed item mod for prefab #" +
                        group.PrefabIndices.First(id => needed.Contains(id)) + ". Restore its item catalog before exporting.");

                if (!requiredGuids.Add(plugin.Guid))
                    throw new InvalidDataException("Duplicate item mod requirement for " + plugin.Guid + ".");
                requirements.Add(plugin.Guid + "@" + plugin.Version);
                seedGroups.Add(CloneGroup(group));
            }

            if (maps.Count != 0)
                throw new InvalidDataException("The saved native item map does not match the live item catalog. Reload the exact item mods before exporting.");

            return new HostedPrefabRequirementPlan(requirements.ToArray(), seedGroups.ToArray(), anonymousSlots.ToArray());
        }

        internal static void MergeRequirements(List<string> target, IEnumerable<string> specs)
        {
            if (target == null || specs == null) return;
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string current in target)
            {
                if (string.IsNullOrWhiteSpace(current)) continue;
                ServerModCompatCoordinator.ParseRequiredSpec(current, out string guid, out _);
                if (!string.IsNullOrEmpty(guid)) existing.Add(guid);
            }
            foreach (string spec in specs)
            {
                if (string.IsNullOrWhiteSpace(spec)) continue;
                ServerModCompatCoordinator.ParseRequiredSpec(spec, out string guid, out _);
                if (string.IsNullOrEmpty(guid) || !existing.Add(guid)) continue;
                target.Add(spec.Trim());
            }
        }

        internal static void ApplyToGenesis(WorldDatabase db, ServerConfig cfg, WorldContentCatalog catalog, HostedPrefabRequirementPlan plan)
        {
            if (db == null) throw new ArgumentNullException(nameof(db));
            if (cfg == null) throw new ArgumentNullException(nameof(cfg));
            if (plan == null) return;
            MergeRequirements(cfg.RequiredModGuids, plan.Requirements);
            if (plan.SeedGroups.Length == 0) return;
            if (!db.Sidecars.ContainsKey(WorldPrefabAuthority.Key) && !CheckpointWriter.HasSidecarRoom(db, 1))
                throw new InvalidDataException("Not enough checkpoint space for the world item catalog.");
            var authority = new WorldPrefabAuthority(db, cfg, ItemCatalogService.Default, catalog, null, null);
            authority.SeedVerifiedPackCatalog(plan.SeedGroups);
            authority.Save();
        }
    }
}
