using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyEmbeddedQaGuestPublicProfileBoundary()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        TypeDefinition Runtime(string name) => module.GetType("SailwindCoop.Runtime." + name);
        var client = Runtime("DedicatedClientSession");
        var crypto = module.GetType("SailwindCoop.WorldServer.IdentityCrypto");
        var coop = Runtime("CoopBehaviour");
        var snapshot = Runtime("EmbeddedQaGuestPublicProfileSnapshot");
        const string ui = "DrawPrivateGuestPublicProfile";
        const string trigger = "TryInspectPrivateQaGuestPublicProfile";
        const string reader = "TryReadExistingPrimaryPublicProfile";
        const string primary = "TryReadExistingPrimaryIdentity";
        MethodDefinition Get(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
        string[] Calls(TypeDefinition type, string method) => Get(type, method).Body.Instructions
            .Select(i => (i.Operand as MethodReference)?.Name).Where(n => n != null).ToArray();

        if (snapshot == null)
        {
            Assert(!coop.Methods.Any(m => m.Name == ui) && !Calls(coop, "OnGUI").Contains(ui) &&
                !client.Methods.Any(m => m.Name.StartsWith(trigger, StringComparison.Ordinal)) &&
                !crypto.Methods.Any(m => m.Name == reader || m.Name == primary), "ordinary artifacts have no cold inspection path");
            return;
        }

        Assert(!snapshot.IsPublic && snapshot.Fields.Select(f => f.Name).OrderBy(n => n)
            .SequenceEqual(new[] { "PlayerId", "PublicKey", "Slot" }) &&
            snapshot.Fields.All(f => f.IsInitOnly && !f.IsPublic), "only immutable public fields are projected");
        var draw = Calls(coop, ui);
        var guard = Calls(coop, "get_ShowsPrivateGuestPublicProfile");
        Assert(Calls(coop, "OnGUI").Contains(ui) && guard.Contains("get_HasVerifiedGuestRun") &&
            guard.Contains("IsPrivateOwnerAtIdleTitle") && Array.IndexOf(draw, "Button") > 0 &&
            Array.IndexOf(draw, trigger) > Array.IndexOf(draw, "EndArea") &&
            !Calls(Runtime("IsolatedUnityQa"), "get_HasVerifiedGuestRun").Any() &&
            !Calls(client, "get_CanInspectColdPrivateQaGuestProfile").Contains(reader),
            "viewing the B action cannot open a key; only its explicit idle-title button reaches the inspection");

        var read = Calls(crypto, primary);
        Assert(Calls(crypto, reader).Contains(primary) && Calls(crypto, reader).Contains("ClearPrivateQaIdentity"),
            "inspection uses the same primary decoder and frees the transient identity");
        int decode = Array.IndexOf(read, "ReadKeyFileStream");
        Assert(read.Count(c => c == "OpenRead") == 1 && decode > Array.IndexOf(read, "OpenRead") &&
            Array.IndexOf(read, "Invoke") < decode && Array.LastIndexOf(read, "Invoke") > decode &&
            !read.Intersect(new[] { "LoadOrCreateKeyFile", "ReadExistingKeyFile", "Read", "Write", "GenerateIdentity", "Sign" }).Any(),
            "use the one existing primary handle, the existing decoder and no backup, mint, write or signing path");
        var handoff = Runtime("EmbeddedQaGuestObservationSource");
        Assert(Calls(handoff, "TryCreate").Contains("TryReadPrivateQaGuestSlotProof") &&
            !Calls(handoff, "TryCreate").Contains(trigger) &&
            !Calls(client, "TryReadPrivateQaGuestSlotProofCore").Contains(reader) &&
            !Calls(client, "EnsureIdentityLoaded").Contains(trigger), "ordinary caching and handoff do not use snapshots");
    }

    private static void VerifyEmbeddedQaGuestPreparedBoundary()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        TypeDefinition Runtime(string name) => module.GetType("SailwindCoop.Runtime." + name);
        var client = Runtime("DedicatedClientSession");
        var coop = Runtime("CoopBehaviour");
        var crypto = module.GetType("SailwindCoop.WorldServer.IdentityCrypto");
        const string entry = "TryPreparePrivateQaGuestIdentity";
        const string retire = "RetirePreparedPrivateQaGuestIdentity";
        const string reader = "TryReadExistingPrimaryIdentity";
        const string lazy = "ReadPreparedPrivateQaGuestCacheIfExpected";
        const string owner = "TryLoadPrivateOwnerIdentity";
        string[] Calls(TypeDefinition t, string name, int? parameters = null) =>
            t.Methods.Single(m => m.Name == name && (!parameters.HasValue || m.Parameters.Count == parameters))
                .Body.Instructions.Select(i => (i.Operand as MethodReference)?.Name).Where(n => n != null).ToArray();
        if (!client.Methods.Any(m => m.Name == entry))
        {
            Assert(!coop.Methods.Any(m => m.Name == "DrawPrivateGuestPublicProfile") &&
                !crypto.Methods.Any(m => m.Name == reader) && !client.Methods.Any(m => m.Name == lazy || m.Name == retire),
                "ordinary editions contain no prepared B storage, projections or readers");
            return;
        }
        var ui = Calls(coop, "DrawPrivateGuestPublicProfile");
        Assert(ui.Contains("get_ShowsPrivateGuestPublicProfile") && Array.IndexOf(ui, "Button") > 0 &&
            Array.IndexOf(ui, entry) > Array.IndexOf(ui, "EndArea") &&
            Calls(client, entry + "Core").Contains("WithActivePrivateQaLease") &&
            client.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody).Any(m =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference called && called.Name == reader)) &&
            !Calls(client, entry).Intersect(new[] { "Connect", "Sign", "Send", "LoadOrCreateKeyFile" }).Any(),
            "only the explicit verified idle UI uses the shared read-only primary decoder");

        Assert(Calls(client, "TryReadPrivateQaGuestSlotProofCore").Contains(lazy) &&
            Calls(client, "StopCore").Contains(retire) && Calls(client, "Dispose").Contains(retire) &&
            Calls(client, "InvalidateIdentity").Contains(retire) && Calls(client, owner).Contains(retire) &&
            Calls(client, "TryGetCurrentSlotPlayerId").Contains("get_HasPreparedPrivateQaGuestIdentity") &&
            Calls(client, "EnsureIdentityLoaded").First() == retire &&
            Calls(client, "EnsureIdentityLoaded").Contains("LoadPrivateQaIdentityWithOrigin"),
            "stock identity uses its normal path and all ordinary retire paths clear the prospective local cache");
    }

    private static void VerifyEmbeddedQaGuestPublicProfileFixture() => VerifyEmbeddedQaGuestPrimaryFixture(preparation: false);
    private static void VerifyEmbeddedQaGuestPreparedFixture() => VerifyEmbeddedQaGuestPrimaryFixture(preparation: true);

    private static void VerifyEmbeddedQaGuestPrimaryFixture(bool preparation)
    {
        WithRuntimeAssembly(assembly =>
        {
            Type Runtime(string s, bool required = true) => assembly.GetType("SailwindCoop.Runtime." + s, required);
            var view = Runtime("EmbeddedQaGuestPublicProfileSnapshot", false);
            if (view == null) return;
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            object Invoke(Type type, object target, string name, params object[] args) =>
                type.GetMethod(name, all).Invoke(target, args);

            var iso = Runtime("IsolatedUnityQa");
            var slots = Runtime("LocalInstanceSlot");
            var clientType = Runtime("DedicatedClientSession");
            var joins = Runtime("DedicatedJoinAttempt");
            var stageType = Runtime("EmbeddedUnityQaStagePin");
            var crypto = assembly.GetType("SailwindCoop.WorldServer.IdentityCrypto", true);
            var currentLease = slots.GetField("_processLease", all);
            var joinAttemptField = clientType.GetField("_joinAttempt", all);
            var ordinaryCache = clientType.GetField("_identity", all);
            var proofCache = clientType.GetField("_privateQaGuestCache", all);
            var previousLease = currentLease.GetValue(null);
            var location = new Dictionary<FieldInfo, object>();
            foreach (string fieldName in new[] { "_lockRoot", "_verifiedOwnerRunRoot", "_verifiedOwnerConfig",
                "_verifiedGuestProfile", "_verifiedOwnerPair", "<VerifiedRunId>k__BackingField" })
            {
                var field = iso.GetField(fieldName, all);
                location.Add(field, field.GetValue(null));
            }

            const string company = "Raw Lion Workshop";
            const string runVar = "SAILWIND_COOP_UNITY_QA_RUN", pairVar = "SAILWIND_COOP_UNITY_QA_PAIR_MANIFEST_SHA256";
            string oldRun = Environment.GetEnvironmentVariable(runVar), oldPair = Environment.GetEnvironmentVariable(pairVar);
            string run = Guid.NewGuid().ToString("N"), digest = new string('C', 64);
            string tempNamespace = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "SailwindCoop.UnityQA"));
            string root = Path.Combine(tempNamespace, run);
            string a = Path.Combine(root, "clientA"), b = Path.Combine(root, "clientB");
            string Config(string copy) => Path.Combine(copy, "BepInEx", "config");
            string Locks(string copy) => Path.Combine(copy, "qa-instances");
            string Key(string copy, int selectedSlot) => Path.Combine(Config(copy), "SailwindCoop",
                (string)Invoke(slots, null, "FormatSlotFileName", "coop_identity.key", selectedSlot));
            bool Select(string copy, string tag)
            {
                string product = "SailwindCoopUnityQA_" + run + "_" + tag;
                string saves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", company, product);
                return (bool)Invoke(iso, null, "TryConfigure", copy, Path.Combine(copy, "Sailwind_Data"),
                    Config(copy), saves, company, product);
            }
            const int slot = 4;
            IDisposable Borrow(string copy, int requested)
            {
                var args = new object[] { Locks(copy), requested, null, null };
                Assert((bool)Invoke(slots, null, "TryAcquireSpecificInDirectory", args), "hold the synthetic private slot");
                currentLease.SetValue(null, args[2]);
                return (IDisposable)args[2];
            }

            var client = FormatterServices.GetUninitializedObject(clientType);
            var join = Activator.CreateInstance(joins, all, binder: null, args: new object[] { (Func<double>)(() => 0d) }, culture: null);
            joinAttemptField.SetValue(client, join);
            object Inspect(string copy)
            {
                object[] args = { Config(copy), null };
                bool ok = (bool)Invoke(clientType, client, "TryInspectPrivateQaGuestPublicProfileCore", args);
                Assert(ok == (args[1] != null), "the explicit action returns a snapshot only on verified success");
                return args[1];
            }

            object[] expected = { run, digest, null };
            Assert((bool)Invoke(stageType, null, "TryCreateExpected", expected), "canonical disposable run and pairing pin");
            void AssertNoDefaultProof()
            {
                object[] args = { Config(b), expected[2], slot, null };
                Assert(!(bool)Invoke(clientType, client, "TryReadPrivateQaGuestSlotProofCore", args) &&
                    args[3] == null && ordinaryCache.GetValue(client) == null && proofCache.GetValue(client) == null &&
                    (Guid)clientType.GetProperty("PlayerId", all).GetValue(client) == Guid.Empty,
                    "an explicit snapshot never becomes the signing cache or the ordinary handoff proof");
            }

            bool Prepare(string copy) => (bool)Invoke(clientType, client, "TryPreparePrivateQaGuestIdentityCore", Config(copy));
            object ReadProof(string copy, object pin, int requested)
            {
                object[] args = { Config(copy), pin, requested, null };
                bool ok = (bool)Invoke(clientType, client, "TryReadPrivateQaGuestSlotProofCore", args);
                Assert(ok == (args[3] != null), "the ordinary proof read never returns private material");
                return args[3];
            }
            byte[] KeyBytes(object identity) => (byte[])identity.GetType().GetField("PrivateKey", all).GetValue(identity);
            void AssertRetired(object owned)
            {
                AssertNoDefaultProof();
                Assert(KeyBytes(owned).All(value => value == 0),
                    "the retired synthetic identity no longer retains temporary signing material");
            }
            object PinOf(string pair)
            {
                object[] args = { run, pair, null };
                Assert((bool)Invoke(stageType, null, "TryCreateExpected", args), "known synthetic pair pin");
                return args[2];
            }

            string primary = Key(b, slot), backup = primary + ".bak", otherSlot = Key(b, slot + 1);
            try
            {
                currentLease.SetValue(null, null);
                Directory.CreateDirectory(a);
                Directory.CreateDirectory(b);
                Environment.SetEnvironmentVariable(runVar, run);
                Environment.SetEnvironmentVariable(pairVar, digest);
                Assert(Select(b, "B") && Inspect(b) == null && !Directory.Exists(Locks(b)),
                    "an explicit action does not allocate a missing lease or profile");
                if (preparation)
                {
                    Assert(!Prepare(a) && !Prepare(b) && !Directory.Exists(Locks(b)),
                        "a missing or foreign scope cannot allocate a private lease or create an identity");
                    object owned;
                    using (Borrow(b, slot))
                    {
                        Assert(!Prepare(b) && !Directory.Exists(Path.GetDirectoryName(primary)),
                            "missing primary never writes the identity directory");
                        var seed = Invoke(crypto, null, "LoadOrCreateKeyFile", primary);
                        var expectedActor = (Guid)seed.GetType().GetField("PlayerId", all).GetValue(seed);
                        Array.Clear(KeyBytes(seed), 0, KeyBytes(seed).Length);
                        string good = primary + ".synthetic-valid";
                        File.Move(primary, good);
                        File.Copy(good, backup);
                        Assert(!Prepare(b) && !File.Exists(primary), "a healthy backup does not substitute for the primary");
                        File.WriteAllText(primary, "synthetic truncated key entry");
                        Assert(!Prepare(b) && File.ReadAllText(primary) == "synthetic truncated key entry" &&
                            File.Exists(backup), "an invalid primary is not repaired");
                        File.Delete(primary);
                        File.Move(good, primary);
                        File.Delete(backup);

                        string twin = Path.Combine(b, "synthetic-preparation-primary");
                        File.Move(primary, twin);
                        bool linked = false;
                        try
                        {
                            linked = TryCreateQaGuestScratchHardLink(primary, twin, IntPtr.Zero);
                            if (linked) Assert(!Prepare(b), "a linked primary never warms the cache");
                        }
                        finally
                        {
                            if (linked) File.Delete(primary);
                            File.Move(twin, primary);
                        }

                        AssertNoDefaultProof();
                        DateTime written = File.GetLastWriteTimeUtc(primary);
                        long length = new FileInfo(primary).Length;
                        Assert(Prepare(b) && !Prepare(b) && proofCache.GetValue(client) == null,
                            "the explicit action warms one cache, not an immediately issued observation");
                        owned = ordinaryCache.GetValue(client);
                        Assert(owned != null && (Guid)clientType.GetProperty("PlayerId", all).GetValue(client) == expectedActor &&
                            File.GetLastWriteTimeUtc(primary) == written && new FileInfo(primary).Length == length && !File.Exists(backup),
                            "the exact synthetic primary is cached without writes, fallback or replacement");
                        Assert(ReadProof(b, PinOf(new string('F', 64)), slot) == null &&
                            ReadProof(b, expected[2], slot + 1) == null && proofCache.GetValue(client) == null,
                            "a different expected pair or slot cannot cause any public proof creation");
                        var proof = ReadProof(b, expected[2], slot);
                        Assert(proof != null && ReferenceEquals(proof, ReadProof(b, expected[2], slot)),
                            "the exact paired slot lazily creates one stable public proof");

                        Assert(Select(a, "A"), "new verified role invalidates the previously retained B scope");
                        AssertRetired(owned);
                        Assert(ReadProof(b, expected[2], slot) == null && !Prepare(b), "A cannot reuse a former B cache");
                        Assert(Select(b, "B") && Prepare(b), "an explicit action can prepare again on its exact new B scope");
                        owned = ordinaryCache.GetValue(client);
                        Invoke(clientType, client, "InvalidateIdentity");
                        AssertRetired(owned);
                        Assert(Prepare(b), "ordinary profile invalidation does not arm a fallback path");
                        owned = ordinaryCache.GetValue(client);
                    }

                    AssertRetired(owned); // synchronous exact lease notification, no observer read required.
                    using (Borrow(b, slot))
                    {
                        AssertNoDefaultProof();
                        Assert(Prepare(b), "the same slot number on a new lease requires fresh explicit preparation");
                        owned = ordinaryCache.GetValue(client);
                        Invoke(joins, join, "Begin"); // ordinary contract only: no game or network.
                        Assert(ReadProof(b, expected[2], slot) == null && !Prepare(b),
                            "a pre-Connect cache cannot remain an observation for a different attempt");
                        AssertRetired(owned);
                    }
                    return;
                }
                using (Borrow(b, slot))
                {
                    Assert(Inspect(b) == null && !Directory.Exists(Path.GetDirectoryName(primary)),
                        "a missing primary creates no profile path or key");

                    // Create fresh synthetic data through the ordinary fixture API.
                    var seed = Invoke(crypto, null, "LoadOrCreateKeyFile", primary);
                    var seedType = seed.GetType();
                    var bytes = (byte[])seedType.GetField("PrivateKey", all).GetValue(seed);
                    Array.Clear(bytes, 0, bytes.Length);
                    var actor = (Guid)seedType.GetField("PlayerId", all).GetValue(seed);
                    var publicKey = (string)Invoke(crypto, null, "ToHex", seedType.GetField("PublicKey", all).GetValue(seed));
                    long length = new FileInfo(primary).Length;
                    DateTime written = File.GetLastWriteTimeUtc(primary);
                    AssertNoDefaultProof();
                    var snapshot = Inspect(b);
                    Assert(snapshot != null && (int)view.GetField("Slot", all).GetValue(snapshot) == slot &&
                        (Guid)view.GetField("PlayerId", all).GetValue(snapshot) == actor &&
                        (string)view.GetField("PublicKey", all).GetValue(snapshot) == publicKey &&
                        File.GetLastWriteTimeUtc(primary) == written && new FileInfo(primary).Length == length && !File.Exists(backup),
                        "the first explicit inspection reads only the existing exact primary's public metadata");
                    AssertNoDefaultProof();

                    int checks = 0;
                    FileStream exactHandle = null;
                    bool RefuseAfterDecode(FileStream stream)
                    {
                        if (++checks == 1)
                        {
                            exactHandle = stream;
                            Assert(stream.Position == 0L, "the held primary is checked before any decoder reads");
                            return true;
                        }
                        Assert(ReferenceEquals(stream, exactHandle) && stream.Position == stream.Length,
                            "final validity is checked on the same primary handle after decoding");
                        return false;
                    }
                    object[] withdrawn = { primary, (Func<FileStream, bool>)RefuseAfterDecode, Guid.NewGuid(), "not a result" };
                    Assert(!(bool)Invoke(crypto, null, "TryReadExistingPrimaryPublicProfile", withdrawn) && checks == 2 &&
                        (Guid)withdrawn[2] == Guid.Empty && withdrawn[3] == null,
                        "the loss of the same-handle evidence after decoding does not publish public metadata");

                    File.Move(primary, backup);
                    Assert(Inspect(b) == null && !File.Exists(primary) && File.Exists(backup),
                        "a usable backup never substitutes for the missing primary");
                    File.WriteAllText(primary, "synthetic truncated profile");
                    Assert(Inspect(b) == null && File.ReadAllText(primary) == "synthetic truncated profile" &&
                        File.Exists(backup), "an unreadable primary remains unchanged; no backup recovery is attempted");
                    File.Copy(backup, primary, overwrite: true);
                    using (var append = new FileStream(primary, FileMode.Append, FileAccess.Write)) append.WriteByte(0);
                    Assert(Inspect(b) == null, "trailing data is not a verified primary");
                    File.Copy(backup, primary, overwrite: true);
                    File.Delete(backup);
                    using (new FileStream(primary, FileMode.Open, FileAccess.Read, FileShare.None))
                        Assert(Inspect(b) == null, "an unavailable primary is a nonfatal refusal");

                    string twin = Path.Combine(b, "synthetic-profile-alias-test");
                    File.Move(primary, twin);
                    bool linked = false;
                    try
                    {
                        linked = TryCreateQaGuestScratchHardLink(primary, twin, IntPtr.Zero);
                        if (linked)
                        {
                            Assert(Inspect(b) == null, "the present primary must be a regular single-link handle");
                            Console.WriteLine("cold B synthetic linked primary exercised");
                        }
                    }
                    finally
                    {
                        if (linked) File.Delete(primary);
                        File.Move(twin, primary);
                    }
                    Assert(Inspect(b) != null && Inspect(a) == null, "wrong base path fails without poisoning the verified B profile");
                    Environment.SetEnvironmentVariable(pairVar, null);
                    Assert(Select(b, "B") && Inspect(b) == null, "a B fixture without a reviewed pairing pin is not inspectable");
                    Environment.SetEnvironmentVariable(pairVar, digest);
                    Assert(Select(b, "B") && Inspect(b) != null, "the verified pairing can be explicitly inspected again");
                    AssertNoDefaultProof();
                }

                Assert(Inspect(b) == null, "a disposed lease does not establish a fresh primary observation");
                using (Borrow(a, slot))
                    Assert(Inspect(b) == null, "the same slot number on another QA copy cannot open B's primary");
                using (Borrow(b, slot + 1))
                    Assert(Inspect(b) == null && !File.Exists(otherSlot), "the action does not search for a different populated slot");
                using (Borrow(b, slot))
                {
                    Assert(Inspect(b) != null, "the actual selected slot remains available");
                    Invoke(joins, join, "Begin"); // Just the pure attempt state; no transport is constructed.
                    Assert(Inspect(b) == null, "do not inspect after the ordinary first attempt begins, even before a net peer exists");
                }
            }
            finally
            {
                currentLease.SetValue(null, previousLease);
                foreach (var old in location) old.Key.SetValue(null, old.Value);
                Environment.SetEnvironmentVariable(runVar, oldRun);
                Environment.SetEnvironmentVariable(pairVar, oldPair);
                if (Directory.Exists(root) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(root)),
                    tempNamespace, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root) == run)
                    Directory.Delete(root, true);
            }
        });
    }
}
