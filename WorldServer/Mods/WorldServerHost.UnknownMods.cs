using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        /// <summary>
        /// The player's mods that nobody vouches for: not known to this build, not using the Mod API, not
        /// required, pinned or shared by this server and not approved by its operator. The server sees only names
        /// and versions, so this says that a mod is unchecked, not that it is incompatible.
        /// </summary>
        private List<ModCapabilityEntry> FindUnknownMods(HelloExtMsg hello, ServerModCatalogSnapshot catalog)
        {
            var unknown = new List<ModCapabilityEntry>();
            foreach (ModCapabilityEntry cap in hello?.Capabilities ?? Array.Empty<ModCapabilityEntry>())
            {
                string guid = cap?.Guid?.Trim();
                if (string.IsNullOrEmpty(guid) || KnownMods.Contains(guid) ||
                    ServerModCompatCoordinator.ConfigNames(Config, guid) ||
                    ModCompat?.RequiresPinnedMod(Config, guid) == true ||
                    Config.ApprovedModGuids?.Exists(g => SameGuid(g, guid)) == true ||
                    Array.Exists(hello.ClientModApis ?? Array.Empty<ModRegistrationRecord>(), r => SameGuid(r?.ModGuid, guid)) ||
                    Array.Exists(catalog?.Entries ?? Array.Empty<ModEntry>(), e => e?.Plugins != null &&
                        Array.Exists(e.Plugins, p => SameGuid(p?.Guid, guid))) ||
                    unknown.Exists(u => SameGuid(u.Guid, guid))) continue;
                unknown.Add(new ModCapabilityEntry { Guid = guid, Version = cap.Version ?? "" });
            }
            return unknown;
        }

        /// <summary>Null when the policy lets these mods in. The owner of an Embedded world is never
        /// locked out of it by their own mods.</summary>
        private string UnknownModRefusal(Guid playerId, List<ModCapabilityEntry> unknown)
        {
            if (unknown.Count == 0 || Config.UnknownModPolicy != ServerConfig.UnknownModsRefuse ||
                HasEmbeddedOwner(playerId)) return null;
            // The advice comes first: the transport keeps only the start of a long text.
            return DedicatedManifestMeta.UnknownModRefusal + DescribeUnknownMods(unknown);
        }

        private static string DescribeUnknownMods(List<ModCapabilityEntry> unknown)
        {
            const int shown = 12;
            string text = string.Join(", ", UnknownModLabels(unknown).GetRange(0, Math.Min(shown, unknown.Count)).ToArray());
            return unknown.Count > shown ? text + " and " + (unknown.Count - shown) + " more" : text;
        }

        private static List<string> UnknownModLabels(List<ModCapabilityEntry> unknown) =>
            unknown.ConvertAll(m => SanitizeForLog((m.Guid + " " + m.Version).Trim(), 200));

        private static bool SameGuid(string a, string b) =>
            string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
