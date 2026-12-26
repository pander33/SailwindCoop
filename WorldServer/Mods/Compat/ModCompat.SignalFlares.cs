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

        private bool ServerRequiresBoxedFlares(ServerConfig cfg) =>
            ExplicitlyRequiresBoxedFlares(cfg) || SharedCatalogRequires?.Invoke(ModConsumable.ModGuid) == true;

        // Invoked on startup under the exclusive world lock, before transport callbacks attach.
        // Whenever the server requires Signal Flares (via RequiredModGuids or ShareMods),
        // synchronize an existing SMC3 baseline automatically without bespoke opt-in flags.
        internal bool SyncRequiredSignalFlaresPin()
        {
            if (!ServerRequiresBoxedFlares(_config)) return false;
            lock (_modApiLock)
            {
                if (_activeSessionApis.Count != 0)
                    throw new InvalidOperationException("Signal Flares pin sync requires a stopped server.");

                string requestedVersion = null;
                foreach (var spec in _config.RequiredModGuids ?? new List<string>())
                {
                    if (string.IsNullOrWhiteSpace(spec)) continue;
                    ParseRequiredSpec(spec, out string guid, out string version);
                    if (!string.Equals(guid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(version)) continue;
                    if (!ModConsumable.IsBoxedVersion(version) || (requestedVersion != null && requestedVersion != version))
                        throw new InvalidDataException($"Set one supported RequiredModGuids version for Signal Flares ({ModConsumable.SupportedVersions}).");
                    requestedVersion = version;
                }

                // An uninitialized world gathers the first client's required set on join.
                if (!_db.Sidecars.TryGetValue(SidecarPinnedCaps, out var raw)) return false;
                if (raw == null || !EqualPinBytes(raw, SerializePinnedCapabilities()) ||
                    (!_hasPinnedModApis && _pinnedModApis.Length != 0) || (!_hasPinnedCaps && _pinnedCaps.Length != 0))
                    throw new InvalidDataException("Signal Flares pin sync needs an intact SMC3 mod baseline. Restore the backup first.");

                ModRegistrationRecord boxedPin = null;
                foreach (var pin in _pinnedModApis)
                {
                    if (pin.ModId != ModConsumable.ModId && !string.Equals(pin.ModGuid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (boxedPin != null || !ModConsumable.IsCompatible(pin))
                        throw new InvalidDataException("Cannot replace a conflicting pinned Signal Flares ModApi record.");
                    boxedPin = pin;
                }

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
                string target = requestedVersion ?? existing ?? ModConsumable.ModVersion;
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
            foreach (var spec in cfg?.RequiredModGuids ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(spec)) continue;
                ParseRequiredSpec(spec, out string guid, out string version);
                if (string.Equals(guid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase) && version != LegacySignalFlaresVersion) return true;
            }
            return false;
        }

        private static bool ValidateSignalFlaresRegistration(bool requireBoxedFlares, Dictionary<string, ModRegistrationRecord> incoming, ModCapabilityEntry[] capabilities, out string detail)
        {
            detail = "";
            if (incoming.TryGetValue(ModConsumable.ModGuid, out var row))
            {
                if (NativeContentAdmission.LiveFlares(row))
                {
                    if (!Array.Exists(capabilities ?? Array.Empty<ModCapabilityEntry>(), cap =>
                        string.Equals(cap?.Guid?.Trim(), ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase) &&
                        cap.Version != row.ModVersion)) return true;
                    detail = "Signal Flares inventory version does not match the live catalog registration.";
                    return false;
                }
                // Prior visual-only clients may still join worlds without boxed Signal Flares required.
                if (!requireBoxedFlares && row.SchemaVersion == 1 &&
                    row.Requirement == ModRequirementPolicy.ClientOptional &&
                    string.Equals(row.ModVersion, LegacySignalFlaresVersion, StringComparison.Ordinal))
                    return true; // An existing WorldCritical pin is always checked by the caller.
            }
            else if (!requireBoxedFlares) return true;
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
