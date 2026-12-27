using System;
using System.Linq;

namespace SailwindCoop.Net
{
    // Fixed, typed conveniences only. The server continues to validate and create
    // through catalog.spawn; no extra mutation endpoint or sequence executor.
    internal static class AdminLabPresets
    {
        internal const string Action = "lab.presets";
        internal const string Oakum = "vanilla:oakum", Charts = "vanilla:chart-115";
        internal const byte Count = 3;

        // Prefer the qualified LAB action. Older servers may expose only the
        // legacy storm path, which must be clearly labelled unverified.
        internal static string WeatherGuidePage(Func<string,bool> hasAction)
        {
            if (hasAction == null) return null;
            if (hasAction(AdminWeatherWire.Read) && hasAction(AdminWeatherWire.VerifiedStorm)) return AdminWeatherWire.Read;
            if (hasAction("env.status") && hasAction("env.storm")) return "env.status";
            return null;
        }
        internal static AdminSpawnCatalogEntry Find(AdminSpawnCatalogEntry[] rows, string key)
        {
            if (key != Oakum && key != Charts || rows == null) return null;
            var matches = rows.Where(e => e != null && e.Key == key).ToArray();
            if (matches.Length != 1) return null;
            var row = matches[0];
            int expected = key == Oakum ? NativeCaulkCatalog.OakumPrefab : 115;
            return row.CanSpawn && row.Kind == AdminSpawnKind.Item && row.Provider == "vanilla" &&
                row.NativeId == expected ? row : null;
        }

        internal static AdminSpawnInput Input(AdminSpawnCatalogEntry row)
        {
            if (row == null || Find(new[] { row }, row.Key) == null) return null;
            return new AdminSpawnInput { Key = row.Key, Count = Count, Owner = AdminSpawnOwner.Public };
        }

        internal static bool MatchesShorePreview(AdminSpawnPreview preview, AdminSpawnInput input) =>
            preview != null && input != null && preview.Key == input.Key && preview.VesselId == Guid.Empty &&
            preview.Generation == 0 && preview.Owner == input.Owner && input.Owner == AdminSpawnOwner.Public &&
            input.Count == Count && preview.Positions != null && preview.Positions.Length == Count;
    }
}
