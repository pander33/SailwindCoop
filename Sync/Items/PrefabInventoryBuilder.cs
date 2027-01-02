using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static class PrefabInventoryBuilder
    {
        internal const string ModdingHelperGuid = "com.app24.sailwindmoddinghelper";
        internal const string CoopPluginGuid = "com.sailwind.coop";

        internal sealed class Row
        {
            internal int Slot, SavedId;
            internal string Component, Name, Owner, OwnerName;
        }

        internal static bool IsIgnoredOwner(string guid) =>
            string.IsNullOrWhiteSpace(guid) ||
            string.Equals(guid.Trim(), ModdingHelperGuid, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(guid.Trim(), CoopPluginGuid, StringComparison.OrdinalIgnoreCase);

        internal static string ResolvePatchOwner(
            IEnumerable<string> assemblyOwners,
            string patchOwner,
            Func<string, string> resolveInstalledGuid)
        {
            var asmOwners = (assemblyOwners ?? Array.Empty<string>())
                .Where(g => !IsIgnoredOwner(g))
                .Select(g => g.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (asmOwners.Length == 1) return asmOwners[0];

            string canonicalOwner = "";
            if (!IsIgnoredOwner(patchOwner) && resolveInstalledGuid != null)
            {
                string resolved = resolveInstalledGuid(patchOwner.Trim());
                if (!IsIgnoredOwner(resolved))
                    canonicalOwner = resolved.Trim();
            }

            if (asmOwners.Length > 1)
                return !string.IsNullOrEmpty(canonicalOwner) &&
                       asmOwners.Any(g => string.Equals(g, canonicalOwner, StringComparison.OrdinalIgnoreCase))
                    ? canonicalOwner
                    : "";

            return canonicalOwner;
        }

        internal static string Owner(string registered, IEnumerable<string> components, IEnumerable<string> patches, string observed = null)
        {
            if (!string.IsNullOrWhiteSpace(registered)) return registered.Trim();
            var componentOwner = SingleOwner(components);
            if (!string.IsNullOrEmpty(componentOwner)) return componentOwner;
            // Only a missing observation (null) permits guessing from the remaining patches.
            if (observed != null && string.IsNullOrWhiteSpace(observed)) return "";
            if (!IsIgnoredOwner(observed))
                return observed.Trim();
            return SingleOwner(patches);
        }

        private static string SingleOwner(IEnumerable<string> source)
        {
            var candidates = (source ?? Array.Empty<string>())
                .Where(g => !IsIgnoredOwner(g))
                .Select(g => g.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            return candidates.Length == 1 ? candidates[0] : "";
        }

        private static string Label(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int n = Math.Min(64, s.Length);
            if (char.IsHighSurrogate(s[n - 1])) n--;
            return new string(s.Take(n).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        }

        // A compatibility alias is a second directory slot pointing at the exact
        // same template whose SaveablePrefab already names its canonical slot.
        // It is not a second saved item ID, and must not change admission or be
        // advertised as a late item when a vendor registers it before LoadGame.
        // Distinct templates (even identical metadata), missing canonical entries,
        // invalid IDs and unverified aliases stay in the ordinary strict catalog.
        internal static bool IsCanonicalAlias<T>(T[] directory, int slot, int savedId) where T : class =>
            directory != null && slot > 0 && slot <= ushort.MaxValue && slot < directory.Length &&
            savedId > 0 && savedId <= ushort.MaxValue && savedId < directory.Length && slot != savedId &&
            directory[slot] != null && ReferenceEquals(directory[slot], directory[savedId]);

        internal static bool Matches(ClientPrefabGroup[] offered, ClientPrefabGroup[] live) =>
            offered.Length == live.Length && offered.Zip(live, (a, b) =>
                string.Equals(a.OwnerGuid, b.OwnerGuid, StringComparison.OrdinalIgnoreCase) &&
                a.CatalogDigest == b.CatalogDigest && a.PrefabIndices.SequenceEqual(b.PrefabIndices)).All(match => match);

        internal static ClientPrefabGroup[] Build(IEnumerable<Row> items, Func<int, bool> vanilla)
        {
            var groups = new List<ClientPrefabGroup>();
            foreach (var rows in items.Where(r => !vanilla(r.Slot)).OrderBy(r => r.Slot)
                .GroupBy(r => r.Owner ?? "", StringComparer.OrdinalIgnoreCase))
            {
                ulong digest = 14695981039346656037UL;
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    foreach (var row in rows)
                    {
                        writer.Write(row.Slot);
                        writer.Write(row.SavedId);
                        writer.Write(row.Component ?? "");
                        writer.Write(row.Name ?? "");
                    }
                    writer.Flush();
                    foreach (byte value in stream.ToArray()) digest = unchecked((digest ^ value) * 1099511628211UL);
                }
                groups.Add(new ClientPrefabGroup
                {
                    OwnerGuid = rows.Key, OwnerName = Label(rows.First().OwnerName),
                    SampleItemName = Label(rows.First().Name), CatalogDigest = digest,
                    PrefabIndices = rows.Select(r => checked((ushort)r.Slot)).ToArray()
                });
            }
            return groups.ToArray();
        }
    }
}
