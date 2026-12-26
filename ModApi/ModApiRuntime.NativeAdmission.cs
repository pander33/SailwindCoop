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

        private static void ProveNativeContent(ModRegistrationRecord row)
        {
            row.Flags = (row.Flags & ~NativeContentAdmission.OwnedFlags) | NativeContentAdmission.CatalogAware;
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
                    row.Flags |= NativeContentAdmission.ExactLegacyMap;
                    row.PrefabFingerprint = failed ? 0u : fp;
                }
            }
        }
    }
}
