using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    // Use real managed DTOs and the product's serializer/reader. All scene IDs, equipment
    // and bytes below are synthetic. No live registry, slot path or game callback is used.
    private static void VerifyOwnerRigRoundtrip(Assembly plugin, object native, object hull, object transfer, string tempRoot)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var field = hull.GetType().GetField("customization");
        object before = field.GetValue(hull);
        var rigType = field.FieldType;
        var sailType = rigType.Assembly.GetType("SaveSailData", true);
        object Read(object o, string name) => o.GetType().GetField(name).GetValue(o);
        void Set(object o, string name, object value) => o.GetType().GetField(name).SetValue(o, value);
        IList Sails(object rig) => (IList)Read(rig, "sails");
        object NewRig()
        {
            object rig = Activator.CreateInstance(rigType);
            var parts = (IList)Read(rig, "partActiveOptions"); parts.Add(2); parts.Add(1);
            Set(rig, "customColors", new[] { -1, 3, 5, 6, 8 });
            for (int i = 0; i < 2; i++)
            {
                object sail = Activator.CreateInstance(sailType);
                Set(sail, "prefabIndex", 4 + i); Set(sail, "mastIndex", i);
                Set(sail, "sailColor", 2 + i); Set(sail, "installHeight", 1.5f + i);
                Set(sail, "minAngle", -20f + i); Set(sail, "maxAngle", 40f + i);
                Set(sail, "health", 50f + i); Set(sail, "scaleY", 1.25f + i); Set(sail, "scaleZ", 0.75f + i);
                Sails(rig).Add(sail);
            }
            return rig;
        }
        var serialize = plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true)
            .GetMethod("SerializeContainer", hidden);
        var author = plugin.GetType("SailwindCoop.Sync.PortableTransferAuthoring", true);
        var verify = author.GetMethod("VerifyNativeCopy", hidden);
        var publish = author.GetMethod("PublishVerifiedCopy", hidden);
        string folder = Path.Combine(tempRoot, "rig-loss-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string prior = Path.Combine(folder, "existing-synthetic.save");
        var marker = new byte[] { 0x37, 0x15, 0x42 };
        File.WriteAllBytes(prior, marker);
        byte[] Bytes(object rig)
        {
            field.SetValue(hull, rig);
            return (byte[])serialize.Invoke(null, new[] { native });
        }
        // Change just a metadata name in a synthetic record to model an older schema.
        // Latin-1 is one byte per character; the length prefixes and all other data stay intact.
        byte[] RenameInFixture(byte[] source, string oldName, string newName)
        {
            var bytes = System.Text.Encoding.GetEncoding(28591);
            string raw = bytes.GetString(source);
            Assert(oldName.Length == newName.Length && raw.Contains(oldName), "Absent or variable-length synthetic field: " + oldName);
            return bytes.GetBytes(raw.Replace(oldName, newName));
        }
        void OrdinaryProjection(object candidate, int expectedCount)
        {
            var normal = plugin.GetType("SailwindCoop.WorldServer.VanillaSaveImporter", true).GetMethod("TryParse");
            object[] args = { Bytes(candidate), null, null };
            Assert((bool)normal.Invoke(null, args), "Normal importer rejected an otherwise tolerated list.");
            var rows = (IList)Read(args[1], "Objects");
            object lastHull = rows.Cast<object>().Single(x => (int)Read(x, "SceneIndex") == 20);
            Assert(((IList)Read(lastHull, "Sails")).Count == expectedCount, "Normal import unexpectedly changed its projection.");
        }
        var acceptedLosses = new System.Collections.Generic.List<string>();
        void Lost(string reason, object expected, object actual, string example = null, Func<byte[], byte[]> variant = null)
        {
            byte[] alternate = Bytes(actual);
            if (variant != null) alternate = variant(alternate);
            field.SetValue(hull, expected);
            int approvals = 0;
            try { publish.Invoke(null, new object[] { folder, transfer, native, alternate, (Func<bool>)(() => { approvals++; return false; }) }); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException failure)
            {
                if (approvals != 0 || !failure.Message.Contains("#20") ||
                    failure.Message.IndexOf(reason, StringComparison.OrdinalIgnoreCase) < 0)
                    acceptedLosses.Add(example ?? reason);
                Assert(Directory.GetFiles(folder).SequenceEqual(new[] { prior }) &&
                    File.ReadAllBytes(prior).SequenceEqual(marker), "An unverified native rig reached the output folder or approval.");
                return;
            }
            throw new Exception("Native owner verifier accepted or misclassified rig loss: " + reason);
        }

        try
        {
            object baseline = NewRig();
            byte[] valid = Bytes(baseline);
            verify.Invoke(null, new object[] { native, valid });
            var importer = plugin.GetType("SailwindCoop.WorldServer.VanillaSaveImporter", true)
                .GetMethod("TryImportToDatabase");
            object[] args = { valid, "synthetic-owner-rig", null, null, null };
            Assert((bool)importer.Invoke(null, args), "A distinctive two-sail native rig failed re-import.");
            var fleet = (IDictionary)Read(args[2], "Vessels");
            var vessel = fleet.Values.Cast<object>().Single(v => (int)Read(v, "PrefabIndex") == 20);
            var outfits = (IList)Read(vessel, "Sails");
            Assert((bool)Read(vessel, "HasCustomRig") &&
                ((int[])Read(vessel, "PartLayout")).SequenceEqual(new[] { 2, 1 }) &&
                ((int[])Read(vessel, "HullColors")).SequenceEqual(new[] { -1, 3, 5, 6, 8 }) &&
                outfits.Count == 2 && (int)Read(outfits[1], "Mast") == 1 && (int)Read(outfits[1], "Prefab") == 5 &&
                (float)Read(outfits[0], "Height") == 1.5f && (float)Read(outfits[1], "ScaleZ") == 1.75f,
                "Re-import changed the owned ship or its distinctive factory fittings.");

            Lost("customization", baseline, null);
            Lost("customization", null, baseline);
            object damaged = NewRig(); Set(damaged, "masts", null); Lost("mast", baseline, damaged);
            Lost("mast", damaged, damaged); // both null is not representability: native LoadData calls ldlen
            damaged = NewRig(); Set(damaged, "masts", new bool[0]); Lost("mast", baseline, damaged);
            Lost("mast", damaged, damaged); // equal short spans cannot clear the factory rig
            damaged = NewRig(); Set(damaged, "sails", null); Lost("sail", damaged, damaged);
            damaged = NewRig(); ((IList)Read(damaged, "partActiveOptions"))[0] = 9; Lost("part", baseline, damaged);
            damaged = NewRig(); ((int[])Read(damaged, "customColors"))[3] = 11; Lost("color", baseline, damaged);
            damaged = NewRig(); Sails(damaged).RemoveAt(1); Lost("sail", baseline, damaged);
            foreach (string name in new[] { "prefabIndex", "mastIndex", "sailColor", "installHeight", "minAngle",
                "maxAngle", "health", "scaleY", "scaleZ" })
            {
                damaged = NewRig();
                object s = Sails(damaged)[0];
                if (sailType.GetField(name).FieldType == typeof(int)) Set(s, name, (int)Read(s, name) + 1);
                else Set(s, name, (float)Read(s, name) + 0.5f);
                Lost("sail", baseline, damaged);
            }
            object empty = NewRig(); Sails(empty).Clear();
            damaged = NewRig(); Sails(damaged).Clear(); Sails(damaged).Add(null);
            Lost("sail", empty, damaged, "empty vs one null");
            OrdinaryProjection(damaged, 0);
            damaged = NewRig(); Sails(damaged).Insert(1, null);
            Lost("sail", baseline, damaged, "a null between two otherwise identical sails");
            object full = NewRig();
            while (Sails(full).Count < 64) Sails(full).Add(Sails(full)[0]);
            field.SetValue(hull, full);
            verify.Invoke(null, new object[] { native, Bytes(full) });
            damaged = NewRig();
            while (Sails(damaged).Count <= 64) Sails(damaged).Add(Sails(damaged)[0]);
            Lost("sail", full, damaged, "the same 64 sails plus a 65th");
            OrdinaryProjection(damaged, 64);
            Lost("sail", damaged, damaged); // a bounded re-import must not silently truncate the source
            object defaultHeight = NewRig();
            foreach (object sail in Sails(defaultHeight)) Set(sail, "installHeight", 0f);
            Lost("sail", defaultHeight, defaultHeight, "absent installHeight matching the import default",
                b => RenameInFixture(b, "installHeight", "unusedHeight_"));
            Lost("sail", empty, empty, "unknown generic list shape",
                b => RenameInFixture(b, "List`1[[SaveSailData,", "List`1[[LostSailData,"));
            Lost("sail", empty, empty, "empty list with the wrong backing element type",
                b => RenameInFixture(b, "\fSaveSailData", "\fLostSailData"));
            Lost("sail", baseline, baseline, "unexpected native sail record",
                b => RenameInFixture(b, "\fSaveSailData", "\fLostSailData"));
            object defaultHealth = NewRig(); damaged = NewRig();
            Set(Sails(defaultHealth)[0], "health", 100f); Set(Sails(damaged)[0], "health", float.NaN);
            Lost("sail", defaultHealth, damaged, "a non-finite value normalized to the expected native setting");
            // Native List capacity is not count; spare backing cells are never loaded.
            var roomy = Sails(baseline);
            roomy.GetType().GetProperty("Capacity").SetValue(roomy, 17);
            var unused = (Array)roomy.GetType().GetField("_items", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(roomy);
            unused.SetValue(Activator.CreateInstance(sailType), 7);
            field.SetValue(hull, baseline);
            verify.Invoke(null, new object[] { native, Bytes(baseline) });
            Assert(acceptedLosses.Count == 0, "Detached verifier accepted or misclassified: " + string.Join("; ", acceptedLosses));
            field.SetValue(hull, baseline);
            int approvals = 0;
            publish.Invoke(null, new object[] { folder, transfer, native, valid, (Func<bool>)(() => { approvals++; return true; }) });
            string created = Directory.GetFiles(folder, "OwnerCopy-*.save").Single();
            Assert(approvals == 2 && File.ReadAllBytes(created).SequenceEqual(valid) &&
                Directory.GetFiles(folder).Length == 2 && File.ReadAllBytes(prior).SequenceEqual(marker),
                "A verified lossless native rig must be published once as a new detached file.");
        }
        finally { field.SetValue(hull, before); }
    }
}
