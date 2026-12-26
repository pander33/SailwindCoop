using System;
using System.Globalization;

namespace SailwindCoop.Net
{
    // Existing SMC3/Mod API flag words. Old peers parse the same v149 packet but cannot certify a native map.
    internal static class NativeContentAdmission
    {
        internal const uint ExactLegacyMap = 0x4000u, LiveFlareStock = 0x8000u, CatalogAware = 0x10000u;
        internal const uint OwnedFlags = ExactLegacyMap | LiveFlareStock | CatalogAware | KemyNavigationWire.Flag;
        // Mode-0 offer only; never part of a live gameplay adapter or a persistent inventory pin.
        // Old servers never offer this bit, so even PinFirstClientMods never sees a synthetic plugin.
        internal const ulong SdkOffer = 1UL << 57;
        private const string SdkGuid = "com.sailwind.coop", SdkVersion = "native-catalog-v1";
        internal static bool SdkIdentity(string guid) => string.Equals(guid?.Trim(), SdkGuid, StringComparison.OrdinalIgnoreCase);
        internal static bool Certified(ModCapabilityEntry[] caps) => caps != null && Array.Exists(caps, c => c != null &&
            ((SdkIdentity(c.Guid) && c.Version == SdkVersion && c.FeatureFlags == SdkOffer) ||
             (caps.Length == HelloExtMsg.MaxCapabilities && !string.IsNullOrWhiteSpace(c.Guid) && !SdkIdentity(c.Guid) &&
              (c.FeatureFlags & SdkOffer) != 0)));
        internal static ModCapabilityEntry[] OfferCatalog(ModCapabilityEntry[] inventory, ModRegistrationRecord[] mods, ulong offer)
        {
            // The real co-op plugin is excluded from the mod inventory. Never let a collected row
            // claim this reserved identity, and never evict a real plugin to cram in our own proof.
            var rows = Array.FindAll(inventory ?? Array.Empty<ModCapabilityEntry>(), c => c != null && !SdkIdentity(c.Guid));
            if ((offer & SdkOffer) == 0 ||
                !Array.Exists(mods ?? Array.Empty<ModRegistrationRecord>(), r => r != null && (r.Flags & CatalogAware) != 0)) return rows;
            int n=rows.Length;
            if (n == HelloExtMsg.MaxCapabilities)
            {
                // All 128 inventory slots already occupied: use the same SDK-only bit on one
                // real entry. Per-GUID clamping strips it before any gameplay/inventory comparison.
                int i=Array.FindIndex(rows,c=>!string.IsNullOrWhiteSpace(c.Guid) &&
                    !c.Guid.StartsWith("com.sailwind.coop.",StringComparison.OrdinalIgnoreCase));
                if (i<0) i=0;
                var entry=rows[i];
                rows[i]=new ModCapabilityEntry { Guid=entry.Guid,Version=entry.Version,FeatureFlags=entry.FeatureFlags|SdkOffer };
                return rows;
            }
            Array.Resize(ref rows,n+1);
            rows[n]=new ModCapabilityEntry { Guid=SdkGuid, Version=SdkVersion, FeatureFlags=SdkOffer };
            return rows;
        }

        // A locally configured content package is dormant on a world that has no
        // operator-owned catalog. Never rewrite its requirement or clear its marker:
        // the complete declarations are still needed when importing/hosting a slot.
        internal static ModRegistrationRecord[] SelectRegistrationsForWorldContent(ModRegistrationRecord[] registrations, bool worldContent)
        {
            registrations = registrations ?? Array.Empty<ModRegistrationRecord>();
            return worldContent ? registrations : Array.FindAll(registrations, row =>
                row == null || (row.Flags & ModConsumable.WorldContentRegistrationFlag) == 0);
        }

        internal static bool Legacy(ModRegistrationRecord row) => row != null && (row.Flags & ExactLegacyMap) != 0;
        internal static bool LiveFlares(ModRegistrationRecord row) => ModConsumable.IsCompatible(row) &&
            (row.Flags & LiveFlareStock) != 0;

        // Stored only for registered maps referenced by an imported slot. Old servers
        // interpret the qualified version as a mismatch, never as unchecked compatibility.
        private const string MapQualifier = "native-map-v1:";
        internal static string ImportedMapSpec(string guid, uint map, string version) =>
            guid + "@" + MapQualifier + map.ToString("x8", CultureInfo.InvariantCulture) + ":" + (version ?? "");
        internal static bool ReadMapQualifier(string value, out uint map, out string version)
        {
            map = 0; version = "";
            if (value == null || !value.StartsWith(MapQualifier, StringComparison.Ordinal)) return false;
            int start = MapQualifier.Length;
            if (value.Length >= start + 9 && value[start + 8] == ':' &&
                uint.TryParse(value.Substring(start, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out map))
                version = value.Substring(start + 9);
            return true; // recognized malformed qualifier has map=0, which never authorizes a client
        }
        internal static bool MatchesMap(ModRegistrationRecord row, string guid, uint expected, string registeredVersion) =>
            expected != 0 && Legacy(row) && (row.Flags & CatalogAware) != 0 &&
            string.Equals(row.ModGuid?.Trim(), guid, StringComparison.OrdinalIgnoreCase) && row.ModId == ModIdHasher.ComputeModId(guid) &&
            (row.ModVersion ?? "") == registeredVersion && row.PrefabFingerprint == expected;

        internal static string ProjectedMapError(string[] specs, ModRegistrationRecord[] offered, NegotiatedModApiEntry[] grants)
        {
            foreach (string spec in specs ?? Array.Empty<string>())
            {
                int split = spec.IndexOf('@');
                string guid = spec.Substring(0, split);
                const uint exact = ExactLegacyMap | 0x100u;
                if (!ReadMapQualifier(spec.Substring(split + 1), out uint expected, out string version) ||
                    !Array.Exists(offered ?? Array.Empty<ModRegistrationRecord>(), row => MatchesMap(row, guid, expected, version)) ||
                    !Array.Exists(grants ?? Array.Empty<NegotiatedModApiEntry>(), e => e != null && e.ModId == ModIdHasher.ComputeModId(guid) &&
                        (e.NegotiatedFlags & (exact | 0x200u)) == exact))
                    return "This world contains native items for " + guid + ". Verify its exact catalog and require it on the server before joining.";
            }
            return null;
        }

        // Older servers can label even a world's *actual* imported items optional. At the final cut
        // reject only projections that really contain these IDs, before writing or loading any save.
        internal static string ProjectionError(bool navigation, bool flares, ModRegistrationRecord[] current, NegotiatedModApiEntry[] grants)
        {
            if (navigation && (!KemyNavigationWire.AllowsImport(grants) ||
                !Array.Exists(current ?? Array.Empty<ModRegistrationRecord>(), KemyNavigationWire.Matches)))
                return "This world contains Kemy's Navigation Tools. Update the server and install the matching navigation DLL and assets before joining.";
            const uint stock = LiveFlareStock | ModConsumable.NegotiatedFlag | 0x100u;
            if (flares && (!Array.Exists(grants ?? Array.Empty<NegotiatedModApiEntry>(), e => e != null && e.ModId == ModConsumable.ModId &&
                e.SchemaVersion == ModConsumable.Schema && (e.NegotiatedFlags & (stock | 0x200u)) == stock) ||
                !Array.Exists(current ?? Array.Empty<ModRegistrationRecord>(), LiveFlares)))
                return "This world contains Signal Flares supplies. Update the server and reload all eight matching templates before joining.";
            return null;
        }

        internal static bool ConfirmGrant(ModRegistrationRecord[] offered, ModRegistrationRecord[] current,
            NegotiatedModApiEntry[] granted, out string error)
        {
            foreach (var e in granted ?? Array.Empty<NegotiatedModApiEntry>())
            {
                if (e == null || (e.NegotiatedFlags & 0x200u) != 0) continue; // inactive never projects this content
                var expected = Array.Find(offered ?? Array.Empty<ModRegistrationRecord>(), r => r != null && r.ModId == e.ModId);
                var now = Array.Find(current ?? Array.Empty<ModRegistrationRecord>(), r => r != null && r.ModId == e.ModId);
                uint proof = 0;
                if (e.ModId == ModConsumable.ModId && ((e.NegotiatedFlags & ModConsumable.NegotiatedFlag) != 0 ||
                    (expected?.SchemaVersion == ModConsumable.Schema && (e.NegotiatedFlags & 0x100u) != 0)))
                    proof = LiveFlareStock;
                else if (e.ModId == KemyNavigationWire.ModId && (e.NegotiatedFlags & 0x100u) != 0)
                    proof = KemyNavigationWire.Flag;
                else if ((e.NegotiatedFlags & ModConsumable.WorldContentNegotiatedFlag) != 0 ||
                    (expected != null && (expected.Flags & ModConsumable.WorldContentRegistrationFlag) != 0))
                    proof = ModConsumable.WorldContentRegistrationFlag;
                else if (Legacy(expected) && (e.NegotiatedFlags & 0x100u) != 0)
                    proof = ExactLegacyMap;
                if (proof != 0 && ((e.NegotiatedFlags & proof) == 0 ||
                    (proof == LiveFlareStock && (e.NegotiatedFlags & ModConsumable.NegotiatedFlag) == 0) || expected == null || now == null ||
                    expected.PrefabFingerprint == 0 || now.PrefabFingerprint != expected.PrefabFingerprint ||
                    (proof == ModConsumable.WorldContentRegistrationFlag &&
                        ((e.NegotiatedFlags & ModConsumable.WorldContentNegotiatedFlag) == 0 ||
                         e.SchemaVersion != expected.SchemaVersion || now.SchemaVersion != expected.SchemaVersion ||
                         now.ConfigFingerprint != expected.ConfigFingerprint || now.ModVersion != expected.ModVersion ||
                         now.ModGuid != expected.ModGuid || now.Requirement != expected.Requirement ||
                         e.Requirement != expected.Requirement)) ||
                    (expected.Flags & proof) == 0 || (now.Flags & proof) == 0))
                {
                    error = "Cannot verify the native item catalog for " + (expected?.DisplayName ?? "this world") +
                        ". Update the co-op server and install the matching mod and assets before joining.";
                    return false;
                }
            }
            error = ""; return true;
        }
    }
}
