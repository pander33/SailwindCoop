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
            void Bounds(object candidate, string reason)
            {
                byte[] raw = Bytes(candidate), original = (byte[])raw.Clone();
                object[] imported = { raw, "rig-bounds", null, null, null };
                Assert(!(bool)importer.Invoke(null, imported) && imported[2] == null &&
                    ((string)imported[4]).Contains("#20") && ((string)imported[4]).Contains(reason) &&
                    original.SequenceEqual(raw), "Canonical import silently accepted or misclassified " + reason + ".");
                string target = Path.Combine(folder, "unsupported-world");
                var exporter = plugin.GetType("SailwindCoop.Sync.WorldPackExporter", true).GetMethod("ExportSaveContainerToWorldDirectory",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                try { exporter.Invoke(null, new object[] { native, raw, target, "synthetic", Guid.Empty }); }
                catch (TargetInvocationException e) when (e.InnerException is InvalidDataException failure &&
                    failure.Message.Contains("#20") && failure.Message.Contains(reason))
                {
                    Assert(!Directory.Exists(target) && original.SequenceEqual(raw) && File.ReadAllBytes(prior).SequenceEqual(marker),
                        "Rejected World Pack changed source or published part of a world.");
                    return;
                }
                throw new Exception("World Pack preflight silently accepted " + reason + ".");
            }
            Bounds(damaged, "65 sails");
            var manyParts = NewRig();
            while (((IList)Read(manyParts, "partActiveOptions")).Count < 257) ((IList)Read(manyParts, "partActiveOptions")).Add(1);
            Bounds(manyParts, "257 part");
            var manyColors = NewRig(); Set(manyColors, "customColors", new int[33]); Bounds(manyColors, "33 color");
            var ambiguous = NewRig(); Sails(ambiguous).Insert(1, null); Bounds(ambiguous, "unreadable sail");
            var importModData = (System.Collections.Generic.Dictionary<string,string>)Read(native, "modData");
            importModData.TryGetValue("SEboatSails.20", out var previousEntry);
            importModData["SEboatSails.20"] = new string('x', 16385);
            Bounds(NewRig(), "16385 mod rig characters");
            if (previousEntry == null) importModData.Remove("SEboatSails.20"); else importModData["SEboatSails.20"] = previousEntry;
            object[] atLimit = { Bytes(full), "rig-bounds", null, null, null };
            Assert((bool)importer.Invoke(null, atLimit), "Max-sized representable rig was refused: " + atLimit[4]);
            var exactly = ((IDictionary)Read(atLimit[2], "Vessels")).Values.Cast<object>().Single(v => (int)Read(v, "PrefabIndex") == 20);
            var codec = atLimit[2].GetType();
            var write = codec.GetMethod("WriteVessel", hidden); var read = codec.GetMethod("ReadVessel", hidden);
            using (var stream = new MemoryStream())
            {
                var w = new BinaryWriter(stream); write.Invoke(null, new object[] { w, exactly, 3 }); w.Flush(); stream.Position = 0;
                var restored = read.Invoke(null, new object[] { new BinaryReader(stream), 3 });
                Assert(((IList)Read(restored, "Sails")).Count == 64 && (float)Read(((IList)Read(restored, "Sails"))[63], "Height") == 1.5f,
                    "The last of 64 authored sails did not survive checkpoint re-open.");
                Set(exactly, "Sails", Array.CreateInstance(Read(exactly, "Sails").GetType().GetElementType(), 65));
                var emptyStream = new MemoryStream();
                try { write.Invoke(null, new object[] { new BinaryWriter(emptyStream), exactly, 3 }); }
                catch (TargetInvocationException e) when (e.InnerException is InvalidDataException && emptyStream.Length == 0) { emptyStream.Dispose(); emptyStream = null; }
                Assert(emptyStream == null, "Checkpoint wrote/truncated an oversized rig.");
                using var legacy = new MemoryStream();
                var legacyWriter = new BinaryWriter(legacy);
                string maxSidecar = new string('x', 16384);
                Set(restored, "ModRig", maxSidecar);
                write.Invoke(null, new object[] { legacyWriter, restored, 3 }); legacyWriter.Flush(); legacy.Position = 0;
                Assert((string)Read(read.Invoke(null, new object[] { new BinaryReader(legacy), 3 }), "ModRig") == maxSidecar,
                    "The maximum representable rig sidecar did not survive re-open.");
                legacy.Position = 0; legacy.SetLength(0); Set(restored, "ModRig", "");
                write.Invoke(null, new object[] { legacyWriter, restored, 3 }); legacyWriter.Flush();
                legacy.Position--; // Schema 3 ends with the empty BinaryWriter string.
                legacyWriter.Write(maxSidecar + "!"); legacyWriter.Flush(); legacy.Position = 0;
                bool rejectedSidecar = false;
                try { read.Invoke(null, new object[] { new BinaryReader(legacy), 3 }); }
                catch (TargetInvocationException e) when (e.InnerException is IOException failure && failure.Message.Contains("mod rig"))
                { rejectedSidecar = true; }
                Assert(rejectedSidecar, "A legacy oversized sidecar was silently emptied while opening a checkpoint.");
            }
            Lost("sail", damaged, damaged); // a bounded re-import must not silently truncate the source
            VerifyShipyardGenerations(plugin, native, hull, baseline, importer, Bytes, Read, Set, folder);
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

    private static void VerifyShipyardGenerations(Assembly plugin, object native, object hull, object rig, MethodInfo importer,
        Func<object, byte[]> sourceBytes, Func<object,string,object> get, Action<object,string,object> set, string folder)
    {
        const string global = "com.nandbrew.shipyardexpansion";
        const string vOld = "old-extended|0.9.4", vNew = "current-extended|0.13.1";
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var rows = (IList)get(native, "savedObjects");
        var data = (System.Collections.Generic.Dictionary<string,string>)get(native, "modData");
        var old = new System.Collections.Generic.Dictionary<string,string>(data);
        var other = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(hull, null);
        set(other, "sceneIndex", 30); set(other, "customization", rig); rows.Add(other);
        try
        {
            data[global] = "0.12.2"; data["SEboatSails.20"] = vOld; data["SEboatSails.30"] = vNew;
            data[global + ".20.partCounts"] = "2,1,"; data["private.settings"] = "owner-only";
            byte[] raw = sourceBytes(rig), untouched = (byte[])raw.Clone();
            object[] imported = { raw, "shipyard-mixed", null, null, null };
            Assert((bool)importer.Invoke(null, imported), "Representable mixed source rejected: " + imported[4]);
            var db = imported[2]; var fleet = (IDictionary)get(db, "Vessels");
            string cliDir = Path.Combine(folder, "raw-cli"); Directory.CreateDirectory(cliDir);
            string rawPath = Path.Combine(cliDir, "source.save"); File.WriteAllBytes(rawPath, raw);
            var cli = plugin.GetType("SailwindCoop.WorldServer.RawSaveWorldImport", true).GetMethod("Read", hidden);
            bool unsafeCli = false;
            try { cli.Invoke(null, new object[] { rawPath }); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException failure && failure.Message.Contains("World Pack"))
            { unsafeCli = true; }
            Assert(unsafeCli && File.ReadAllBytes(rawPath).SequenceEqual(untouched) && Directory.GetFileSystemEntries(cliDir).Length == 1,
                "CLI accepted a mixed Shipyard source whose neutral template cannot carry its native migration schema.");
            data[global] = "0.13.1"; data["SEboatSails.20"] = vNew; data["SEboatSails.30"] = vNew;
            byte[] currentNative = sourceBytes(rig); File.WriteAllBytes(rawPath, currentNative);
            Assert(cli.Invoke(null, new object[] { rawPath }) != null && File.ReadAllBytes(rawPath).SequenceEqual(currentNative),
                "A homogeneous current-version factory import was blocked or rewrote its source.");
            data[global] = "0.12.2"; data["SEboatSails.20"] = vOld;
            var guard = plugin.GetType("SailwindCoop.WorldServer.ShipyardRigGeneration", true);
            guard.GetMethod("Bind", hidden).Invoke(null, new object[] { db, raw });
            var ordered = plugin.GetType("SailwindCoop.Net.RefitStateMsg", true);
            var proposal = Activator.CreateInstance(ordered);
            var first = fleet.Values.Cast<object>().Single(v => (int)get(v,"PrefabIndex") == 20);
            set(proposal, "ModRig", "fresh|0.13.1"); set(proposal,"Sails",get(first,"Sails")); set(proposal,"Parts",get(first,"PartLayout"));
            bool CanApply() => (bool)guard.GetMethod("CanPersistRefit", hidden).Invoke(null, new[] { db, first, proposal });
            Assert(!CanApply(), "A refit could charge the owner for a world that its other old stock ship makes unexportable.");
            var remaining = fleet.Values.Cast<object>().Single(v => (int)get(v,"PrefabIndex") == 30);
            set(remaining,"BoatIndex",(ushort)10000);
            Assert(CanApply(), "An irrelevant dynamic clone blocked the final old stock ship's migration.");
            set(remaining,"BoatIndex",(ushort)30);
            var schema = plugin.GetType("SailwindCoop.Sync.ShipyardNativeSchema", true);
            var write = db.GetType().GetMethod("WriteVessel", hidden); var read = db.GetType().GetMethod("ReadVessel", hidden);
            var reopened = (IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(read.ReturnType));
            foreach (var boat in fleet.Values)
            {
                using var buffer = new MemoryStream(); var bw = new BinaryWriter(buffer); write.Invoke(null, new object[] { bw, boat, 3 });
                bw.Flush(); buffer.Position = 0; reopened.Add(read.Invoke(null, new object[] { new BinaryReader(buffer), 3 }));
            }
            var b20 = reopened.Cast<object>().Single(v => (int)get(v,"PrefabIndex") == 20);
            var b30 = reopened.Cast<object>().Single(v => (int)get(v,"PrefabIndex") == 30);
            Assert((string)get(b20, "ModRig") == vOld && (string)get(b30, "ModRig") == vNew, "Checkpoint changed a ship's own extended rig.");
            object Image()
            {
                var image = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(native, null);
                var neutral = new System.Collections.Generic.Dictionary<string,string>();
                schema.GetMethod("CopyNativeForFirstLoad", hidden).Invoke(null, new object[] { native, neutral });
                Assert(neutral[global] == "0.12.2" && !neutral.ContainsKey("private.settings") && !neutral.Values.Contains(vOld),
                    "Neutral template leaked private/extended source data or lost its native schema.");
                set(image, "modData", neutral); return image;
            }
            System.Collections.Generic.HashSet<int> Resolve(object image) => (System.Collections.Generic.HashSet<int>)
                schema.GetMethod("Resolve", hidden).Invoke(null, new object[] { image, reopened, true, "0.13.1", null });
            // Exact public DTO from the neutral file, no private sidecar available to the guest.
            var synth = plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
            object client = Activator.CreateInstance(synth);
            var template = (byte[])synth.GetMethod("SerializeContainer", hidden).Invoke(null, new[] { Image() });
            synth.GetField("_cachedTemplateBytes", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(client, template);
            var dto = plugin.GetType("SailwindCoop.Net.VesselManifestDto", true);
            var visible = (IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(dto));
            foreach (var boat in reopened)
            {
                object manifest = Activator.CreateInstance(dto);
                foreach (string key in new[] { "VesselId", "BoatIndex", "Generation", "PrefabIndex", "PartLayout", "HasCustomRig", "Sails", "ModRig" })
                    set(manifest, key, get(boat, key));
                visible.Add(manifest);
            }
            bool BlocksCharge() => (bool)synth.GetMethod("BlocksLegacyShipyardRefit", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(client, new object[] { (ushort)20, (uint)get(b20, "Generation"), visible, proposal });
            Assert(BlocksCharge(), "The client did not stop payment for a positively proven native generation conflict.");
            set(proposal, "ModRig", get(b20, "ModRig"));
            Assert(!BlocksCharge(), "An unchanged authored layout/ordinary repair was blocked.");
            set(proposal, "ModRig", "fresh|0.13.1");
            var second = visible.Cast<object>().Single(v => (int)get(v,"PrefabIndex") == 30);
            set(second, "BoatIndex", (ushort)10000);
            Assert(!BlocksCharge(), "A clone blocked the last legacy stock refit before payment.");
            var donor = Image(); var borrowed = get(donor, "modData");
            schema.GetMethod("MarkLocalDonor", hidden).Invoke(null, new[] { donor });
            Assert(!ReferenceEquals(borrowed, get(donor, "modData")) &&
                ((System.Collections.Generic.Dictionary<string,string>)borrowed).ContainsKey(global) &&
                !((System.Collections.Generic.Dictionary<string,string>)get(donor, "modData")).ContainsKey(global),
                "A local client template retained borrowed Shipyard authority or altered the live data dictionary.");
            var unchanged = Image(); var preserve = Resolve(unchanged);
            Assert(preserve.Contains(20) && preserve.Contains(30),
                "Native part options were scheduled for padding/truncation before vendor legacy conversion.");
            var jongParts = Enumerable.Range(100, 34).ToList(); // old scene-70 layout; vendor removes specific middle slots
            var installedParts = Enumerable.Repeat(0, 30).ToList();
            var mergedParts = (System.Collections.Generic.List<int>)plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true)
                .GetMethod("MergePartOptions", hidden).Invoke(null, new object[] { jongParts, installedParts, true, preserve.Contains(20) });
            Assert(!ReferenceEquals(jongParts, mergedParts) && mergedParts.SequenceEqual(jongParts) && mergedParts[33] == 133,
                "Legacy native middle slots or tail were discarded before the vendor's positional migration.");
            var result = (System.Collections.Generic.Dictionary<string,string>)get(unchanged, "modData");
            Assert(result[global] == "0.12.2" && result[global+".20.partCounts"] == "2,1," &&
                !result.Keys.Any(k => k.StartsWith("SailwindCoop.ImportedShipyardRig.")),
                "Unchanged native layout selected a boat's trailer instead of the original global schema.");
            var sails = (IList)get(b30, "Sails"); set(sails[0], "Height", 77f); // later authoritative refit
            bool refused = false;
            try { Resolve(Image()); } catch (TargetInvocationException e) when (e.InnerException is InvalidDataException failure &&
                failure.Message.Contains("different Shipyard Expansion")) { refused = true; }
            Assert(refused && raw.SequenceEqual(untouched) && (string)get(b30,"ModRig") == vNew,
                "The old native boat was mixed with a newer incompatible stock rig or canonical data changed.");
            set(b30, "BoatIndex", (ushort)10000); // stable prefab, dynamic index: declared neutrality still needs the live guard
            var transient = Image(); Resolve(transient);
            Assert(((System.Collections.Generic.Dictionary<string,string>)get(transient, "modData"))[global] == "0.12.2",
                "A contemporary clone displaced the older stock ship's migration.");
            set(b20,"ModRig","fresh|0.13.1");
            set(other,"extraSetting",false); // its original unowned native showroom row is no longer an active stock vessel
            set(b30,"BoatIndex",(ushort)10000);
            var modern = Image();
            Resolve(modern);
            Assert(((System.Collections.Generic.Dictionary<string,string>)get(modern,"modData"))[global] == "0.13.1" &&
                !((IList)get(modern,"savedObjects")).Cast<object>().Any(o => (int)get(o,"sceneIndex")==30) && rows.Contains(other),
                "An unused historic showroom blocked a current stock refit, or its source row was changed.");
        }
        finally { rows.Remove(other); data.Clear(); foreach (var entry in old) data[entry.Key] = entry.Value; }
    }
}
