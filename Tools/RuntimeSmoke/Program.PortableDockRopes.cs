using System;
using System.Collections;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    // The slot resolver's inputs below are synthetic observations, not a Unity scene.
    // The rest of the path is the production reverse projector, native serializer and independent importer.
    private static void VerifyDetachedDockRopes(Assembly plugin, object native, object pilot, object rotation)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        object Read(object o, string f) => o.GetType().GetField(f).GetValue(o);
        void Set(object o, string f, object v) => o.GetType().GetField(f).SetValue(o, v);
        object Vec(float x, float y, float z) => Activator.CreateInstance(pilot.GetType(), x, y, z);
        var author = plugin.GetType("SailwindCoop.Sync.PortableTransferAuthoring", true);
        var proj = author.GetMethod("ProjectDockRope", hidden);
        var layout = proj.GetParameters()[5].ParameterType;
        var profile = plugin.GetType("SailwindCoop.Net.SailwindBuildProfile", true);
        object Profile(string version, string field) => profile.GetMethod("FindClient", hidden).Invoke(null,
            new[] { version, profile.GetField(field, BindingFlags.NonPublic | BindingFlags.Static).GetRawConstantValue() });
        var v103 = Profile("1.0.3", "Assembly103"); var v106 = Profile("1.0.6", "Assembly106"); var v107 = Profile("1.0.7", "Assembly107");
        var m103 = (Guid)v103.GetType().GetField("ModuleId", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(v103);
        var m106 = (Guid)v106.GetType().GetField("ModuleId", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(v106);
        var m107 = (Guid)v107.GetType().GetField("ModuleId", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(v107);
        Guid future108 = Guid.NewGuid();
        string Select(Guid loaded, Guid verified, bool soloVerified, string format) => author.GetMethod("ExportMooringLayout", hidden)
            .Invoke(null, new object[] { loaded, verified, soloVerified, Enum.Parse(layout, format) }).ToString();
        Assert(Select(m103, Guid.Empty, false, "Legacy") == "Legacy" &&
            Select(m106, m106, true, "SavedLength") == "SavedLength" &&
            Select(m107, m107, true, "SavedLength") == "SavedLength" &&
            Select(future108, future108, true, "SavedLength") == "SavedLength" &&
            Select(m107, m107, false, "SavedLength") == "Unsupported" &&
            Select(m107, m106, true, "SavedLength") == "Unsupported" &&
            Select(m107, m107, true, "Legacy") == "Unsupported" &&
            Select(Guid.Empty, Guid.Empty, true, "SavedLength") == "Unsupported" &&
            Select(Guid.NewGuid(), m106, true, "SavedLength") == "Unsupported",
            "Only verified 1.0.3 or structurally verified SavedLength modules may select a detached rope encoding.");
        var witness = author.GetNestedType("DockWitness", BindingFlags.NonPublic);
        object W(int slot, int registered, int hash, object position) => Activator.CreateInstance(witness,
            BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { slot, registered, hash, position }, null);
        Array Docks(params object[] entries)
        {
            Array result = Array.CreateInstance(witness, entries.Length);
            for (int i = 0; i < entries.Length; i++) result.SetValue(entries[i], i);
            return result;
        }
        var linkType = plugin.GetType("SailwindCoop.Net.MooringLinkDto", true);
        object Link(int id, int index, float length, object where)
        {
            var l = Activator.CreateInstance(linkType);
            Set(l, "IsActive", true); Set(l, "TargetDockId", id); Set(l, "MooringIndex", (byte)index);
            Set(l, "SpringLength", length); Set(l, "TargetRealPos", where);
            return l;
        }
        var route = plugin.GetType("SailwindCoop.Sync.BubbleClientController", true).GetMethod("ComputeStableDockHash", hidden);
        object a = Vec(14, 0, 7), b = Vec(17, 0, 7), origin = Vec(12, 0, 7);
        int h1 = (int)route.Invoke(null, new object[] { "M5 west bollard", a });
        int h2 = (int)route.Invoke(null, new object[] { "dock east", b });
        Assert(h1 == -1993032000 && h2 == 174026777, "Actual stable dock hashes differ from the real CLI fixture.");
        var west = Link(h1, 0, 6.25f, a); var east = Link(h2, 1, 8.5f, b);
        object w1 = W(13, 13, h1, a), w2 = W(7, 7, h2, b);
        var docks = Docks(w2, w1);
        var ship = Activator.CreateInstance(plugin.GetType("SailwindCoop.WorldServer.VesselRecord", true));
        Set(ship, "RealPos", origin); Set(ship, "PrefabIndex", 30);
        var rows = (IList)Read(native, "savedObjects");
        int originalCount = rows.Count;
        bool Add(int rope, object link, int candidate, Array witnesses, string shape = "SavedLength") =>
            (bool)proj.Invoke(null, new object[] { native, ship, 30, rope, link, Enum.Parse(layout, shape), candidate, witnesses });
        void Denied(string name, object link, int candidate, Array witnesses, string shape = "SavedLength", int sceneOverride = 0)
        {
            int before = rows.Count;
            int rope = sceneOverride != 0 ? sceneOverride : 31 + (byte)Read(link, "MooringIndex");
            Assert(!Add(rope, link, candidate, witnesses, shape) && rows.Count == before, "Unproven dock wrote a native row: " + name);
        }
        try
        {
            var rowType = rows.GetType().GetGenericArguments()[0];
            rows.Add(Activator.CreateInstance(rowType, origin, rotation, rotation, 30, true, 0f, 0f, 1f, null, null, null));
            Assert(Add(31, west, 13, docks) && Add(32, east, 7, docks), "Both canonical dock targets should project.");
            var write = plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true).GetMethod("SerializeContainer", hidden);
            byte[] data = (byte[])write.Invoke(null, new[] { native });
            var importer = plugin.GetType("SailwindCoop.WorldServer.VanillaSaveImporter", true);
            object[] args = { data, "synthetic-owner-docks", null, null, null };
            Assert((bool)importer.GetMethod("TryImportToDatabase").Invoke(null, args), "Native two-dock image failed to re-import.");
            var bytes = ((IList)Read(args[3], "Objects")).Cast<object>().Where(x =>
                (int)Read(x, "SceneIndex") == 31 || (int)Read(x, "SceneIndex") == 32).ToArray();
            Assert(bytes.Length == 2 && (float)Read(bytes[0], "ExtraValue") == 13 && (float)Read(bytes[0], "ExtraValue1") == 6.25f &&
                (float)Read(bytes[1], "ExtraValue") == 7 && (float)Read(bytes[1], "ExtraValue1") == 8.5f,
                "Detached native bytes did not preserve both real dock slots and both measured lengths.");
            var hull = ((IDictionary)Read(args[2], "Vessels")).Values.Cast<object>().Single(v => (int)Read(v, "PrefabIndex") == 30);
            var moorings = ((IList)Read(hull, "Moorings")).Cast<object>().OrderBy(x => (byte)Read(x, "MooringIndex")).ToArray();
            Assert(moorings.Length == 2 && (byte)Read(moorings[0], "MooringIndex") == 0 && (byte)Read(moorings[1], "MooringIndex") == 1 &&
                a.Equals(Read(moorings[0], "TargetRealPos")) && b.Equals(Read(moorings[1], "TargetRealPos")) &&
                (float)Read(moorings[0], "SpringLength") == 6.25f && (float)Read(moorings[1], "SpringLength") == 8.5f &&
                moorings.All(l => (int)Read(l, "TargetDockId") == 0), "Native slots became WorldServer identities or changed attachment/length.");

            // Retain the hull but remove the two proven rows; a duplicate-scene refusal
            // must not mask a failure in a test of identity, slot, length or mapping.
            rows.RemoveAt(rows.Count - 1); rows.RemoveAt(rows.Count - 1);
            Denied("candidate missing", west, 0, docks); Denied("other dock slot", west, 7, docks);
            Denied("swapped local rope", west, 13, docks, sceneOverride: 32);
            Denied("anchor scene is not a dock rope", west, 13, docks, sceneOverride: 39);
            Denied("wrong identity", Link(17, 0, 6.25f, a), 13, docks);
            Denied("sentinel even at exact position with a colliding hash", Link(-1, 0, 6.25f, a), 13, Docks(W(13, 13, -1, a)));
            Denied("sentinel in a legacy handoff", Link(-1, 0, 6.25f, a), 13, Docks(W(13, 13, -1, a)), "Legacy");
            Denied("raw slot presented as a stable hash", Link(13, 0, 6.25f, a), 13, docks);
            Denied("missing registry", west, 13, null);
            Denied("reassigned slot", west, 13, Docks(W(13, 7, h1, a), w2));
            Denied("duplicate identity and position", west, 13, Docks(w1, w2, W(8, 8, h1, a)));
            Denied("same hash elsewhere", west, 13, Docks(W(13, 13, h1, b)));
            Denied("no ID and ambiguous position", Link(0, 0, 1, a), 13, Docks(w1, W(8, 8, h2, a)));
            Denied("no ID, only nearby", Link(0, 0, 1, Vec(14.03f, 0, 7)), 13, docks);
            foreach (float bad in new[] { 0f, -1f, 121f, float.NaN, float.PositiveInfinity })
                Denied("missing or unrepresentable length", Link(h1, 0, bad, a), 13, docks);
            Denied("slot not representable in Single", west, 16777217, Docks(W(16777217, 16777217, h1, a)));
            Denied("unknown native format", east, 7, docks, "Unsupported");
            Denied("not previously accepted by legacy", west, 13, docks, "Legacy");
            Assert(Add(33, Link(0, 2, 5f, a), 13, docks), "One exact position can resolve a genuinely unidentified shore link.");
            Assert(Add(34, Link(h2, 3, 8.5f, b), 0, null, "Legacy") && (float)Read(rows[rows.Count - 1], "extraValue") == 0f &&
                (float)Read(rows[rows.Count - 1], "extraValue1") == 0f, "Previously qualified legacy rope encoding changed.");
        }
        finally { while (rows.Count > originalCount) rows.RemoveAt(rows.Count - 1); }
    }
}
