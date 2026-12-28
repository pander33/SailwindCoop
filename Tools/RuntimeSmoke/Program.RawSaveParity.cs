using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

internal static partial class Program
{
    // The server converts a slot*.save without the game. Its world must equal the
    // one the game itself produces through Export World Pack from the same bytes.
    private static void VerifyRawSaveParity(Assembly plugin, byte[] save, string root, string label)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        string source = Path.Combine(root, "parity-" + label + ".save");
        File.WriteAllBytes(source, save);
        Type import = plugin.GetType("SailwindCoop.WorldServer.RawSaveWorldImport", true);
        object raw = import.GetMethod("Read", Any).Invoke(null, new object[] { source });
        object converted = import.GetMethod("CreateWorld", Any).Invoke(raw, new object[] { Guid.NewGuid().ToString("N") });

        string pack = (string)plugin.GetType("SailwindCoop.Sync.WorldPackExporter", true).GetMethod("PublishNewWorldPack", Any)
            .Invoke(null, new object[] { save, Path.Combine(root, "parity-" + label), "Parity", (Func<bool>)(() => true) });
        var read = new object[] { pack, null, null, null };
        Assert((bool)plugin.GetType("SailwindCoop.WorldServer.CheckpointWriter", true).GetMethod("TryLoadLatestValidReadOnly")
            .Invoke(null, read), "parity pack must load");

        string[] ours = DescribeImportedWorld(plugin, converted), game = DescribeImportedWorld(plugin, read[1]);
        string[] onlyOurs = ours.Except(game).Take(5).ToArray(), onlyGame = game.Except(ours).Take(5).ToArray();
        Assert(ours.Length == game.Length && onlyOurs.Length == 0 && onlyGame.Length == 0,
            "server import differs from Export World Pack for " + label + " (" + ours.Length + "/" + game.Length + ")\nserver: " +
            string.Join("\nserver: ", onlyOurs) + "\ngame: " + string.Join("\ngame: ", onlyGame));
        Console.WriteLine("  parity " + label + ": " + ours.Length + " facts");
    }

    private static string[] DescribeImportedWorld(Assembly plugin, object db)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        object Get(object o, string name) => o.GetType().GetField(name, Any)?.GetValue(o) ?? o.GetType().GetProperty(name, Any)?.GetValue(o);
        var ids = new Dictionary<Guid, string>();
        foreach (DictionaryEntry v in (IDictionary)Get(db, "Vessels")) ids[(Guid)v.Key] = "boat" + Get(v.Value, "BoatIndex");
        foreach (DictionaryEntry c in (IDictionary)Get(db, "Crews")) ids[(Guid)c.Key] = "crew";
        string Text(object value)
        {
            switch (value)
            {
                case null: return "null";
                case Guid id: return id == Guid.Empty ? "none" : ids.TryGetValue(id, out var known) ? known : "other";
                case string s: return s;
                case float f: return f.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                case IDictionary map:
                    var rows = new List<string>();
                    foreach (DictionaryEntry e in map) rows.Add(Text(e.Key) + "=" + Text(e.Value));
                    return "{" + string.Join(",", rows.OrderBy(x => x, StringComparer.Ordinal)) + "}";
                case IEnumerable list: return "[" + string.Join(",", list.Cast<object>().Select(Text)) + "]";
            }
            Type type = value.GetType();
            if (type.IsPrimitive || type.IsEnum) return value.ToString();
            var text = new StringBuilder(type.Name).Append('(');
            foreach (FieldInfo f in type.GetFields(BindingFlags.Instance | BindingFlags.Public).OrderBy(f => f.Name, StringComparer.Ordinal))
                text.Append(f.Name).Append(':').Append(Text(f.GetValue(value))).Append(' ');
            return text.Append(')').ToString();
        }

        var facts = new List<string>();
        foreach (string name in new[] { "WorldEpoch", "GameDay", "TimeOfDay", "NextItemId", "NextBoatIndex", "IsNewWorld", "StartRegion",
            "DefaultSpawnPos", "DefaultSpawnRot", "ImportedPlayerCurrency", "ImportedPlayerReputation", "ImportedCurrencyClaimed",
            "RequiredDurableFeatures", "CurrencyRates", "OwnedHouses", "OwnedHouseOriginalBuyers", "Players" })
            facts.Add(name + "=" + Text(Get(db, name)));
        foreach (string name in new[] { "Vessels", "Items", "Crews" })
            foreach (DictionaryEntry e in (IDictionary)Get(db, name)) facts.Add(name + " " + Text(e.Key) + "=" + Text(e.Value));
        object modData = plugin.GetType("SailwindCoop.WorldServer.VanillaExportState", true).GetMethod("ReadModData", Any).Invoke(null, new[] { db });
        facts.Add("ModData=" + Text(modData));
        Type owner = plugin.GetType("SailwindCoop.WorldServer.VanillaOwnerImport", true);
        object pending = owner.GetMethods(Any).Single(m => m.Name == "Read" && m.GetParameters().Length == 1).Invoke(null, new[] { db });
        foreach (string name in new[] { "RestoreProfile", "PrivateWallet", "OpenOwner", "PendingAssetCrewId", "Journal" })
            facts.Add("Owner." + name + "=" + Text(Get(pending, name)));
        object profile = Get(pending, "Profile");
        foreach (FieldInfo f in profile.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
            // The support pose is not restored by a claim in either route.
            if (!f.Name.StartsWith("Support", StringComparison.Ordinal))
                facts.Add("Owner.Profile." + f.Name + "=" + Text(f.GetValue(profile)));
        return facts.ToArray();
    }

    // Sailwind 1.0.6 writes an empty texture list for every row, keeps the ropes of boats
    // nobody bought, and stores ropes of a distant island at its lowered height.
    private static void VerifyMooredSaveImport(Assembly plugin, Type save, string root, Func<object, byte[]> bytes)
    {
        object source = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(save);
        FieldInfo rows = save.GetField("savedObjects");
        var list = (IList)Activator.CreateInstance(rows.FieldType);
        Type entry = rows.FieldType.GetGenericArguments()[0];
        Type model = plugin.GetType("SailwindCoop.WorldServer.VesselRecord", true);
        Type vector = model.GetField("RealPos").FieldType;
        object none = model.GetField("Rot").FieldType.GetProperty("identity").GetValue(null);
        object rig = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(entry.GetField("customization").FieldType);
        void Add(int scene, float x, float y, float value, float length, object hull = null, bool active = true, byte[][] textures = null) =>
            list.Add(Activator.CreateInstance(entry, Activator.CreateInstance(vector, x, y, 0f), none, none, scene, active,
                value, length, 0f, null, textures ?? new byte[0][], hull));
        Add(10, 100f, 0f, 0f, 0f, rig);
        Add(11, 106f, 1.5f, 12f, 2.5f);
        Add(13, 94f, -7592.7f, 6f, 3.5f);
        Add(20, 900f, 0f, 0f, 0f, rig, active: false);
        Add(21, 905f, -269.8f, 51f, 0f);
        Add(41, 5207f, -7592.7f, 205f, 3.8f); // Hull 40 has no row at all.
        rows.SetValue(source, list);
        byte[] raw = bytes(source);
        VerifyRawSaveParity(plugin, raw, root, "moored");

        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var import = new object[] { raw, "moored", null, null, null };
        Assert((bool)plugin.GetType("SailwindCoop.WorldServer.VanillaSaveImporter", true).GetMethod("TryImportToDatabase")
            .Invoke(null, import), "a moored save must import: " + import[4]);
        var vessels = (IDictionary)import[2].GetType().GetField("Vessels").GetValue(import[2]);
        Assert(vessels.Count == 1, "only the bought hull becomes a vessel");
        foreach (object vessel in vessels.Values)
        {
            var links = ((IEnumerable)vessel.GetType().GetField("Moorings").GetValue(vessel)).Cast<object>().ToArray();
            float Height(object link)
            {
                object at = link.GetType().GetField("TargetRealPos", Any).GetValue(link);
                return (float)at.GetType().GetField("y").GetValue(at);
            }
            Assert(links.Length == 2 && Height(links[0]) == 1.5f && Math.Abs(Height(links[1]) - 2f) < 1f,
                "both own ropes survive and the lowered one returns to dock height");
        }

        // An object with a real texture on a gear ID is no rope: it is left out and stops nothing.
        Add(12, 101f, 0f, 3f, 2f, textures: new[] { new byte[] { 1 } });
        import[0] = bytes(source);
        Assert((bool)plugin.GetType("SailwindCoop.WorldServer.VanillaSaveImporter", true).GetMethod("TryImportToDatabase")
            .Invoke(null, import), "an unknown textured object stopped the import: " + import[4]);
        vessels = (IDictionary)import[2].GetType().GetField("Vessels").GetValue(import[2]);
        Assert(vessels.Count == 1 && vessels.Values.Cast<object>().All(v =>
            ((IEnumerable)v.GetType().GetField("Moorings").GetValue(v)).Cast<object>().Count() == 2),
            "an unknown textured object became a hull or a rope");
    }
}
