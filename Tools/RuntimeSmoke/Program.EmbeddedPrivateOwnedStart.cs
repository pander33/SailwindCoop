using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyEmbeddedPrivateOwnedStart(string temp)
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var module = plugin.MainModule;
            TypeDefinition Runtime(string name) => module.GetType("SailwindCoop.Runtime." + name);
            MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(
                i => i.Operand is MethodReference call && call.Name == name);

            var coop = Runtime("CoopBehaviour");
            var selector = Find(coop, "TrySelectPrivateOwnedWorld");
            var driver = Find(coop, "TryStartPrivateOwnerSession");
            var client = Runtime("DedicatedClientSession");
            var host = Runtime("EmbeddedHostController");
            var candidates = module.GetType("SailwindCoop.WorldServer.EmbeddedStartCandidates");
            var build = Find(client, "TryCreatePrivateOwnedWorldSelection");
            Assert(Calls(selector, "CanSelectPrivateOwner") && Calls(selector, "get_RecoveryRequired") &&
                Calls(selector, "TrySelectPrivateOwnedWorldForSlot") &&
                !Calls(selector, "get_PrivateOwnerContinuation") && !Calls(driver, "get_PrivateOwnerContinuation") &&
                !Calls(selector, "TryStartPrivateOwnerSession") && !Calls(selector, "TryConnectEmbeddedOwner") &&
                Calls(build, "SelectNew") && Calls(build, "SelectCurrent") && Calls(build, "ForOwnedWorld"),
                "the private selector returns storage only; it cannot start or grant the client");
            var start = Find(coop, "TryStartPreparedOwner");
            Assert(Calls(driver, "TryPreparePrivateUnityQaOwner") && Calls(driver, "TryStartPreparedOwner") &&
                Calls(start, "TryStartOwnerListener") && Calls(start, "TryConnectEmbeddedOwner") &&
                Calls(Find(coop, "TryPublishOwnerJoin"), "MatchesApproval") &&
                Calls(Find(host.NestedTypes.Single(t => t.Name == "PrivateQaOwnerLink"), "MatchesApproval"),
                    "HasPrivateUnityQaMatchingCanonicalOffers") &&
                Calls(Find(host, "TryPreparePrivateUnityQaOwner"), "TryResolvePrivateUnityOwnerWorld") &&
                Calls(Find(host, "TryPreparePrivateUnityQaOwner"), "TryPinPrivateUnityOwnerForSelection") &&
                Calls(Find(host, "TryOpenOwnerCore"), "Revalidate") &&
                Calls(Find(host.NestedTypes.Single(t => t.Name == "UnityOwnerPreparation"), "Revalidate"),
                    "TryRevalidatePrivateUnityOwnerSelection") &&
                new[] { "TryPreparePrivateUnityQaAccess", "TryBindPrivateUnityQaOrdinary" }.All(
                    m => Calls(Find(host, m), "TryRevalidatePrivateUnityOwnerSelection")),
                "owned storage runs through the same pinned ordinary start and live admission, not a second connection");
            Assert(Calls(Find(candidates, "TryPrepareUnityQaAccess"), "get_IsNew") &&
                Calls(Find(candidates, "Release"), "get_IsNew"),
                "typed New is recognized by semantics at first access and writer retirement");
        }

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Runtime(string name) => assembly.GetType("SailwindCoop.Runtime." + name, true);
            Type Storage(string name) => assembly.GetType("SailwindCoop.WorldServer." + name, true);
            object Invoke(Type type, object target, string name, params object[] args) =>
                type.GetMethod(name, all).Invoke(target, args);
            var isolation = Runtime("IsolatedUnityQa");
            var runState = isolation.GetProperty("VerifiedRunId", all);
            var runRoot = isolation.GetField("_verifiedOwnerRunRoot", all);
            var configState = isolation.GetField("_verifiedOwnerConfig", all);
            object originalRun = runState.GetValue(null), originalRunRoot = runRoot.GetValue(null), originalConfig = configState.GetValue(null);
            string run = Guid.NewGuid().ToString("N");
            string config = Path.Combine(temp, "clientA", "BepInEx", "config");
            string configKeys = Path.Combine(config, "SailwindCoop");
            Directory.CreateDirectory(configKeys);
            string KeyPath(int slot) => Path.Combine(configKeys,
                (string)Invoke(Runtime("LocalInstanceSlot"), null, "FormatSlotFileName", "coop_identity.key", slot));
            string key = KeyPath(2), other = KeyPath(3);
            var identity = Storage("IdentityCrypto");
            var pinType = Runtime("EmbeddedUnityQaOwnerPin");
            var client = Runtime("DedicatedClientSession");
            var host = Runtime("EmbeddedHostController");
            var selected = Storage("PlayableWorldSelection");
            var descriptor = Storage("EmbeddedOwnedWorld");

            object SeedPin(string path, int slot)
            {
                var fixture = Invoke(identity, null, "LoadOrCreateKeyFile", path);
                var privateKey = (byte[])fixture.GetType().GetField("PrivateKey", all).GetValue(fixture);
                Array.Clear(privateKey, 0, privateKey.Length);
                object[] args = { run, slot, path, null };
                Assert((bool)Invoke(pinType, null, "TryReadExisting", args), "seeded isolated key has a readable public pin");
                return args[3];
            }
            bool Choose(Guid? existing, string profileConfig, string identityPath, object pin, out object choice)
            {
                var args = new object[] { existing, profileConfig, identityPath, pin, null };
                bool ok = (bool)Invoke(client, null, "TryCreatePrivateOwnedWorldSelection", args);
                choice = args[4];
                return ok;
            }
            bool Resolve(object choice, out string world)
            {
                var args = new[] { choice, null };
                bool ok = (bool)Invoke(host, null, "TryResolvePrivateUnityOwnerWorld", args);
                world = (string)args[1];
                return ok;
            }
            object Owned(object choice) => selected.GetProperty("OwnedWorld", all).GetValue(choice);
            string WorldId(object owned) => (string)descriptor.GetProperty("WorldId", all).GetValue(owned);
            bool IsNew(object choice) => (bool)selected.GetProperty("IsNew", all).GetValue(choice);
            var cfgType = Storage("ServerConfig");
            ICollection<string> Keys(object configValue, string field) =>
                (ICollection<string>)cfgType.GetField(field, all).GetValue(configValue);
            void PrepareAccess(string directory, object choice, object pin, string publicKey)
            {
                var candidatesType = Storage("EmbeddedStartCandidates");
                using var candidates = (IDisposable)Activator.CreateInstance(candidatesType, nonPublic: true);
                object[] prep = { directory, choice, null };
                Assert((bool)Invoke(candidatesType, candidates, "TryPrepare", prep) &&
                    (bool)Invoke(candidatesType, candidates, "TryPrepareUnityQaAccess", prep[2], pin),
                    "the existing ordinary candidate can prepare this typed selection without opening a server");
                object startup = candidatesType.GetField("_prepared", all).GetValue(candidates);
                object cfg = startup.GetType().GetField("Config", all).GetValue(startup);
                Assert(Keys(cfg, "WhitelistIds").SequenceEqual(new[] { publicKey }) && Keys(cfg, "AdminIds").Count == 0 &&
                    ((string)cfgType.GetField("AdminToken", all).GetValue(cfg)).Length == 0,
                    "the existing exact-owner ACL is retained, with no administrator or token");
            }

            try
            {
                runState.SetValue(null, run); runRoot.SetValue(null, temp); configState.SetValue(null, config);
                var pin = SeedPin(key, 2);
                var wrong = SeedPin(other, 3);
                var originalKey = File.ReadAllBytes(key);
                Guid owner = (Guid)pinType.GetField("PlayerId", all).GetValue(pin);
                string ownerKey = (string)pinType.GetField("PublicKey", all).GetValue(pin);
                Assert(Choose(null, config, key, pin, out var first) && IsNew(first) &&
                    Choose(null, config, key, pin, out var next) && WorldId(Owned(first)) != WorldId(Owned(next)),
                    "each New creates a distinct immutable storage choice without retaining an older attempt");
                string root = Path.Combine(temp, "worlds");
                string id = WorldId(Owned(first));
                Assert(Resolve(first, out var directory) && directory == Path.Combine(root, id) &&
                    !Directory.Exists(root) && File.ReadAllBytes(key).SequenceEqual(originalKey),
                    "the pinned selection resolves under A's world root without creating a world or replacing a key");
                Assert(!Choose(Guid.Empty, config, key, pin, out _) &&
                    !Choose(Guid.NewGuid(), config, key, pin, out _) && !Directory.Exists(root) &&
                    !Choose(null, config, other, pin, out _) && !Choose(null, config, key, wrong, out _) &&
                    !Choose(null, config + "-elsewhere", key, pin, out _),
                    "empty/missing Continue, wrong slot and unverified config cannot silently select New");
                PrepareAccess(directory, first, pin, ownerKey);
                Assert(!Directory.Exists(directory), "preparing New admission writes no world or published ACL");
                File.Copy(other, key, overwrite: true);
                Assert(!Choose(null, config, key, pin, out _),
                    "replacing the key at the same slot path cannot reuse the previous pin");
                File.WriteAllBytes(key, originalKey);

                var foreign = Invoke(descriptor, null, "SelectNew", Path.Combine(temp, "foreign"), key);
                Assert(!Resolve(Invoke(selected, null, "ForOwnedWorld", foreign), out var redirected) && redirected == null,
                    "an otherwise valid descriptor from a foreign root cannot redirect the private controller");
                Assert(Resolve(selected.GetField("New", all).GetValue(null), out var legacy) &&
                    legacy == Path.Combine(root, "embedded-owner"), "legacy private diagnostic remains confined to its old fixture");

                // Seed a legal, stopped checkpoint with the actual shared writer,
                // without running Unity, a transport, or an active world server.
                var dbType = Storage("WorldDatabase");
                object db = Activator.CreateInstance(dbType);
                dbType.GetField("WorldId", all).SetValue(db, id);
                object features = Storage("DedicatedWorldProfile").GetField("RequiredFeatures", all).GetValue(null);
                Invoke(dbType, db, "InitializeDurableCommandWorld", features);
                Invoke(Storage("EmbeddedWorldOrigin"), null, "RecordNew", db, owner, ownerKey);
                var writerType = Storage("CheckpointWriter");
                using (var writer = (IDisposable)Activator.CreateInstance(writerType, directory))
                {
                    Invoke(writerType, writer, "AcquireWorldLock");
                    Invoke(writerType, writer, "CreateFreshDurableCommandLayout", features);
                    Invoke(writerType, writer, "WriteCheckpoint", db, Array.CreateInstance(Storage("OperationReceiptRecord"), 0));
                    object cfg = Activator.CreateInstance(cfgType);
                    cfgType.GetField("WorldId", all).SetValue(cfg, id);
                    cfgType.GetField("WorldDirectory", all).SetValue(cfg, ".");
                    Keys(cfg, "WhitelistIds").Add(ownerKey);
                    File.WriteAllText(Path.Combine(directory, "server.config.json"), (string)Invoke(cfgType, cfg, "ToJson"));
                    Assert(!Choose(Guid.ParseExact(id, "N"), config, key, pin, out _),
                        "a fully populated world cannot be selected behind its live writer");
                }
                var pointer = Path.Combine(directory, "current.manifest");
                var current = File.ReadAllBytes(pointer);
                Assert(Choose(Guid.ParseExact(id, "N"), config, key, pin, out var resume) && !IsNew(resume) &&
                    WorldId(Owned(resume)) == id && (long)descriptor.GetProperty("Generation", all).GetValue(Owned(resume)) > 0L &&
                    Resolve(resume, out var reopened) && reopened == directory && File.ReadAllBytes(pointer).SequenceEqual(current),
                    "a fresh UUID selection reopens the same verified stopped cut, without the prior selection object or pointer writes");
                string savedConfig = Path.Combine(directory, "server.config.json");
                byte[] configBefore = File.ReadAllBytes(savedConfig);
                PrepareAccess(directory, resume, pin, ownerKey);
                Assert(configBefore.SequenceEqual(File.ReadAllBytes(savedConfig)) && current.SequenceEqual(File.ReadAllBytes(pointer)),
                    "Continue's pre-open checks do not publish configuration or alter the saved cut");
                Assert(!Choose(Guid.ParseExact(id, "N"), config, other, wrong, out _),
                    "an existing, valid key for another slot does not transfer an existing world");
            }
            finally
            {
                runState.SetValue(null, originalRun);
                runRoot.SetValue(null, originalRunRoot);
                configState.SetValue(null, originalConfig);
            }
        });
    }
}
