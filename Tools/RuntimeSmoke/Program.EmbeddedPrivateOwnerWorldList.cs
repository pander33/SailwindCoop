using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyEmbeddedPrivateOwnerWorldListControls()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var module = plugin.MainModule;
            var coop = module.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var client = module.GetType("SailwindCoop.Runtime.DedicatedClientSession");
            var writer = module.GetType("SailwindCoop.WorldServer.CheckpointWriter");
            string[] Calls(TypeDefinition type, string name) =>
                type.Methods.Single(m => m.Name == name).Body.Instructions.Select(i => i.Operand as MethodReference)
                    .Where(m => m != null).Select(m => m.Name).ToArray();
            Assert(Calls(coop, "DrawPrivateOwnerActions").Contains("DrawPrivateOwnerSavedWorlds") &&
                Calls(coop, "DrawPrivateOwnerActions").Contains("RefreshPrivateOwnerWorldList") &&
                Calls(coop, "DrawPrivateOwnerActions").Contains("ChoosePrivateOwnerSavedWorld") &&
                Calls(coop, "DrawPrivateOwnerSavedWorlds").Contains("get_CurrentSlot") &&
                !Calls(coop, "DrawPrivateOwnerSavedWorlds").Contains("TryReadPrivateOwnerWorldList") &&
                Calls(coop, "RefreshPrivateOwnerWorldList").Contains("TryReadPrivateOwnerWorldList") &&
                Calls(coop, "ChoosePrivateOwnerSavedWorld").Contains("ReadPrivateOwnerActionProof") &&
                Calls(coop, "ChoosePrivateOwnerSavedWorld").Contains("AllowsDisplayedChoice") &&
                Calls(coop, "DrawPrivateOwnerActions").Contains("ForgetStalePrivateOwnerWorldPick") &&
                Calls(coop, "ForgetStalePrivateOwnerWorldPick").Contains("get_CurrentSlot"),
                "the private panel requests a list only from its Refresh action and re-pins any explicit UUID pick");
            string[] writers = { "TryInvokePrivateOwnerHostAction", "TrySelectPrivateOwnedWorld", "TryStartPrivateOwnerSession",
                "TryStartPrivateUnityQaCanonicalConnect", "AcquireWorldLock", "WriteCheckpoint", "LoadWorldState",
                "LoadProfiles", "LoadMarkets", "ReadCheckpointTemplate" };
            Assert(!new[] { "DrawPrivateOwnerSavedWorlds", "RefreshPrivateOwnerWorldList", "TryReadPrivateOwnerWorldList",
                "ChoosePrivateOwnerSavedWorld" }.SelectMany(n => Calls(coop, n)).Intersect(writers).Any() &&
                !Calls(writer, "ReadPrivateQaSavedWorldHint").Intersect(writers).Any() &&
                Calls(writer, "ReadPrivateQaSavedWorlds").Contains("OpenExistingStoppedWorld") &&
                Calls(client, "TryReadPrivateOwnerWorldListForSlot").Count(n => n == "TryReadPrivateOwnerWorldListSlot") == 2,
                "listing never opens a writer, loads private player records, selects storage, or starts world admission");
        }

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var viewType = assembly.GetType("SailwindCoop.Runtime.EmbeddedPrivateOwnerActionProof", true);
            object view = Activator.CreateInstance(viewType, all, null, new object[] { "Not ready." }, null);
            object coop = FormatterServices.GetUninitializedObject(coopType);
            object[] args = { view, null, null, null };
            Assert(!(bool)coopType.GetMethod("TryReadPrivateOwnerWorldList", all).Invoke(coop, args) &&
                args[1] == null && (string)args[3] == "Not ready.",
                "the real disabled list entry returns before accessing Unity, filesystem or ownership");
        });
    }

    private static void VerifyEmbeddedPrivateOwnerWorldListStorage(string temp)
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Storage(string name) => assembly.GetType("SailwindCoop.WorldServer." + name, true);
            Type Runtime(string name) => assembly.GetType("SailwindCoop.Runtime." + name, true);
            object Invoke(Type type, object target, string name, params object[] args) =>
                type.GetMethod(name, all).Invoke(target, args);
            var writerType = Storage("CheckpointWriter");
            var dbType = Storage("WorldDatabase");
            var identity = Storage("IdentityCrypto");
            var origin = Storage("EmbeddedWorldOrigin");
            var features = Storage("DedicatedWorldProfile").GetField("RequiredFeatures", all).GetValue(null);
            KeyValuePair<Guid, string> Key(string name)
            {
                var fixture = Invoke(identity, null, "LoadOrCreateKeyFile", Path.Combine(temp, name + ".key"));
                var type = fixture.GetType();
                var secret = (byte[])type.GetField("PrivateKey", all).GetValue(fixture);
                Array.Clear(secret, 0, secret.Length);
                return new KeyValuePair<Guid, string>((Guid)type.GetField("PlayerId", all).GetValue(fixture),
                    (string)Invoke(identity, null, "ToHex", type.GetField("PublicKey", all).GetValue(fixture)));
            }

            var own = Key("owner");
            var foreign = Key("other");
            string root = Path.Combine(temp, "worlds");
            IDisposable Seed(Guid id, KeyValuePair<Guid, string> key, out long generation)
            {
                var db = Activator.CreateInstance(dbType);
                dbType.GetField("WorldId", all).SetValue(db, id.ToString("N"));
                Invoke(dbType, db, "InitializeDurableCommandWorld", features);
                Invoke(origin, null, "RecordNew", db, key.Key, key.Value);
                var writer = (IDisposable)Activator.CreateInstance(writerType, Path.Combine(root, id.ToString("N")));
                try
                {
                    Invoke(writerType, writer, "AcquireWorldLock");
                    Invoke(writerType, writer, "CreateFreshDurableCommandLayout", features);
                    var cut = Invoke(writerType, writer, "WriteCheckpoint", db,
                        Array.CreateInstance(Storage("OperationReceiptRecord"), 0));
                    generation = (long)cut.GetType().GetField("Generation", all).GetValue(cut);
                    return writer;
                }
                catch { writer.Dispose(); throw; }
            }

            object List(string path = null) =>
                Invoke(writerType, null, "ReadPrivateQaSavedWorlds", path ?? root, own.Key, own.Value);
            bool Flag(object list, string field) => (bool)list.GetType().GetField(field, all).GetValue(list);
            KeyValuePair<Guid, long>[] Rows(object list) => ((IEnumerable)list.GetType().GetField("Worlds", all).GetValue(list))
                .Cast<object>().Select(e => new KeyValuePair<Guid, long>((Guid)e.GetType().GetField("WorldId", all).GetValue(e),
                    (long)e.GetType().GetField("Generation", all).GetValue(e))).ToArray();
            bool Only(object list, Guid id, long generation) =>
                Rows(list).SequenceEqual(new[] { new KeyValuePair<Guid, long>(id, generation) });
            byte[] Bytes(string path)
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var data = new MemoryStream();
                file.CopyTo(data);
                return data.ToArray();
            }
            Dictionary<string, byte[]> Snapshot() => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .ToDictionary(p => p, Bytes, StringComparer.OrdinalIgnoreCase);
            void AddManifestMetadata(string file, string fields)
            {
                string json = File.ReadAllText(file);
                File.WriteAllText(file, json.Insert(json.LastIndexOf('}'), ",\n" + fields + "\n"));
            }
            Assert(!Flag(List(), "Unavailable") && Rows(List()).Length == 0 && !Directory.Exists(root),
                "a not-yet-created private root is an empty listing and stays absent");

            Guid stopped = Guid.NewGuid(), foreignWorld = Guid.NewGuid(), busy = Guid.NewGuid(), broken = Guid.NewGuid(),
                uninitialized = Guid.NewGuid(), packTooLarge = Guid.NewGuid(), incomplete = Guid.NewGuid();
            using (Seed(stopped, own, out _)) { }
            var good = List();
            long saved = Rows(good).Single().Value;
            Assert(Only(good, stopped, saved) && saved > 0 &&
                !Flag(good, "Skipped"), "the exact published stopped world is listed");
            using (Seed(foreignWorld, foreign, out _)) { }
            var mixed = List();
            Assert(Only(mixed, stopped, saved) && !Flag(mixed, "Skipped"),
                "a different registered owner does not list a UUID or a per-world diagnostic for another slot");
            string foreignProfiles = Directory.EnumerateFiles(Path.Combine(root, foreignWorld.ToString("N")), "profiles.bin",
                SearchOption.AllDirectories).Single();
            File.Delete(foreignProfiles);
            var uninspectedForeign = List();
            Assert(Only(uninspectedForeign, stopped, saved) && !Flag(uninspectedForeign, "Skipped"),
                "after proving another owner, do not inspect that world's profile member even for completeness");
            string stoppedPointer = Path.Combine(root, stopped.ToString("N"), "current.manifest");
            AddManifestMetadata(stoppedPointer,
                "\"LegacyNote\": \"Braces {[]}, a quoted \\\"name\\\", and a slash \\\\ stay in the string.\",\n" +
                "\"LegacyFlag\": true, \"LegacyScore\": -8, \"LegacyNone\": null /* { [legacy comment] } */");
            var flat = List();
            Assert(Only(flat, stopped, saved) && !Flag(flat, "Skipped"),
                "unknown flat scalars, escaped quoted punctuation and legacy comments remain readable");

            Guid nestedPointer = Guid.NewGuid(), nestedMember = Guid.NewGuid();
            using (Seed(nestedPointer, own, out _)) { }
            using (Seed(nestedMember, own, out _)) { }
            AddManifestMetadata(Path.Combine(root, nestedPointer.ToString("N"), "current.manifest"),
                "\"FolderMetadata\": { \"Label\": \"Old co-op world\" }");
            string member = Directory.EnumerateFiles(Path.Combine(root, nestedMember.ToString("N")), "manifest.json",
                SearchOption.AllDirectories).Single();
            AddManifestMetadata(member, "\"OldNames\": [\"First voyage\"]");
            var beforeNested = Snapshot();
            var nested = List();
            var afterNested = Snapshot();
            Assert(Only(nested, stopped, saved) && Flag(nested, "Skipped") && !Flag(nested, "Unavailable") &&
                beforeNested.Count == afterNested.Count &&
                beforeNested.All(p => afterNested.TryGetValue(p.Key, out var same) && p.Value.SequenceEqual(same)),
                "non-scalar primary or member metadata is skipped without altering either world or other rows");

            using (Seed(broken, own, out _)) { }
            string brokenCurrent = Path.Combine(root, broken.ToString("N"), "current.manifest");
            File.Copy(brokenCurrent, brokenCurrent + ".bak");
            File.WriteAllText(brokenCurrent, "broken");
            string empty = Path.Combine(root, uninitialized.ToString("N"));
            Directory.CreateDirectory(empty);
            using (Seed(incomplete, own, out _)) { }
            string missingProfiles = Directory.EnumerateFiles(Path.Combine(root, incomplete.ToString("N")), "profiles.bin",
                SearchOption.AllDirectories).Single();
            File.Delete(missingProfiles);
            var withIncomplete = List();
            Assert(Only(withIncomplete, stopped, saved) && Flag(withIncomplete, "Skipped") && !File.Exists(missingProfiles),
                "a valid owner sidecar cannot advertise an incomplete generation or cause member repair");
            using (Seed(packTooLarge, own, out _)) { }
            string pack = Directory.EnumerateFiles(Path.Combine(root, packTooLarge.ToString("N")), "sidecars.pack",
                SearchOption.AllDirectories).Single();
            using (var expanded = new FileStream(pack, FileMode.Open, FileAccess.Write)) expanded.SetLength(5 * 1024 * 1024);

            using (Seed(busy, own, out _))
            {
                var before = Snapshot();
                var list = List();
                Assert(Only(list, stopped, saved) && Flag(list, "Skipped") &&
                    !Flag(list, "Unavailable") && !Flag(list, "Limited"),
                    "active lock, damaged primary with good backup, missing lock and oversized metadata are skipped");
                var after = Snapshot();
                Assert(before.Count == after.Count && before.All(p => after.TryGetValue(p.Key, out var same) &&
                    p.Value.SequenceEqual(same)) && !File.Exists(Path.Combine(empty, "world.lock")),
                    "read-only browsing cannot repair a pointer, change a lock, or initialize a missing world");
            }
            var available = List();
            Assert(Rows(available).Select(x => x.Key).SequenceEqual(new[] { stopped, busy }.OrderBy(id => id)),
                "after releasing the existing writer lease the saved world appears; rows have deterministic order");

            var pinType = Runtime("EmbeddedUnityQaOwnerPin");
            var proofType = Runtime("EmbeddedPrivateOwnerActionProof");
            var browser = Runtime("EmbeddedPrivateOwnerWorldBrowser");
            string run = Guid.NewGuid().ToString("N"), witness = new string('a', 64);
            object Proof(int slot, string proofRun, string digest) => Activator.CreateInstance(proofType, all, null,
                new object[] { Activator.CreateInstance(pinType, all, null, new object[] { proofRun, slot, own.Key, own.Value }, null), digest }, null);
            object pinned = Proof(2, run, witness);
            bool Choose(object current, Guid id) =>
                (bool)Invoke(browser, null, "AllowsDisplayedChoice", available, pinned, pinned, current, id);
            Assert(Choose(pinned, stopped) && !Choose(pinned, foreignWorld) && !Choose(pinned, Guid.Empty) &&
                !Choose(Proof(3, run, witness), stopped) && !Choose(Proof(2, run + "-changed", witness), stopped) &&
                !Choose(Proof(2, run, new string('b', 64)), stopped),
                "an explicit row UUID matches only the same proven run, slot, owner and manifest; no other UUID can be picked");

            string rootBound = Path.Combine(temp, "root-bound"), candidateBound = Path.Combine(temp, "candidate-bound");
            Directory.CreateDirectory(rootBound);
            Directory.CreateDirectory(candidateBound);
            int entryLimit = (int)writerType.GetField("PrivateQaWorldListEntryLimit", all).GetRawConstantValue();
            int candidateLimit = (int)writerType.GetField("PrivateQaWorldListCandidateLimit", all).GetRawConstantValue();
            for (int i = 0; i <= entryLimit; ++i) File.WriteAllText(Path.Combine(rootBound, "other" + i), "ignored");
            for (int i = 0; i <= candidateLimit; ++i) Directory.CreateDirectory(Path.Combine(candidateBound, Guid.NewGuid().ToString("N")));
            Assert(Flag(List(rootBound), "Limited") && !Flag(List(rootBound), "Skipped") &&
                Flag(List(candidateBound), "Limited") && Flag(List(candidateBound), "Skipped") &&
                Rows(List(candidateBound)).Length == 0,
                "every root entry and every canonical world probe has a separate bound");
        });
    }
}
