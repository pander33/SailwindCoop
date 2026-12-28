using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Start values of every item of the unmodified game, exported by <c>Tools/Export-ItemCatalog.ps1</c>.
    /// The key is the slot in the game's prefab directory.
    /// </summary>
    internal static class VanillaItemCatalog
    {
        private const string Resource = "SailwindCoop.WorldServer.Data.vanilla-items-107.tsv";

        private static readonly Lazy<KeyValuePair<string, Dictionary<int, ItemTemplate>>> Loaded =
            new Lazy<KeyValuePair<string, Dictionary<int, ItemTemplate>>>(Load);

        internal static IReadOnlyDictionary<int, ItemTemplate> Items => Loaded.Value.Value;
        internal static string AssemblyHash => Loaded.Value.Key;

        private static KeyValuePair<string, Dictionary<int, ItemTemplate>> Load()
        {
            using (var stream = typeof(VanillaItemCatalog).Assembly.GetManifestResourceStream(Resource))
            {
                if (stream == null) throw new InvalidOperationException("Missing embedded resource: " + Resource);
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string[] header = (reader.ReadLine() ?? "").Split(' ');
                    if (header.Length != 3 || header[0] != "#") throw new InvalidDataException("Invalid header of " + Resource);
                    var items = new Dictionary<int, ItemTemplate>();
                    for (string line = reader.ReadLine(); line != null; line = reader.ReadLine())
                    {
                        if (line.Length == 0) continue;
                        string[] c = line.Split('\t');
                        if (c.Length != 9) throw new InvalidDataException("Invalid row of " + Resource + ": " + line);
                        var item = new ItemTemplate
                        {
                            Prefab = int.Parse(c[0], CultureInfo.InvariantCulture),
                            SavedId = int.Parse(c[1], CultureInfo.InvariantCulture),
                            Component = c[2], Name = c[3], Category = c[4],
                            Health = Number(c[5]), Amount = Number(c[6]), HasExtras = c[7] != "0", Footprint = Number(c[8]),
                        };
                        items.Add(item.Prefab, item);
                    }
                    return new KeyValuePair<string, Dictionary<int, ItemTemplate>>(header[2], items);
                }
            }
        }

        private static float Number(string text) => float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
