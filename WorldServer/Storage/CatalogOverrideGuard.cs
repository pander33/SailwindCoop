using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace SailwindCoop.WorldServer
{
    public sealed class CatalogOverrideSummary
    {
        public string ItemsDigestHex = "";
        public string VesselsDigestHex = "";
        public string PortsDigestHex = "";
        public string SailsDigestHex = "";
        public string CombinedPinHex = "";
        public string[] Issues = Array.Empty<string>();

        public bool HasAnyOverride =>
            !string.IsNullOrEmpty(ItemsDigestHex) ||
            !string.IsNullOrEmpty(VesselsDigestHex) ||
            !string.IsNullOrEmpty(PortsDigestHex) ||
            !string.IsNullOrEmpty(SailsDigestHex);
    }

    /// <summary>
    /// Computes deterministic SHA-256 digests across operator catalog overrides
    /// (<c>items-catalog</c>, <c>vessels-catalog</c>, <c>port-berths</c>, <c>sails-catalog</c>)
    /// and validates cross-catalog invariants at server startup.
    /// </summary>
    public static class CatalogOverrideGuard
    {
        public const string SidecarCatalogOverridesPin = "compat:catalog_overrides_pin";

        public static string ComputeSha256Hex(byte[] data)
        {
            if (data == null || data.Length == 0) return "";
            using (var sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(data);
                var sb = new StringBuilder(digest.Length * 2);
                for (int i = 0; i < digest.Length; i++)
                    sb.Append(digest[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static CatalogOverrideSummary ValidateAndSummarize(
            ItemCatalogService items,
            VesselCatalogService vessels,
            PortCatalogService ports,
            SailCatalogService sails,
            Action<string> log = null)
        {
            var summary = new CatalogOverrideSummary
            {
                ItemsDigestHex = items?.OverrideDigestHex ?? "",
                VesselsDigestHex = vessels?.OverrideDigestHex ?? "",
                PortsDigestHex = ports?.OverrideDigestHex ?? "",
                SailsDigestHex = sails?.OverrideDigestHex ?? "",
            };

            var issues = new List<string>();
            if (sails != null && items != null)
            {
                List<SailCatalogEntry> allSails = sails.GetAllSails();
                for (int i = 0; i < allSails.Count; i++)
                {
                    SailCatalogEntry sail = allSails[i];
                    if (items.TryGetItem(sail.SailPrefabIndex, out ItemCatalogEntry itemEntry))
                    {
                        issues.Add("Sail prefab #" + sail.SailPrefabIndex + " ('" + sail.Name +
                            "') collides with item catalog prefab '" + itemEntry.Name + "'.");
                    }
                }
            }

            if (summary.HasAnyOverride)
            {
                string canonical = "items:" + summary.ItemsDigestHex +
                    "|vessels:" + summary.VesselsDigestHex +
                    "|ports:" + summary.PortsDigestHex +
                    "|sails:" + summary.SailsDigestHex;
                summary.CombinedPinHex = ComputeSha256Hex(Encoding.UTF8.GetBytes(canonical));
            }

            summary.Issues = issues.ToArray();
            if (issues.Count > 0 && log != null)
            {
                for (int i = 0; i < issues.Count; i++)
                    log("[CatalogOverrideGuard][WARN] " + issues[i]);
            }
            return summary;
        }

        public static void ReconcileWorldPin(WorldDatabase db, CatalogOverrideSummary summary, Action<string> log = null, bool readOnly = false)
        {
            if (db == null || summary == null) return;
            string current = summary.CombinedPinHex ?? "";
            string prior = "";
            if (db.Sidecars.TryGetValue(SidecarCatalogOverridesPin, out byte[] raw) && raw != null && raw.Length > 0)
                prior = Encoding.UTF8.GetString(raw);

            if (!string.IsNullOrEmpty(prior) && !string.Equals(prior, current, StringComparison.Ordinal))
            {
                log?.Invoke("[CatalogOverrideGuard][WARN] World catalog override pin changed (" +
                    prior.Substring(0, Math.Min(12, prior.Length)) + " -> " +
                    (string.IsNullOrEmpty(current) ? "none" : current.Substring(0, Math.Min(12, current.Length))) +
                    "). Verify clients have matching catalog overrides.");
            }

            if (readOnly)
                return;

            if (string.IsNullOrEmpty(current))
                db.Sidecars.Remove(SidecarCatalogOverridesPin);
            else
                db.Sidecars[SidecarCatalogOverridesPin] = Encoding.UTF8.GetBytes(current);
        }
    }
}
