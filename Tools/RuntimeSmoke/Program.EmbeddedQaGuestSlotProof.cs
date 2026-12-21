using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TryCreateQaGuestScratchHardLink(string link, string target, IntPtr reserved);

    private static void VerifyEmbeddedGuestSlotProofBoundary()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        TypeDefinition Runtime(string name) => module.GetType("SailwindCoop.Runtime." + name);
        var client = Runtime("DedicatedClientSession");
        var proof = Runtime("EmbeddedUnityQaGuestSlotProof");
        var load = client.Methods.Single(m => m.Name == "EnsureIdentityLoaded");
        var identity = module.GetType("SailwindCoop.WorldServer.IdentityCrypto");
        bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(
            i => i.Operand is MethodReference call && call.Name == name);
        if (proof == null)
        {
            Assert(Runtime("EmbeddedUnityQaStagePin") == null && Runtime("EmbeddedUnityQaRegularHandle") == null &&
                Calls(load, "LoadOrCreateKeyFile") && !Calls(load, "ObservePrivateQaGuestCache") &&
                !client.Methods.Any(m => m.Name == "TryReadPrivateQaGuestSlotProof" || m.Name == "LoadPrivateQaIdentityWithOrigin") &&
                !identity.Methods.Any(m => m.Name == "LoadOrCreateKeyFileObserved"), "release has no B proof, handle check or loader hook");
            return;
        }

        Assert(!proof.IsPublic && proof.Fields.Select(f => f.Name).OrderBy(n => n).SequenceEqual(
                new[] { "PlayerId", "PublicKey", "Slot", "Stage" }) &&
            proof.Fields.All(f => f.IsInitOnly && !f.IsPublic), "only immutable public profile facts leave the cache");
        var calls = load.Body.Instructions.Where(i => i.Operand is MethodReference).Select(i => ((MethodReference)i.Operand).Name).ToList();
        var read = client.Methods.Single(m => m.Name == "TryReadPrivateQaGuestSlotProof");
        var core = client.Methods.Single(m => m.Name == "TryReadPrivateQaGuestSlotProofCore");
        var observe = client.Methods.Single(m => m.Name == "ObservePrivateQaGuestCache");
        var capture = client.Methods.Single(m => m.Name == "TryCapturePrivateQaGuestPrimary");
        var wrapper = client.Methods.Single(m => m.Name == "LoadPrivateQaIdentityWithOrigin");
        var native = Runtime("EmbeddedUnityQaRegularHandle").Methods.Single(m => m.Name == "Matches");
        var prohibited = new[] { "LoadOrCreateKeyFile", "ReadExistingKeyFile", "Sign", "Send", "Connect", "TryBindPrivateUnityQaOrdinary",
            "TryPrepareUnityQaAccess", "NewWorld", "TryFinalizeShutdown" };
        Assert(calls.IndexOf(wrapper.Name) >= 0 && Calls(wrapper, "LoadOrCreateKeyFileObserved") &&
            calls.IndexOf("ObservePrivateQaGuestCache") > calls.IndexOf("set_PlayerId") &&
            Calls(read, "get_ConfigPath") && Calls(read, core.Name) &&
            Calls(capture, "WithActivePrivateQaLease") &&
            Calls(observe, "WithActivePrivateQaLease") && Calls(core, "WithActivePrivateQaLease") &&
            new[] { read, core, observe, capture, native }.All(m => !prohibited.Any(p => Calls(m, p))) &&
            !Calls(native, "Read") && !Calls(native, "Open") && Calls(native, "get_SafeFileHandle") &&
            CalledOnlyByOrdinarySetup(),
            "a private observation is sourced only by the already-open normal loader; no guest read path opens keys or connects");

        bool CalledOnlyByOrdinarySetup() => module.Types.SelectMany(t => t.Methods).Where(m => m.HasBody && m != load)
            .All(m => !Calls(m, wrapper.Name));
    }

    private static void VerifyEmbeddedGuestSlotProofFromHeldProfile()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Runtime(string name, bool required = true) => assembly.GetType("SailwindCoop.Runtime." + name, required);
            Type Storage(string name) => assembly.GetType("SailwindCoop.WorldServer." + name, true);
            object Invoke(Type type, object target, string name, params object[] args) =>
                type.GetMethod(name, all).Invoke(target, args);

            var stageType = Runtime("EmbeddedUnityQaStagePin", false);
            if (stageType == null)
            {
                var off = Runtime("IsolatedUnityQa").GetProperty("FixtureBuild", all);
                Assert(!(bool)off.GetValue(null) && Runtime("EmbeddedUnityQaGuestSlotProof", false) == null,
                    "an ordinary client has neither a fixture layout nor a guest proof source");
                return;
            }
            var iso = Runtime("IsolatedUnityQa");
            var slots = Runtime("LocalInstanceSlot");
            var identity = Storage("IdentityCrypto");
            var type = Runtime("DedicatedClientSession");
            var proofType = Runtime("EmbeddedUnityQaGuestSlotProof");
            var ownerType = Runtime("EmbeddedUnityQaOwnerPin");
            var liveLease = slots.GetField("_processLease", all);
            var priorLease = liveLease.GetValue(null);

            const string company = "Raw Lion Workshop";
            const string runEnv = "SAILWIND_COOP_UNITY_QA_RUN";
            const string pairEnv = "SAILWIND_COOP_UNITY_QA_PAIR_MANIFEST_SHA256";
            string oldRun = Environment.GetEnvironmentVariable(runEnv);
            string oldDigest = Environment.GetEnvironmentVariable(pairEnv);
            string run = Guid.NewGuid().ToString("N");
            string digest = new string('A', 64);
            string otherDigest = new string('B', 64);
            string safeTempNamespace = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "SailwindCoop.UnityQA"));
            string root = Path.Combine(safeTempNamespace, run);
            string A = Path.Combine(root, "clientA"), B = Path.Combine(root, "clientB");
            string Configuration(string copy) => Path.Combine(copy, "BepInEx", "config");
            string Locks(string copy) => Path.Combine(copy, "qa-instances");
            string KeyPath(string copy, int slot) => Path.Combine(Configuration(copy), "SailwindCoop",
                (string)Invoke(slots, null, "FormatSlotFileName", "coop_identity.key", slot));
            bool Select(string copy, string tag)
            {
                string product = "SailwindCoopUnityQA_" + run + "_" + tag;
                string saves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", company, product);
                return (bool)Invoke(iso, null, "TryConfigure", copy, Path.Combine(copy, "Sailwind_Data"),
                    Configuration(copy), saves, company, product);
            }
            object Pin(string sourceRun, string value)
            {
                var args = new object[] { sourceRun, value, null };
                return (bool)Invoke(stageType, null, "TryCreateExpected", args) ? args[2] : null;
            }
            const int slotB = 2;
            var expected = Pin(run, digest);
            var different = Pin(run, otherDigest);
            var otherRun = Pin(Guid.NewGuid().ToString("N"), digest);
            var client = FormatterServices.GetUninitializedObject(type);
            object Read(string config, object pin, int slot)
            {
                var args = new[] { config, pin, slot, null };
                bool ok = (bool)Invoke(type, client, "TryReadPrivateQaGuestSlotProofCore", args);
                Assert(ok == (args[3] != null), "a refusal never publishes a proof");
                return args[3];
            }
            object LoadAndObserve(string copy, int slot, out object origin)
            {
                object[] args = { Configuration(copy), KeyPath(copy, slot), null };
                object value = Invoke(type, client, "LoadPrivateQaIdentityWithOrigin", args);
                var valueType = value.GetType();
                var secret = (byte[])valueType.GetField("PrivateKey", all).GetValue(value);
                Array.Clear(secret, 0, secret.Length);
                InstallSyntheticCache(value, (Guid)valueType.GetField("PlayerId", all).GetValue(value));
                origin = args[2];
                Invoke(type, client, "ObservePrivateQaGuestCache", Configuration(copy), origin);
                return value;
            }

            Guid Actor(object value) => (Guid)value.GetType().GetField("PlayerId", all).GetValue(value);
            string Public(object value) => (string)Invoke(identity, null, "ToHex",
                value.GetType().GetField("PublicKey", all).GetValue(value));
            object SyntheticPublicCache(out Guid id, out string publicKey)
            {
                var value = Invoke(identity, null, "GenerateIdentity");
                var keyBytes = (byte[])value.GetType().GetField("PrivateKey", all).GetValue(value);
                Array.Clear(keyBytes, 0, keyBytes.Length);
                id = (Guid)value.GetType().GetField("PlayerId", all).GetValue(value);
                publicKey = (string)Invoke(identity, null, "ToHex", value.GetType().GetField("PublicKey", all).GetValue(value));
                return value;
            }
            void InstallSyntheticCache(object value, Guid id)
            {
                type.GetField("_identity", all).SetValue(client, value);
                type.GetProperty("PlayerId", all).SetValue(client, id);
            }
            IDisposable BorrowRealSlot(string copy)
            {
                object[] args = { Locks(copy), slotB, null, null };
                Assert((bool)Invoke(slots, null, "TryAcquireSpecificInDirectory", args), "hold the real synthetic private lease");
                liveLease.SetValue(null, args[2]);
                return (IDisposable)args[2];
            }

            try
            {
                Assert(expected != null && different != null && otherRun != null &&
                    Pin(run, new string('0', 64)) == null && Pin("A" + run.Substring(1), digest) == null,
                    "pair pin uses exact nonzero canonical run and bounded positive digest");
                Directory.CreateDirectory(A);
                Directory.CreateDirectory(B);
                Environment.SetEnvironmentVariable(runEnv, run);
                Environment.SetEnvironmentVariable(pairEnv, digest);
                Assert(Select(B, "B") && Read(Configuration(B), expected, slotB) == null &&
                    !Directory.Exists(Locks(B)), "the cold path does not allocate or read a profile");

                var placeholder = SyntheticPublicCache(out Guid synthetic, out _);
                InstallSyntheticCache(placeholder, synthetic);
                Invoke(type, client, "ObservePrivateQaGuestCache", Configuration(B), null);
                string primary = KeyPath(B, slotB);
                Assert(Read(Configuration(B), expected, slotB) == null && !File.Exists(primary),
                    "a synthetic cache without ordinary provenance neither attests an origin nor creates a file");
                Guid actor;
                string key;
                using (BorrowRealSlot(B))
                {
                    var newlyCreated = LoadAndObserve(B, slotB, out object newOrigin);
                    actor = Actor(newlyCreated);
                    key = Public(newlyCreated);
                    Assert(actor != Guid.Empty && newOrigin == null && File.Exists(primary) &&
                        Read(Configuration(B), expected, slotB) == null,
                        "ordinary minting succeeds exactly as before but is not a primary-read observation");
                }
                liveLease.SetValue(null, null);
                using (BorrowRealSlot(A))
                {
                    Assert(Actor(LoadAndObserve(B, slotB, out var crossed)) == actor && crossed == null &&
                        Read(Configuration(B), expected, slotB) == null,
                        "the same slot number on A's lease cannot describe the B cache");
                }
                liveLease.SetValue(null, null);
                using (BorrowRealSlot(B))
                {
                    File.Copy(primary, KeyPath(B, slotB + 1));
                    Assert(Actor(LoadAndObserve(B, slotB + 1, out var wrong)) == actor && wrong == null &&
                        Read(Configuration(B), expected, slotB) == null, "ordinary reading of a different slot cannot attest this lease");
                    var cache = LoadAndObserve(B, slotB, out var origin);
                    var proof = Read(Configuration(B), expected, slotB);
                    Assert(origin != null && proof != null && (string)proofType.GetField("PublicKey", all).GetValue(proof) == key &&
                        (Guid)proofType.GetField("PlayerId", all).GetValue(proof) == actor,
                        "only the ordinary load of the exact verified primary can supply this cache observation");

                    SyntheticPublicCache(out Guid aId, out string aKey);
                    object Owner(Guid id, string pub) => Activator.CreateInstance(ownerType, all, null,
                        new object[] { run, 0, id, pub }, null);
                    bool Compare(object p, int slot, object owner) =>
                        (bool)Invoke(proofType, proof, "MatchesExpected", p, slot, owner);
                    Environment.SetEnvironmentVariable(pairEnv, otherDigest);
                    Assert(Compare(expected, slotB, Owner(aId, aKey)) && !Compare(expected, slotB, Owner(actor, key)) &&
                        !Compare(expected, slotB, Owner(aId, "not a public key")) &&
                        !Compare(different, slotB, Owner(aId, aKey)) && !Compare(otherRun, slotB, Owner(aId, aKey)) &&
                        Read(Configuration(A), expected, slotB) == null &&
                        Read(Configuration(B), expected, slotB + 1) == null &&
                        Read(Configuration(B), different, slotB) == null && Read(Configuration(B), expected, slotB) != null,
                        "foreign role, slot, owner, run or digest cannot inherit the observation; a late environment edit does not rebind it");
                    var replacement = SyntheticPublicCache(out Guid replacementId, out _);
                    InstallSyntheticCache(replacement, replacementId);
                    Assert(Read(Configuration(B), expected, slotB) == null, "the current identity must still match the exact observation");
                    InstallSyntheticCache(cache, actor);

                    string backup = primary + ".bak";
                    Directory.CreateDirectory(backup);
                    try
                    {
                        Assert(Read(Configuration(B), expected, slotB) == null &&
                            Actor(LoadAndObserve(B, slotB, out var invalidBackup)) == actor && invalidBackup == null,
                            "a nonregular backup invalidates QA observation without changing the primary load result");
                    }
                    finally { Directory.Delete(backup); }

                    File.Copy(primary, backup);
                    File.WriteAllText(primary, "synthetic unreadable primary");
                    Assert(Actor(LoadAndObserve(B, slotB, out var fallback)) == actor && fallback == null &&
                        Read(Configuration(B), expected, slotB) == null,
                        "ordinary backup recovery keeps the expected actor and never stamps the backup as a primary");
                    File.Copy(backup, primary, overwrite: true);
                    File.Delete(backup);

                    var failingObservation = (Func<FileStream, bool>)(_ => throw new IOException("synthetic QA metadata failure"));
                    object[] ordinary = { primary, failingObservation, true };
                    object unaffected = Invoke(identity, null, "LoadOrCreateKeyFileObserved", ordinary);
                    var unaffectedSecret = (byte[])unaffected.GetType().GetField("PrivateKey", all).GetValue(unaffected);
                    Array.Clear(unaffectedSecret, 0, unaffectedSecret.Length);
                    Assert(Actor(unaffected) == actor && !(bool)ordinary[2],
                        "an optional observer exception cannot change the ordinary identity or start fallback");

                    string twin = Path.Combine(B, "synthetic-primary-twin");
                    File.Move(primary, twin);
                    bool linked = false;
                    try
                    {
                        linked = TryCreateQaGuestScratchHardLink(primary, twin, IntPtr.Zero);
                        if (linked)
                        {
                            Assert(Actor(LoadAndObserve(B, slotB, out var alias)) == actor && alias == null &&
                                Read(Configuration(B), expected, slotB) == null,
                                "a linked ordinary key handle cannot establish B provenance");
                            Console.WriteLine("B synthetic linked primary exercised");
                        }
                    }
                    finally
                    {
                        if (linked) File.Delete(primary);
                        File.Move(twin, primary);
                    }
                    LoadAndObserve(B, slotB, out _);
                    Assert(Read(Configuration(B), expected, slotB) != null, "a clean primary still observes after refusals");
                }
                Assert(Read(Configuration(B), expected, slotB) == null, "the disposed lease cannot attest the prior cache");
                liveLease.SetValue(null, null);
                string ordinaryLock = Path.Combine(Locks(B), "slot-" + slotB + ".lock");
                string lockTwin = Path.Combine(B, "synthetic-lock-twin");
                File.Move(ordinaryLock, lockTwin);
                bool linkedLock = false;
                try
                {
                    linkedLock = TryCreateQaGuestScratchHardLink(ordinaryLock, lockTwin, IntPtr.Zero);
                    if (linkedLock)
                    {
                        using (BorrowRealSlot(B))
                        {
                            Assert(Actor(LoadAndObserve(B, slotB, out var aliasLease)) == actor && aliasLease == null &&
                                Read(Configuration(B), expected, slotB) == null,
                                "an ordinary held lease on a linked terminal lock cannot attest the B cache");
                            Console.WriteLine("B synthetic linked slot lock exercised");
                        }
                    }
                }
                finally
                {
                    liveLease.SetValue(null, null);
                    if (linkedLock) File.Delete(ordinaryLock);
                    File.Move(lockTwin, ordinaryLock);
                }
                using (BorrowRealSlot(B))
                {
                    Assert(Read(Configuration(B), expected, slotB) == null, "a different lease at the same path and slot cannot reuse the observation");
                    LoadAndObserve(B, slotB, out _);
                    Assert(Read(Configuration(B), expected, slotB) != null, "the exact synthetic successor can observe its own fresh ordinary load");
                    Assert(Select(A, "A") && Read(Configuration(B), expected, slotB) == null, "A does not inherit B's paired launch scope");
                    Environment.SetEnvironmentVariable(pairEnv, digest);
                    Assert(Select(B, "B") && Read(Configuration(B), expected, slotB) == null,
                        "the same run, digest, path and slot still cannot rebind the prior launch scope after reconfiguration");
                    Environment.SetEnvironmentVariable(pairEnv, null);
                    Assert(Select(B, "B"), "missing opt-in pin does not disable ordinary B layout isolation");
                    LoadAndObserve(B, slotB, out _);
                    Assert(Read(Configuration(B), expected, slotB) == null, "missing expected pair pin cannot prepare guest public evidence");
                }
            }
            finally
            {
                liveLease.SetValue(null, priorLease);
                Environment.SetEnvironmentVariable(runEnv, oldRun);
                Environment.SetEnvironmentVariable(pairEnv, oldDigest);
                if (Directory.Exists(root) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(root)),
                    safeTempNamespace, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root) == run)
                    Directory.Delete(root, true);
            }
        });
    }
}
