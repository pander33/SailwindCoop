using System;

namespace SailwindCoop.Net
{
    // Existing SMC3/Mod API flag words. Old peers parse the same v149 packet but cannot certify a native map.
    internal static class NativeContentAdmission
    {
        internal const uint ExactLegacyMap = 0x4000u, LiveFlareStock = 0x8000u, CatalogAware = 0x10000u;
        internal const uint OwnedFlags = ExactLegacyMap | LiveFlareStock | CatalogAware | KemyNavigationWire.Flag;
        internal static bool Legacy(ModRegistrationRecord row) => row != null && (row.Flags & ExactLegacyMap) != 0;
        internal static bool LiveFlares(ModRegistrationRecord row) => ModConsumable.IsCompatible(row) &&
            (row.Flags & LiveFlareStock) != 0;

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
                var expected = Array.Find(offered ?? Array.Empty<ModRegistrationRecord>(), r => r.ModId == e.ModId);
                var now = Array.Find(current ?? Array.Empty<ModRegistrationRecord>(), r => r.ModId == e.ModId);
                uint proof = 0;
                if (e.ModId == ModConsumable.ModId && ((e.NegotiatedFlags & ModConsumable.NegotiatedFlag) != 0 ||
                    (expected?.SchemaVersion == ModConsumable.Schema && (e.NegotiatedFlags & 0x100u) != 0)))
                    proof = LiveFlareStock;
                else if (e.ModId == KemyNavigationWire.ModId && (e.NegotiatedFlags & 0x100u) != 0)
                    proof = KemyNavigationWire.Flag;
                else if (Legacy(expected) && (e.NegotiatedFlags & 0x100u) != 0)
                    proof = ExactLegacyMap;
                if (proof != 0 && ((e.NegotiatedFlags & proof) == 0 ||
                    (proof == LiveFlareStock && (e.NegotiatedFlags & ModConsumable.NegotiatedFlag) == 0) || expected == null || now == null ||
                    expected.PrefabFingerprint == 0 || now.PrefabFingerprint != expected.PrefabFingerprint ||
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
