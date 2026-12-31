using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        private static readonly HashSet<uint> FailedLegacyBindings = new HashSet<uint>();
        internal static bool TryRegisterLegacyPrefabs(ICoopModHandle mod, IEnumerable<GameObject> prefabs)
        {
            if (mod == null || mod.ModId == ModConsumable.ModId || prefabs == null) return false;
            // Materialize outside lock (Sync) and before touching FailedLegacyBindings so a lazy
            // IEnumerable cannot re-enter registration mid-validation or leave failed state on throw.
            GameObject[] snapshot;
            if (prefabs is GameObject[] array)
            {
                snapshot = (GameObject[])array.Clone();
            }
            else
            {
                var list = new List<GameObject>();
                foreach (var go in prefabs) list.Add(go);
                snapshot = list.ToArray();
            }
            lock (Sync)
            {
                // Refuse runtime mutation of a catalog already admitted for this connection.
                if (IsInSession || _sessionActiveFlag || RestoringHostPrefabs ||
                    !HandlesById.TryGetValue(mod.ModId, out var handle) || !ReferenceEquals(mod, handle) ||
                    ContentMods.ContainsKey(mod.ModId)) return false;
                FailedLegacyBindings.Add(mod.ModId);
                ClearPrefabFingerprintLocked(mod.ModId);
                if (SharedPrefabRegistry.RegisterCustomModPrefabs(mod.ModGuid, snapshot) == 0)
                {
                    SharedPrefabRegistry.DiscardPendingLegacy(mod.ModGuid);
                    return false;
                }
                FailedLegacyBindings.Remove(mod.ModId);
                if (SharedPrefabRegistry.LegacyCatalog(mod.ModGuid, out uint fp)) handle.Spec.PrefabFingerprint = fp;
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

        private static bool RestoringHostPrefabs
        {
            get
            {
#if EMBEDDED_HOST
                var coop = CoopBehaviour.Instance;
                return coop != null && coop.RestoringHostThisGamePrefabs;
#else
                return false;
#endif
            }
        }

        internal static void OnPrefabsDirectoryReady(PrefabsDirectory directory)
        {
            lock (Sync)
            {
                if (!SharedPrefabRegistry.MarkDirectoryReady(directory) || IsInSession || _sessionActiveFlag ||
                    RestoringHostPrefabs) return;
                RebindConsumableTemplatesLocked(directory);
                RebindWorldContentPackagesLocked(directory);
                RebindLegacyCatalogsLocked(directory);
            }
        }

        // Rebind surviving templates into an already-ready directory once a suppressed
        // transition (e.g. T08 title restoration, cancel, failure, or session teardown) finishes.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void RebindReadyDirectoryIfIdle()
        {
            lock (Sync)
            {
                var directory = PrefabsDirectory.instance;
                if (!SharedPrefabRegistry.IsReady(directory) || IsInSession || _sessionActiveFlag ||
                    RestoringHostPrefabs) return;
                RebindConsumableTemplatesLocked(directory);
                RebindWorldContentPackagesLocked(directory);
                RebindLegacyCatalogsLocked(directory);
            }
        }

        // Kept separate from OnSessionTeardown so offline smoke runners without BepInEx.dll
        // never force Plugin.Logger (ManualLogSource) JIT resolution during teardown.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void TryRebindReadyDirectoryAfterTeardown()
        {
            try { RebindReadyDirectoryIfIdle(); }
            catch (Exception ex) { LogPostTeardownRebindFailure(ex.Message); }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void LogPostTeardownRebindFailure(string message)
        {
            Plugin.Logger?.LogWarning("[ModApi] Post-teardown prefab rebind failed: " + message);
        }

        private static void RebindLegacyCatalogsLocked(PrefabsDirectory directory)
        {
            foreach (string owner in SharedPrefabRegistry.RegisteredLegacyOwners())
            {
                if (string.Equals(owner, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase)) continue;
                if (!HandlesByGuid.TryGetValue(owner, out var handle) || FailedLegacyBindings.Contains(handle.ModId))
                    continue;
                bool pending = SharedPrefabRegistry.HasPendingLegacy(owner);
                if (SharedPrefabRegistry.TryBindLegacyCatalogToDirectory(owner, directory, out uint fp))
                {
                    handle.Spec.PrefabFingerprint = fp;
                }
                else
                {
                    // Revisit previously committed catalogs on the next scene. A rejected
                    // tentative batch instead requires an explicit corrected registration.
                    if (pending) FailedLegacyBindings.Add(handle.ModId);
                    ClearPrefabFingerprintLocked(handle.ModId);
                    Plugin.Logger?.LogWarning("[ModApi] Failed to bind custom prefabs for '" + owner +
                        "' into PrefabsDirectory (destroyed template or slot conflict); admission disabled.");
                }
            }
        }

        internal static void ClearPrefabFingerprintLocked(uint modId)
        {
            if (HandlesById.TryGetValue(modId, out ModHandle h))
                h.Spec.PrefabFingerprint = 0u;
        }

        public static ModRegistrationRecord[] BuildHandshakeRecords() => BuildRegistrationRecords(requireDirectory: true);

        private static ModRegistrationRecord[] BuildRegistrationRecords(bool requireDirectory)
        {
            lock (Sync)
            {
                bool kemy = OrderedHandles.Count < HelloExtMsg.MaxClientModApis &&
                    !HandlesById.ContainsKey(KemyNavigationWire.ModId) && KemyNavigationCompat.Ready();
                var arr = new ModRegistrationRecord[OrderedHandles.Count + (kemy ? 1 : 0)];
                for (int i = 0; i < OrderedHandles.Count; i++)
                {
                    ModHandle h = OrderedHandles[i];
                    arr[i] = new ModRegistrationRecord
                    {
                        ModGuid = h.ModGuid,
                        DisplayName = h.Spec.DisplayName,
                        ModVersion = h.Spec.ModVersion,
                        ModId = h.ModId,
                        SchemaVersion = h.SchemaVersion,
                        Requirement = h.Spec.Requirement,
                        ConfigFingerprint = h.Spec.ConfigFingerprint,
                        PrefabFingerprint = h.Spec.PrefabFingerprint,
                        // Never let an unapproved content package look like an ordinary
                        // WorldCritical registration to a new world's first-pin policy.
                        Flags = (h.Spec.Flags & ~(RetiredFixtureRegistration | ModScopeWire.SelfSyncedRegistration)) |
                            ModScopeWire.ScopeAwareRegistration | ModWorldOperationWire.RegistrationFlag |
                            (h.Spec.SynchronizesItself ? ModScopeWire.SelfSyncedRegistration : 0u) |
                            (ContentMods.ContainsKey(h.ModId) ? ModConsumable.WorldContentRegistrationFlag : 0u),
                    };
                    // A stale registration from a partially patched or failed adapter must not pass the world preflight.
                    if (h.ModGuid == PlayerHomeDeed.Adapter && !PlayerHomeCompat.DeedsReady)
                        arr[i].Flags &= ~PlayerHomeDeed.Flag;
                    if (h.ModGuid == RadKnifeWood.Adapter && !RadRefinementsCompat.KnifeCutReady)
                        arr[i].Flags &= ~RadKnifeWood.Flag;
                    ProveNativeContent(arr[i], requireDirectory);
                }
                if (kemy) arr[arr.Length - 1] = KemyNavigationWire.ProvenRegistration();
                return arr;
            }
        }

        private static bool IsWorldContentBoundToDirectory(ContentPackage package, PrefabsDirectory directory,
            bool requireDirectory = true)
        {
            if (package == null || !package.TemplatesRegistered || package.Slots.Count == 0) return false;
            foreach (var pair in package.Slots)
            {
                var slot = pair.Value;
                if (!NativeContentBindings.WorldContentSlot(directory, pair.Key, slot.Template, slot.TemplateName,
                    slot.ItemType, slot.IsBox ? slot.Capacity : 1, requireDirectory)) return false;
            }
            return true;
        }

        private static void ProveNativeContent(ModRegistrationRecord row, bool requireDirectory)
        {
            row.Flags &= ~NativeContentAdmission.OwnedFlags;
            // Pure hotkey/menu API rows have no catalog to attest; keep their original v149 flags unchanged.
            if (row.PrefabFingerprint != 0) row.Flags |= NativeContentAdmission.CatalogAware;
            if (row.ModId == ModConsumable.ModId && row.SchemaVersion == ModConsumable.Schema)
            {
                bool exact = HasConsumableRegistration(row.ModGuid) && VerifiedConsumableStock();
                row.PrefabFingerprint = exact ? ModConsumable.PrefabFingerprint : 0u;
                if (exact) row.Flags |= NativeContentAdmission.LiveFlareStock;
            }
            else if (ContentMods.TryGetValue(row.ModId, out var package))
            {
                row.PrefabFingerprint = package.TemplatesRegistered &&
                    IsWorldContentBoundToDirectory(package, PrefabsDirectory.instance, requireDirectory)
                    ? package.Fingerprint : 0u;
                row.Flags |= NativeContentAdmission.CatalogAware;
            }
            else if ((row.Flags & ModConsumable.WorldContentRegistrationFlag) != 0)
            {
                // Preserve the announcement so host preflight can reject the missing declaration.
                row.PrefabFingerprint = 0;
            }
            else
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
