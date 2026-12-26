using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        private static readonly HashSet<uint> FailedLegacyBindings = new HashSet<uint>();
        internal static bool TryRegisterLegacyPrefabs(ICoopModHandle mod, IEnumerable<GameObject> prefabs)
        {
            if (mod == null || !TryGetHandleById(mod.ModId, out var handle) || !ReferenceEquals(mod, handle) ||
                mod.ModId == ModConsumable.ModId || ContentMods.ContainsKey(mod.ModId)) return false;
            lock (Sync)
            {
                // Refuse runtime mutation of a catalog already admitted for this connection.
                if (IsInSession || _sessionActiveFlag) return false;
                FailedLegacyBindings.Add(mod.ModId);
                uint fp = SharedPrefabRegistry.RegisterCustomModPrefabs(mod.ModGuid, prefabs);
                if (fp == 0) return false;
                FailedLegacyBindings.Remove(mod.ModId);
                UpdatePrefabFingerprint(mod.ModId, fp);
                return true;
            }
        }

        internal static string[] ImportedLegacyRequirements(IEnumerable<int> savedIds, bool requireLive)
        {
            lock (Sync)
            {
                var specs = new List<string>();
                foreach (var owner in SharedPrefabRegistry.ImportedLegacyMaps(savedIds))
                {
                    if (owner.Key == ModConsumable.ModGuid || owner.Key == KemyNavigationWire.Guid) continue;
                    if (!HandlesByGuid.TryGetValue(owner.Key, out var handle) || FailedLegacyBindings.Contains(handle.ModId) ||
                        (requireLive && (!SharedPrefabRegistry.LegacyCatalog(owner.Key, out uint current) || current != owner.Value)))
                        throw new System.IO.InvalidDataException("Reload the exact native item catalog for " + owner.Key + " before hosting.");
                    specs.Add(NativeContentAdmission.ImportedMapSpec(handle.ModGuid, owner.Value, handle.Spec.ModVersion));
                }
                return specs.ToArray();
            }
        }

        private static void ProveNativeContent(ModRegistrationRecord row)
        {
            row.Flags &= ~NativeContentAdmission.OwnedFlags;
            // Pure hotkey/menu API rows have no catalog to attest; keep their original v149 flags unchanged.
            if (row.PrefabFingerprint != 0) row.Flags |= NativeContentAdmission.CatalogAware;
            if (row.ModId == ModConsumable.ModId && row.SchemaVersion == ModConsumable.Schema)
            {
                bool exact = HasConsumableRegistration(row.ModGuid) && LiveConsumableTemplates(_consumableTemplates);
                row.PrefabFingerprint = exact ? ModConsumable.PrefabFingerprint : 0u;
                if (exact) row.Flags |= NativeContentAdmission.LiveFlareStock;
            }
            else if (!ContentMods.ContainsKey(row.ModId))
            {
                bool registered = SharedPrefabRegistry.LegacyCatalog(row.ModGuid, out uint fp);
                bool failed = FailedLegacyBindings.Contains(row.ModId);
                if (registered || failed)
                {
                    row.Flags |= NativeContentAdmission.ExactLegacyMap | NativeContentAdmission.CatalogAware;
                    row.PrefabFingerprint = failed ? 0u : fp;
                }
            }
        }
    }
}
