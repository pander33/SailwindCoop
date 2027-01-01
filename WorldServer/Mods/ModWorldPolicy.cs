using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>Decides whether a mod is required, optional or inactive in this world.</summary>
    internal static class ModWorldPolicy
    {
        internal const uint RequiredFlag = 0x100u;
        internal const uint InactiveFlag = 0x200u;

        // matchesSession: compatible registration policy, schema and fingerprints.
        internal static ModWorldStatus Resolve(bool requiredByServer, ModRequirementPolicy declared, bool matchesSession)
        {
            if (requiredByServer) return ModWorldStatus.Required;
            if (declared == ModRequirementPolicy.WorldCritical) return ModWorldStatus.Inactive;
            return declared == ModRequirementPolicy.SessionSymmetric && !matchesSession
                ? ModWorldStatus.Inactive
                : ModWorldStatus.Optional;
        }

        internal static uint ToFlags(ModWorldStatus status) =>
            status == ModWorldStatus.Required ? RequiredFlag : status == ModWorldStatus.Inactive ? InactiveFlag : 0u;

        internal static ModWorldStatus StatusFromFlags(uint negotiatedFlags) =>
            (negotiatedFlags & InactiveFlag) != 0u ? ModWorldStatus.Inactive :
            (negotiatedFlags & RequiredFlag) != 0u ? ModWorldStatus.Required : ModWorldStatus.Optional;

        internal static bool IsInactive(NegotiatedModApiEntry[] entries, uint modId)
        {
            if (entries != null)
                for (int i = 0; i < entries.Length; i++)
                    if (entries[i] != null && entries[i].ModId == modId)
                        return StatusFromFlags(entries[i].NegotiatedFlags) == ModWorldStatus.Inactive;
            return false;
        }
    }

    public sealed partial class ServerModCompatCoordinator
    {
        // Stored in the existing SMC3 Flags field. The pin follows RequiredModGuids; pins without it
        // (older versions, PinFirstClientMods) stay until the operator releases them.
        private const uint PinFollowsConfigFlag = 0x80000000u;

        /// <summary>True when the server shares this plugin and requires every shared mod.</summary>
        internal Func<string, bool> SharedCatalogRequires;
        // The live store includes checkpoint rows and the replayed WAL tail; a snapshot of the sidecar alone is insufficient.
        internal Func<uint, ushort, bool> MatchesStateSchema;
        /// <summary>True for the player who hosts this Embedded world.</summary>
        internal Func<Guid, bool> IsWorldHost;

        private readonly Dictionary<Guid, ModRegistrationRecord[]> _activeSessionApis = new Dictionary<Guid, ModRegistrationRecord[]>();
        private readonly Dictionary<Guid, ModCapabilityEntry[]> _activeAdapters = new Dictionary<Guid, ModCapabilityEntry[]>();
        private readonly HashSet<string> _inactiveLogged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static bool ConfigNames(ServerConfig cfg, string guid)
        {
            if (cfg?.RequiredModGuids == null || IsNonRequirableClientExcludedGuid(guid)) return false;
            foreach (string spec in cfg.RequiredModGuids)
            {
                if (string.IsNullOrWhiteSpace(spec)) continue;
                ParseRequiredSpec(spec, out string named, out _);
                if (string.Equals(named, guid, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // Everything the server itself demands. A client registration alone never qualifies.
        private bool IsAssignedByServer(ModRegistrationRecord row, ServerConfig cfg)
        {
            if (ConfigNames(cfg, row.ModGuid) || IsWorldContentRegistration(row)) return true;
            if (string.Equals(row.ModGuid, CargoPriceGridProvider.EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase) &&
                RequiresEconomyOverhaulAdapter(cfg)) return true;
            if (row.Requirement == ModRequirementPolicy.ClientOptional) return false;
            return cfg?.PinFirstClientMods == true && !_hasPinnedModApis || SharedCatalogRequires?.Invoke(row.ModGuid) == true;
        }

        // Caller holds _modApiLock.
        private bool IsRunByAnotherPlayer(Guid playerId, uint modId, out ModRegistrationRecord running)
        {
            foreach (var kv in _activeSessionApis)
            {
                if (kv.Key == playerId) continue;
                running = Array.Find(kv.Value, r => r.ModId == modId);
                if (running != null) return true;
            }
            running = null;
            return false;
        }

        internal bool MatchesActiveSchema(uint modId, ushort schema)
        {
            lock (_modApiLock)
                return !IsRunByAnotherPlayer(Guid.Empty, modId, out var running) || running.SchemaVersion == schema;
        }

        internal static bool SynchronizesItself(ModRegistrationRecord row) =>
            row != null && (row.Flags & ModScopeWire.SelfSyncedRegistration) != 0u;

        internal static bool SynchronizesItself(ModRegistrationRecord[] registrations, string guid) =>
            registrations != null && guid != null && Array.Exists(registrations, r => SynchronizesItself(r) &&
                string.Equals(r.ModGuid?.Trim(), guid.Trim(), StringComparison.OrdinalIgnoreCase));

        // The player's mods that the built-in adapters synchronize.
        private static ModCapabilityEntry[] AdapterMods(ModCapabilityEntry[] capabilities, ModRegistrationRecord[] registrations) =>
            Array.FindAll(capabilities ?? Array.Empty<ModCapabilityEntry>(), cap => !string.IsNullOrWhiteSpace(cap?.Guid) &&
                ModCapabilityMap.ClampClientFlags(cap.Guid, cap.FeatureFlags) != ModFeatures.None &&
                !SynchronizesItself(registrations, cap.Guid));

        // Caller holds _modApiLock.
        private bool IsAdapterRunByAnotherPlayer(Guid playerId, string guid)
        {
            foreach (var kv in _activeAdapters)
                if (kv.Key != playerId && Array.Exists(kv.Value, cap =>
                    string.Equals(cap.Guid.Trim(), guid, StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }

        // Both sides carry the same mod but only one of them replaces the built-in adapter.
        private static string DescribeSyncOwnerMismatch(ModRegistrationRecord world, string guid, string version, bool playerSynchronizesItself)
        {
            string label = string.IsNullOrEmpty(world.DisplayName) ? guid : world.DisplayName;
            string shown = string.IsNullOrEmpty(version) ? "unknown" : version;
            return playerSynchronizesItself
                ? $"{label} synchronizes itself in version {shown}; this world uses the built-in adapter. Install the matching version."
                : $"{label} uses the built-in adapter in version {shown}; this world runs version {world.ModVersion}, which synchronizes itself. Install the matching version.";
        }


        // The pins that still apply to this player. Caller holds _modApiLock.
        private List<ModRegistrationRecord> CurrentPins(Guid playerId, ServerConfig cfg, Dictionary<string, ModRegistrationRecord> incoming)
        {
            var pins = new List<ModRegistrationRecord>(_pinnedModApis.Length);
            foreach (ModRegistrationRecord pin in _pinnedModApis)
            {
                if (pin == null || string.IsNullOrEmpty(pin.ModGuid)) continue;
                // The boxed release is a saved catalog, even when it first entered via an
                // automatically generated Embedded requirement. Neither losing that entry nor
                // changing owner/adapter lets an ordinary join substitute a different release.
                if (ModConsumable.IsCompatible(pin)) { pins.Add(pin); continue; }
                bool named = ConfigNames(cfg, pin.ModGuid);
                // The Embedded host rebuilds RequiredModGuids from installed mods. Losing a plugin is
                // not an explicit migration of old numeric items: an opaque pre-map pin or an exact
                // legacy map survives until the operator explicitly releases it.
                bool numeric = pin.PrefabFingerprint != 0 && (NativeContentAdmission.Legacy(pin) || OpaqueNativePin(pin));
                if ((pin.Flags & PinFollowsConfigFlag) != 0u && !named && !numeric) continue;
                // The host's installed version decides an Embedded world, so an update there must not lock the host out.
                if (named && !OpaqueNativePin(pin) && IsWorldHost?.Invoke(playerId) == true && incoming.TryGetValue(pin.ModGuid, out var hosted) &&
                    !ModRecordMatches(pin, hosted, out _) && (pin.PrefabFingerprint == 0) == (hosted.PrefabFingerprint == 0) &&
                    NativeContentAdmission.Legacy(pin) == NativeContentAdmission.Legacy(hosted) &&
                    !NativeContentAdmission.Legacy(pin) && (pin.PrefabFingerprint == 0 || (pin.Flags & NativeContentAdmission.CatalogAware) != 0) &&
                    !IsRunByAnotherPlayer(playerId, pin.ModId, out _)) continue;
                pins.Add(pin);
            }
            return pins;
        }

        /// <summary>Statuses for every reported mod that is not simply optional, inactive ones first.</summary>
        internal List<KeyValuePair<string, ModWorldStatus>> BuildWorldStatuses(
            ModCapabilityEntry[] capabilities, ModRegistrationRecord[] registrations, NegotiatedModApiEntry[] negotiated, ServerConfig cfg)
        {
            var byGuid = new Dictionary<string, ModWorldStatus>(StringComparer.OrdinalIgnoreCase);
            foreach (ModCapabilityEntry cap in capabilities ?? Array.Empty<ModCapabilityEntry>())
            {
                string guid = cap?.Guid?.Trim();
                if (string.IsNullOrEmpty(guid)) continue;
                bool required = ConfigNames(cfg, guid) ||
                    cfg?.PinFirstClientMods == true && Array.Exists(_pinnedCaps, p => string.Equals(p.Guid, guid, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(guid, CargoPriceGridProvider.EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase) && RequiresEconomyOverhaulAdapter(cfg);
                byGuid[guid] = required ? ModWorldStatus.Required : ModWorldStatus.Optional;
            }
            foreach (ModRegistrationRecord row in registrations ?? Array.Empty<ModRegistrationRecord>())
            {
                NegotiatedModApiEntry entry = row == null ? null : Array.Find(negotiated ?? Array.Empty<NegotiatedModApiEntry>(), e => e != null && e.ModId == row.ModId);
                if (entry != null) byGuid[ModIdHasher.NormalizeGuid(row.ModGuid)] = ModWorldPolicy.StatusFromFlags(entry.NegotiatedFlags);
            }
            if (ShipyardRigContinuity.WorldNeedsAdapter(_db))
                byGuid[ModCapabilityMap.ShipyardExpansionGuid] = ModWorldStatus.Required;
            var rows = new List<KeyValuePair<string, ModWorldStatus>>();
            foreach (ModWorldStatus wanted in new[] { ModWorldStatus.Inactive, ModWorldStatus.Required })
                foreach (var kv in byGuid)
                    if (kv.Value == wanted && rows.Count < ModScopeWire.MaxStatusRows) rows.Add(kv);
            return rows;
        }

        /// <summary>One operator message per mod for the lifetime of the server process.</summary>
        internal string DescribeNewInactive(ModRegistrationRecord row, ModCapabilityEntry[] capabilities)
        {
            if (!_inactiveLogged.Add(row.ModGuid)) return null;
            // RequiredModGuids compares the plugin version, which may differ from the registered one.
            ModCapabilityEntry cap = Array.Find(capabilities ?? Array.Empty<ModCapabilityEntry>(),
                c => string.Equals(c?.Guid?.Trim(), row.ModGuid, StringComparison.OrdinalIgnoreCase));
            string version = !string.IsNullOrWhiteSpace(cap?.Version) ? cap.Version.Trim() : row.ModVersion;
            string spec = string.IsNullOrEmpty(version) ? row.ModGuid : row.ModGuid + "@" + version;
            lock (_modApiLock)
                if ((IsRunByAnotherPlayer(Guid.Empty, row.ModId, out var running) && running.SchemaVersion != row.SchemaVersion) ||
                    (MatchesStateSchema != null && !MatchesStateSchema(row.ModId, row.SchemaVersion)))
                    return "Mod " + spec + " is inactive: schema v" + row.SchemaVersion +
                        " is incompatible with active players or existing world state. Use the matching schema; requiring this version does not migrate state.";
            return "Mod " + spec + " is inactive in this world. To enable it for everyone, add \"" + spec + "\" to RequiredModGuids.";
        }

        internal enum ModReleaseResult { NotPinned, InUse, Released }

        /// <summary>Forgets the stored requirement so the operator can drop or update a mod.</summary>
        internal ModReleaseResult ReleasePinnedMod(string guid)
        {
            lock (_modApiLock)
            {
                bool Named(string g) => string.Equals(g, guid, StringComparison.OrdinalIgnoreCase);
                bool api = Array.Exists(_pinnedModApis, p => Named(p.ModGuid));
                bool inventory = Array.Exists(_pinnedCaps, p => Named(p.Guid));
                if (!api && !inventory) return ModReleaseResult.NotPinned;
                if (IsRunByAnotherPlayer(Guid.Empty, ModIdHasher.ComputeModId(guid), out _)) return ModReleaseResult.InUse;
                _db.Sidecars.Remove(NativeWitnessKey(ModIdHasher.ComputeModId(guid)));
                _pinnedModApis = Array.FindAll(_pinnedModApis, p => !Named(p.ModGuid));
                _pinnedCaps = Array.FindAll(_pinnedCaps, p => !Named(p.Guid));
                SavePinnedCapabilities();
                return ModReleaseResult.Released;
            }
        }
    }
}
