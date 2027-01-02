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
        internal sealed class Row
        {
            internal int Slot, SavedId;
            internal string Component, Name, Owner, OwnerName;
        }

        internal static string Owner(string registered, IEnumerable<string> components, IEnumerable<string> patches)
        {
            if (!string.IsNullOrWhiteSpace(registered)) return registered.Trim();
            foreach (var source in new[] { components, patches })
            {
                var candidates = (source ?? Array.Empty<string>()).Where(g => !string.IsNullOrWhiteSpace(g))
                    .Select(g => g.Trim()).Where(g => !string.Equals(g, "com.app24.sailwindmoddinghelper", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                if (candidates.Length != 0) return candidates.Length == 1 ? candidates[0] : "";
            }
            return "";
        }

        private static string Label(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int n = Math.Min(64, s.Length);
            if (char.IsHighSurrogate(s[n - 1])) n--;
            return new string(s.Take(n).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        }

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
