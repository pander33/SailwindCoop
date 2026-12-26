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

                foreach (var spec in _config.RequiredModGuids ?? new List<string>())
                {
                    if (string.IsNullOrWhiteSpace(spec)) continue;
                    ParseRequiredSpec(spec, out string guid, out string version);
                    if (string.Equals(guid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(version) && version != ModConsumable.ModVersion)
                        throw new InvalidDataException($"Update RequiredModGuids for Signal Flares to {ModConsumable.ModVersion} before migrating.");
                }

                // An uninitialized world must still gather the *entire* first client's required set.
                // ValidateSignalFlaresRegistration requires the catalog on that first join as well.
                if (!_db.Sidecars.TryGetValue(SidecarPinnedCaps, out var raw)) return false;
                // The ordinary sidecar reader can recover partial older data. Never overwrite such
                // a baseline as part of this targeted opt-in: the complete SMC3 must round-trip.
                if (raw == null || !EqualPinBytes(raw, SerializePinnedCapabilities()) ||
                    (!_hasPinnedModApis && _pinnedModApis.Length != 0) || (!_hasPinnedCaps && _pinnedCaps.Length != 0))
                    throw new InvalidDataException("Signal Flares migration needs an intact SMC3 mod baseline. Restore the backup first.");

                bool alreadyPinned = false;
                foreach (var pin in _pinnedModApis)
                {
                    if (pin.ModId != ModConsumable.ModId && !string.Equals(pin.ModGuid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (alreadyPinned || !ModConsumable.IsCompatible(pin))
                        throw new InvalidDataException("Cannot replace a conflicting pinned Signal Flares ModApi record.");
                    alreadyPinned = true;
                }

                // The old optional v1 client may also appear in PinFirstClientMods' separate
                // BepInEx list. Upgrade that exact version only; never remove any capability.
                int legacyIndex = -1;
                bool foundCapability = false;
                for (int i = 0; i < _pinnedCaps.Length; i++)
                {
                    var cap = _pinnedCaps[i];
                    if (!string.Equals(cap.Guid, ModConsumable.ModGuid, StringComparison.OrdinalIgnoreCase)) continue;
                    if (foundCapability || cap.FeatureFlags != 0 || (cap.Version != LegacySignalFlaresVersion && cap.Version != ModConsumable.ModVersion))
                        throw new InvalidDataException($"Conflicting pinned Signal Flares capability. Migration supports {LegacySignalFlaresVersion} to {ModConsumable.ModVersion}.");
                    foundCapability = true;
                    if (cap.Version == "1.0.0") legacyIndex = i;
                }

                bool append = _hasPinnedModApis && !alreadyPinned;
                if (!append && legacyIndex < 0) return false;
                if (append && _pinnedModApis.Length >= HelloExtMsg.MaxClientModApis)
                    throw new InvalidDataException("ModApi baseline is full. Signal Flares cannot be added.");
                if (append)
                {
                    Array.Resize(ref _pinnedModApis, _pinnedModApis.Length + 1);
                    _pinnedModApis[_pinnedModApis.Length - 1] = new ModRegistrationRecord
                    {
                        ModGuid = ModConsumable.ModGuid, DisplayName = "Signal Flares", ModVersion = ModConsumable.ModVersion,
                        ModId = ModConsumable.ModId, SchemaVersion = ModConsumable.Schema,
                        Requirement = ModRequirementPolicy.WorldCritical, ConfigFingerprint = ModConsumable.ConfigFingerprint,
                        PrefabFingerprint = ModConsumable.PrefabFingerprint,
                    };
                }
                if (legacyIndex >= 0) _pinnedCaps[legacyIndex].Version = ModConsumable.ModVersion;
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

        private bool ValidateSignalFlaresRegistration(Dictionary<string, ModRegistrationRecord> incoming, out string detail)
        {
            detail = "";
            if (incoming.TryGetValue(ModConsumable.ModGuid, out var row))
            {
                if (NativeContentAdmission.LiveFlares(row)) return true;
                // Prior visual-only clients may still join worlds without the boxed-item pin.
                if (!_config.AddSignalFlaresConsumablesToWorld && row.SchemaVersion == 1 &&
                    row.Requirement == ModRequirementPolicy.ClientOptional &&
                    string.Equals(row.ModVersion, LegacySignalFlaresVersion, StringComparison.Ordinal))
                    return true; // An existing WorldCritical pin is always checked by the caller.
            }
            else if (!_config.AddSignalFlaresConsumablesToWorld) return true;
            detail = $"Signal Flares requires {ModConsumable.ModVersion} for boxed items (WorldCritical, schema {ModConsumable.Schema}).";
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
