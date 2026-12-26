using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        private const string LegacySignalFlaresVersion = "1.0.0";
        internal bool HasPinnedModApis => _hasPinnedModApis;

        // Invoked under the exclusive world lock, before any transport callbacks are attached.
        // No incoming handshake, console reload or connected peer can authorize a migration.
        internal bool ApplySignalFlaresConsumablesMigration()
        {
            if (!_config.AddSignalFlaresConsumablesToWorld) return false;
            lock (_modApiLock)
            {
                if (_activeSessionApis.Count != 0)
                    throw new InvalidOperationException("Signal Flares migration requires a stopped server.");

                string requestedVersion = null;
                foreach (var spec in _config.RequiredModGuids ?? new List<string>())
                {
                    if (string.IsNullOrWhiteSpace(spec)) continue;
                    ParseRequiredSpec(spec, out string guid, out string version);
                    if (!string.Equals(guid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(version)) continue;
                    if (!ModConsumable.IsBoxedVersion(version) || (requestedVersion != null && requestedVersion != version))
                        throw new InvalidDataException($"Set one exact RequiredModGuids version for Signal Flares ({ModConsumable.SupportedVersions}) before migrating.");
                    requestedVersion = version;
                }

                string operatorTarget = _config.SignalFlaresConsumablesTargetVersion;
                if (string.IsNullOrEmpty(operatorTarget)) operatorTarget = null;
                if (operatorTarget != null && (!ModConsumable.IsBoxedVersion(operatorTarget) ||
                    (requestedVersion != null && requestedVersion != operatorTarget)))
                    throw new InvalidDataException($"SignalFlaresConsumablesTargetVersion must be {ModConsumable.SupportedVersions} and match any exact RequiredModGuids entry.");

                // An uninitialized world must still gather the *entire* first client's required set.
                // ValidateSignalFlaresRegistration requires the catalog on that first join as well.
                if (!_db.Sidecars.TryGetValue(SidecarPinnedCaps, out var raw)) return false;
                // The ordinary sidecar reader can recover partial older data. Never overwrite such
                // a baseline as part of this targeted opt-in: the complete SMC3 must round-trip.
                if (raw == null || !EqualPinBytes(raw, SerializePinnedCapabilities()) ||
                    (!_hasPinnedModApis && _pinnedModApis.Length != 0) || (!_hasPinnedCaps && _pinnedCaps.Length != 0))
                    throw new InvalidDataException("Signal Flares migration needs an intact SMC3 mod baseline. Restore the backup first.");

                ModRegistrationRecord boxedPin = null;
                foreach (var pin in _pinnedModApis)
                {
                    if (pin.ModId != ModConsumable.ModId && !string.Equals(pin.ModGuid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (boxedPin != null || !ModConsumable.IsCompatible(pin))
                        throw new InvalidDataException("Cannot replace a conflicting pinned Signal Flares ModApi record.");
                    boxedPin = pin;
                }

                // An SMC3 may also carry a strict inventory pin. Validate both before changing either.
                ModCapabilityEntry inventory = null;
                foreach (var cap in _pinnedCaps)
                {
                    if (!string.Equals(cap.Guid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase)) continue;
                    if (inventory != null || cap.FeatureFlags != 0 ||
                        (cap.Version != LegacySignalFlaresVersion && !ModConsumable.IsBoxedVersion(cap.Version)))
                        throw new InvalidDataException("Cannot replace a conflicting pinned Signal Flares capability.");
                    inventory = cap;
                }
                string boxedInventory = inventory != null && ModConsumable.IsBoxedVersion(inventory.Version) ? inventory.Version : null;
                if (boxedPin != null && inventory != null && boxedPin.ModVersion != inventory.Version)
                    throw new InvalidDataException("The saved Signal Flares catalog and inventory versions disagree; restore a matching baseline.");
                string existing = boxedPin?.ModVersion ?? boxedInventory;
                // Embedded derives RequiredModGuids from installed mods each start. Even an exact entry
                // plus the legacy startup flag is not an operator decision to replace an existing boxed pin.
                if (existing != null && operatorTarget == null && requestedVersion != null && requestedVersion != existing)
                    throw new InvalidDataException($"Signal Flares is pinned to {existing}. After backing up the world, set SignalFlaresConsumablesTargetVersion to {requestedVersion} to migrate it.");
                string target = operatorTarget ?? existing ?? requestedVersion ?? ModConsumable.ModVersion;
                if (existing == ModConsumable.ModVersion && target == ModConsumable.PreviousBoxedVersion)
                    throw new InvalidDataException("Restore the complete matching backup to roll back Signal Flares.");
                bool append = _hasPinnedModApis && boxedPin == null;
                if (!append && (boxedPin == null || boxedPin.ModVersion == target) &&
                    (inventory == null || inventory.Version == target)) return false;
                if (append && _pinnedModApis.Length >= HelloExtMsg.MaxClientModApis)
                    throw new InvalidDataException("ModApi baseline is full. Signal Flares cannot be added.");
                if (append)
                {
                    Array.Resize(ref _pinnedModApis, _pinnedModApis.Length + 1);
                    _pinnedModApis[_pinnedModApis.Length - 1] = new ModRegistrationRecord
                    {
                        ModGuid = ModConsumable.ModGuid, DisplayName = "Signal Flares", ModVersion = target,
                        ModId = ModConsumable.ModId, SchemaVersion = ModConsumable.Schema,
                        Requirement = ModRequirementPolicy.WorldCritical, ConfigFingerprint = ModConsumable.ConfigFingerprint,
                        PrefabFingerprint = ModConsumable.PrefabFingerprint,
                    };
                }
                else if (boxedPin != null) boxedPin.ModVersion = target;
                if (inventory != null) inventory.Version = target;
                SavePinnedCapabilities();
                return true;
            }
        }

        private static bool ExplicitlyRequiresBoxedFlares(ServerConfig cfg)
        {
            foreach (var spec in cfg.RequiredModGuids ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(spec)) continue;
                ParseRequiredSpec(spec, out string guid, out string version);
                if (string.Equals(guid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase) && version != LegacySignalFlaresVersion) return true;
            }
            return false;
        }

        private static bool ValidateSignalFlaresRegistration(ServerConfig cfg, Dictionary<string, ModRegistrationRecord> incoming, ModCapabilityEntry[] capabilities, out string detail)
        {
            detail = "";
            if (incoming.TryGetValue(ModConsumable.ModGuid, out var row))
            {
                if (NativeContentAdmission.LiveFlares(row))
                {
                    if (cfg.AddSignalFlaresConsumablesToWorld && !string.IsNullOrEmpty(cfg.SignalFlaresConsumablesTargetVersion) &&
                        row.ModVersion != cfg.SignalFlaresConsumablesTargetVersion)
                    {
                        detail = "This world requires Signal Flares " + cfg.SignalFlaresConsumablesTargetVersion + ".";
                        return false;
                    }
                    if (!Array.Exists(capabilities ?? Array.Empty<ModCapabilityEntry>(), cap =>
                        string.Equals(cap?.Guid?.Trim(), ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase) &&
                        cap.Version != row.ModVersion)) return true;
                    detail = "Signal Flares inventory version does not match the live catalog registration.";
                    return false;
                }
                // Prior visual-only clients may still join worlds without the boxed-item pin.
                if (!cfg.AddSignalFlaresConsumablesToWorld && row.SchemaVersion == 1 &&
                    row.Requirement == ModRequirementPolicy.ClientOptional &&
                    string.Equals(row.ModVersion, LegacySignalFlaresVersion, StringComparison.Ordinal))
                    return true; // An existing WorldCritical pin is always checked by the caller.
            }
            else if (!cfg.AddSignalFlaresConsumablesToWorld) return true;
            detail = $"Signal Flares requires {ModConsumable.SupportedVersions} for boxed items (WorldCritical, schema {ModConsumable.Schema}).";
            return false;
        }

        private static bool EqualPinBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }
    }
}
