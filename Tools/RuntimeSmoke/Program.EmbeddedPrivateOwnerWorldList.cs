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
            var startup = module.GetType("SailwindCoop.WorldServer.PlayableWorldStartup");
            var config = module.GetType("SailwindCoop.WorldServer.ServerConfig");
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
                Calls(coop, "ForgetStalePrivateOwnerWorldPick").Contains("get_CurrentSlot") &&
                Calls(coop, "ForgetStalePrivateOwnerWorldPick").Contains("HasEmbeddedCandidate"),
                "the private panel requests a list only from its Refresh action and re-pins any explicit UUID pick");
            string[] writers = { "TryInvokePrivateOwnerHostAction", "TrySelectPrivateOwnedWorld", "TryStartPrivateOwnerSession",
                "TryStartPreparedOwner", "TryConnectEmbeddedOwner", "AcquireWorldLock", "WriteCheckpoint", "LoadWorldState",
                "LoadProfiles", "LoadMarkets", "ReadCheckpointTemplate" };
            Assert(!new[] { "DrawPrivateOwnerSavedWorlds", "RefreshPrivateOwnerWorldList", "TryReadPrivateOwnerWorldList",
                "ChoosePrivateOwnerSavedWorld" }.SelectMany(n => Calls(coop, n)).Intersect(writers).Any() &&
                !Calls(writer, "ReadPrivateQaSavedWorldHint").Intersect(writers).Any() &&
                Calls(writer, "ReadPrivateQaSavedWorlds").Contains("OpenExistingStoppedWorld") &&
                Calls(client, "TryReadPrivateOwnerWorldListForSlot").Count(n => n == "TryReadPrivateOwnerWorldListSlot") == 2,
                "listing never opens a writer, loads private player records, selects storage, or starts world admission");
            var read = Calls(writer, "ReadPrivateQaSavedWorldHint");
            var core = Calls(config, "ReadRequiredPrimaryConfigCore");
            int firstByte = Array.IndexOf(core, "ReadBytes");
            Assert(read.Count(c => c == "ReadPrivateQaWorldListPrimaryConfig") == 1 &&
                Array.IndexOf(read, "TryDecode") < Array.IndexOf(read, "ReadPrivateQaWorldListPrimaryConfig") &&
                read.Contains("RequiresStandaloneForServerPlugins") &&
                Calls(startup, "ValidateEmbeddedConfig").Contains("RequiresStandaloneForServerPlugins") &&
                Calls(config, "ReadPrivateQaWorldListPrimaryConfig").Contains("ReadRequiredPrimaryConfigCore") &&
                core.Count(c => c == "ReadBytes") == 1 && core.Count(c => c == "Matches") == 2 &&
                Array.IndexOf(core, "Matches") < firstByte && Array.LastIndexOf(core, "Matches") > firstByte &&
                core.Contains("ParseObjectWithBudget") &&
                Calls(module.GetType("SailwindCoop.Runtime.EmbeddedPrivateOwnerWorldBrowser"), "AllowsDisplayedChoice")
                    .Contains("HasEmbeddedCandidate") &&
                !read.Any(c => c.Contains("RegisterServerPlugin") || c.Contains("Scan")),
                "owned-origin precedes the single bounded primary read; the same startup predicate only labels and filters browser hints");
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
            string ConfigPath(Guid id) => Path.Combine(root, id.ToString("N"), "server.config.json");
            IDisposable Seed(Guid id, KeyValuePair<Guid, string> key, out long generation, bool serverPlugins = false)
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
                    var cfgType = Storage("ServerConfig");
                    var cfg = Activator.CreateInstance(cfgType);
                    cfgType.GetField("WorldId", all).SetValue(cfg, id.ToString("N"));
                    cfgType.GetField("WorldDirectory", all).SetValue(cfg, ".");
                    cfgType.GetField("EnableServerPlugins", all).SetValue(cfg, serverPlugins);
                    if (serverPlugins)
                    {
                        cfgType.GetField("ServerPluginsDirectory", all).SetValue(cfg, Path.Combine(temp, "absent-plugin-root"));
                        var permissions = (IDictionary<string, List<string>>)cfgType.GetField("ServerPluginPermissions", all).GetValue(cfg);
                        permissions.Add("com.fixture.no-load", new List<string> { "inspect { brackets [in text] }", "inspect \"quoted\"" });
                    }
                    File.WriteAllText(ConfigPath(id), (string)Invoke(cfgType, cfg, "ToJson"));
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
            object[] Hints(object list) => ((IEnumerable)list.GetType().GetField("Worlds", all).GetValue(list)).Cast<object>().ToArray();
            Guid HintId(object entry) => (Guid)entry.GetType().GetField("WorldId", all).GetValue(entry);
            KeyValuePair<Guid, long>[] Rows(object list) => Hints(list).Select(e => new KeyValuePair<Guid, long>(HintId(e),
                (long)e.GetType().GetField("Generation", all).GetValue(e))).ToArray();
            bool NeedsStandalone(object list, Guid id)
            {
                var hint = Hints(list).Single(e => HintId(e) == id);
                return (bool)hint.GetType().GetField("RequiresStandaloneForServerPlugins", all).GetValue(hint);
            }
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

            root = Path.Combine(temp, "plugin-worlds");
            Guid selectable = Guid.NewGuid(), pluginWorld = Guid.NewGuid(), privateForeign = Guid.NewGuid();
            using (Seed(selectable, own, out _)) { }
            long pluginCut;
            using (Seed(pluginWorld, own, out pluginCut, serverPlugins: true)) { }
            using (Seed(privateForeign, foreign, out _, serverPlugins: true)) { }
            File.WriteAllText(ConfigPath(privateForeign), "unreadable foreign configuration");
            var beforePlugins = Snapshot();
            var pluginRows = List();
            bool Pick(object rows, Guid id) =>
                (bool)Invoke(browser, null, "AllowsDisplayedChoice", rows, pinned, pinned, pinned, id);
            Assert(Rows(pluginRows).Length == 2 && !Flag(pluginRows, "Skipped") &&
                NeedsStandalone(pluginRows, pluginWorld) && !NeedsStandalone(pluginRows, selectable) &&
                Pick(pluginRows, selectable) && !Pick(pluginRows, pluginWorld) && !Pick(pluginRows, privateForeign) &&
                !Directory.Exists(Path.Combine(temp, "absent-plugin-root")),
                "nested ordinary plugin config gives an owned but nonselectable hint; foreign config and plugin files are not inspected");
            Assert(beforePlugins.Count == Snapshot().Count && beforePlugins.All(p => p.Value.SequenceEqual(Bytes(p.Key))),
                "labelling an owned world does not alter any primary, lock, plugin directory, or checkpoint");
            var choice = Invoke(Storage("PlayableWorldSelection"), null, "Continue", pluginWorld.ToString("N"), 1UL, pluginCut);
            try
            {
                Invoke(Storage("PlayableWorldStartup"), null, "PrepareEmbedded", Path.Combine(root, pluginWorld.ToString("N")), choice);
                throw new Exception("Embedded startup cannot prepare a world with server plugins.");
            }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException)
            {
                Assert(e.InnerException.Message == "Server plugins require the standalone Dedicated server.",
                    "typing the UUID still reaches the unchanged actual startup refusal without opening a host");
            }

            Guid tooDeep = Guid.NewGuid(), tooMany = Guid.NewGuid(), backupOnly = Guid.NewGuid();
            using (Seed(tooDeep, own, out _)) { }
            using (Seed(tooMany, own, out _)) { }
            using (Seed(backupOnly, own, out _)) { }
            AddManifestMetadata(ConfigPath(tooDeep), "\"Extra\": " + new string('[', 9) + "0" + new string(']', 9));
            AddManifestMetadata(ConfigPath(tooMany), "\"Wide\": [" + string.Join(",", Enumerable.Repeat("0", 16 * 1024 + 1)) + "]");
            File.Move(ConfigPath(backupOnly), ConfigPath(backupOnly) + ".bak");
            var unknownBefore = Snapshot();
            var limitedConfig = List();
            Assert(Flag(limitedConfig, "Skipped") && !Flag(limitedConfig, "Unavailable") &&
                Rows(limitedConfig).Length == 2 && Pick(limitedConfig, selectable) && !Pick(limitedConfig, pluginWorld) &&
                !Pick(limitedConfig, tooDeep) && !Pick(limitedConfig, tooMany) && !Pick(limitedConfig, backupOnly) &&
                unknownBefore.Count == Snapshot().Count && unknownBefore.All(p => p.Value.SequenceEqual(Bytes(p.Key))),
                "bounded nesting, value count and primary-only reads skip unknown configs without fallback, labels or writes");

            Guid linkedConfig = Guid.NewGuid();
            using (Seed(linkedConfig, own, out _, serverPlugins: true)) { }
            string alias = Path.Combine(temp, "config-alias.json");
            Assert(TryCreateQaGuestScratchHardLink(alias, ConfigPath(linkedConfig), IntPtr.Zero),
                "create a real NTFS hard link to the disposable test primary");
            var beforeAlias = Snapshot();
            var aliased = List();
            Assert(Flag(aliased, "Skipped") && Rows(aliased).Length == 2 &&
                !Rows(aliased).Any(row => row.Key == linkedConfig) &&
                beforeAlias.Count == Snapshot().Count && beforeAlias.All(p => p.Value.SequenceEqual(Bytes(p.Key))) &&
                File.ReadAllBytes(alias).SequenceEqual(File.ReadAllBytes(ConfigPath(linkedConfig))),
                "matching bytes through a hard link do not identify an independent stopped-world config; neither link is changed");
        });
    }
}
