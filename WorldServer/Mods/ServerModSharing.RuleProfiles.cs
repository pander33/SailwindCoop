using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class ServerModSharing
    {
        // Per running world. Explicit .cfg / Embedded host settings are proof sources; only a required
        // or enforced standalone mod with no source uses first successful admission. Never pin a
        // random vanilla default. Persistence across a restart is opt-in through client_configs.
        private readonly Dictionary<string, string> _approvedRuleProfiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal ModSetting[] PrepareRuleOffers(HelloExtMsg hello, ServerModCatalogSnapshot catalog, out List<ModSetting> source)
        {
            source = null;
            var offers = new List<ModSetting>(2);
            foreach (string guid in DedicatedManifestMeta.RuleProfileGuids)
            {
                if (!Array.Exists(hello?.Capabilities ?? Array.Empty<ModCapabilityEntry>(), c => c != null &&
                    string.Equals(c.Guid?.Trim(), guid, StringComparison.OrdinalIgnoreCase))) continue;
                bool listed = Array.Exists(catalog?.Entries ?? Array.Empty<ModEntry>(), e => e?.Plugins != null &&
                    Array.Exists(e.Plugins, p => string.Equals(p?.Guid, guid, StringComparison.OrdinalIgnoreCase)));
                bool required = _config.RequiredModGuids != null && _config.RequiredModGuids.Exists(spec => {
                    if (string.IsNullOrWhiteSpace(spec)) return false;
                    ServerModCompatCoordinator.ParseRequiredSpec(spec, out string name, out _);
                    return string.Equals(name, guid, StringComparison.OrdinalIgnoreCase);
                });
                bool embedded = _hasExplicitSource && _explicitSettingsProvider != null;
                string dir = !embedded ? ResolveClientConfigsDirectory() : null;
                bool file = !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, guid + ".cfg"));
                if (source == null) source = ReadSimulationSettings();
                bool rows = source.Exists(r => string.Equals(r?.Guid, guid, StringComparison.OrdinalIgnoreCase));
                // Standalone config files alone are advisory (existing EnforceSimulationConfigs contract).
                // Embedded's actual host rules, not a random guest-only optional mod, define shared simulation.
                if (!required && !_config.EnforceSimulationConfigs &&
                    !(embedded && (listed || rows)) && !(listed && _config.AutoRequireSharedClientMods)) continue;

                bool explicitSource = file || rows || (embedded && (listed || required));
                _approvedRuleProfiles.TryGetValue(guid, out string approved);
                string expected = explicitSource ? ModCatalog.RuleDigest(guid, source) ?? DedicatedManifestMeta.InvalidRuleProfile :
                    approved ?? DedicatedManifestMeta.FirstRuleProfile;
                if (approved != null && expected != approved) expected = DedicatedManifestMeta.InvalidRuleProfile;
                offers.Add(new ModSetting { Guid = DedicatedManifestMeta.MetaGuid, Section = DedicatedManifestMeta.Section,
                    Key = DedicatedManifestMeta.RuleProfileKey + guid, Value = expected });
            }
            return offers.Count == 0 ? null : offers.ToArray();
        }

        // Serialized WorldServer admission rechecks even two simultaneous first-use offers. No partial
        // pin if the second mod, authentication, required content, or another admission gate fails.
        internal string RuleProofProblem(ModSetting[] offers, ModRegistrationRecord[] proof)
        {
            if (offers == null || offers.Length == 0) return null;
            if (proof == null || proof.Length != offers.Length) return "This world requires verified simulation settings. Update Sailwind Co-op and reconnect.";
            foreach (var offered in offers)
            {
                string guid = offered.Key.Substring(DedicatedManifestMeta.RuleProfileKey.Length);
                var p = Array.Find(proof, r => r?.ModGuid == ModSyncResultMsg.RuleProofPrefix + guid);
                if (p?.ModVersion != "1" || !DedicatedManifestMeta.IsRuleDigest(p.DisplayName) ||
                    (offered.Value != DedicatedManifestMeta.FirstRuleProfile && p.DisplayName != offered.Value) ||
                    (_approvedRuleProfiles.TryGetValue(guid, out string approved) && p.DisplayName != approved))
                    return "Cannot verify the shared settings for " + guid + ". Match the host config, then restart and reconnect.";
            }
            return null;
        }

        internal void CommitRuleProof(ModSetting[] offers, ModRegistrationRecord[] proof)
        {
            if (offers == null) return;
            foreach (var row in offers)
            {
                string guid = row.Key.Substring(DedicatedManifestMeta.RuleProfileKey.Length);
                _approvedRuleProfiles[guid] = Array.Find(proof, p => p?.ModGuid == ModSyncResultMsg.RuleProofPrefix + guid).DisplayName;
            }
        }
    }
}
