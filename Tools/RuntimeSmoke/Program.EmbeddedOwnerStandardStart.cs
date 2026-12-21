using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyStandardEmbeddedOwnerStart()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var module = plugin.MainModule;
            TypeDefinition Runtime(string name) => module.GetType("SailwindCoop.Runtime." + name);
            MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
            var coop = Runtime("CoopBehaviour");
            var host = Runtime("EmbeddedHostController");
            var profile = Runtime("EmbeddedOwnerProfile");
            var command = Find(coop, "TryStartStandardEmbeddedOwnerSession");
            var selector = Find(coop, "TrySelectStandardEmbeddedOwnedWorld");
            var selectForProfile = Find(coop, "TrySelectStandardOwnedWorldForProfile");
            var newCommand = Find(coop, "TryStartNewStandardEmbeddedOwnerSession");
            var explicitProfile = Find(Runtime("DedicatedClientSession"), "TryPrepareExplicitNewOwnerProfile");
            var adapter = host.NestedTypes.Single(t => t.Name == "StandardOwnerPreparation");
            var link = host.NestedTypes.Single(t => t.Name == "StandardOwnerLink");
            Assert(!command.IsPublic && !selector.IsPublic && !newCommand.IsPublic && !explicitProfile.IsPublic &&
                !module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).Any(m =>
                    Calls(m, newCommand.Name) || Calls(m, selector.Name) ||
                    (m != newCommand && (Calls(m, command.Name) || Calls(m, explicitProfile.Name))) ||
                    (m != explicitProfile && Calls(m, "TryInitializeForExplicitNew"))) &&
                Calls(selector, "TryRead") && Calls(selector, selectForProfile.Name) &&
                Calls(selectForProfile, "SelectNew") && Calls(selectForProfile, "SelectCurrent") &&
                Calls(newCommand, explicitProfile.Name) && Calls(newCommand, selectForProfile.Name) &&
                Calls(newCommand, command.Name) && Calls(explicitProfile, "TryInitializeForExplicitNew") &&
                Calls(command, "TryPrepareStandardEmbeddedOwner") && Calls(command, "TryStartPreparedOwner") &&
                Calls(Find(coop, "TryStartPreparedOwner"), "TryOwnStagedOwnerLink") &&
                Calls(Find(coop, "TryStartPreparedOwner"), "CancelUnstartedOwnerPreparation") &&
                Calls(Find(coop, "TryConnectEmbeddedOwner"), "StartDedicatedClientSessionCore"),
                "the actual ordinary command uses a selected checkpoint and stock Connect, but public Host cannot invoke it");
            Assert(Calls(Find(adapter, "PrepareAccess"), "CanUseSelectedOwnerAccess") &&
                Calls(Find(adapter, "Preflight"), "TryPrepareOwnerCatalog") &&
                Calls(Find(adapter, "TryBind"), "TryBindOwnerLoopback") &&
                Calls(Find(link, "PollCore"), "TryPollOwner") &&
                Calls(Find(host, "TryPublishOwner"), "VerifySelection") &&
                Calls(Find(host, "TryPublishOwner"), "MatchesOwnerRoute") &&
                Calls(Find(host, "TryPublishOwner"), "TryCancelOwnerPreparation") &&
                !adapter.Methods.Where(m => m.HasBody).Any(m => Calls(m, "GrantAdmin") || Calls(m, "StartNewOrFromCurrentSaveCore")),
                "the access/catalog decisions, loopback and exact publication are in the real start path");
            var status = Find(host, "ReadLocalOwnerStatus");
            Assert(Calls(status, "MatchesOwnerRoute") && Calls(status, "IsCurrentOwnerPreparation") &&
                !Calls(status, "CanAdvanceOwnerAttempt") && !Calls(status, "TryCancelOwnerPreparation") &&
                status.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "_publishedOwnerScope"),
                "owner status needs the actual published route and cannot advance or retire an attempt");
            Assert(Calls(Find(profile, "TryRead"), "ReadActiveOwnerLease") &&
                Calls(Find(profile, "TryRead"), "IsActiveOwnerLease") &&
                !Calls(Find(profile, "TryRead"), "get_CurrentSlot") &&
                Calls(Find(Runtime("DedicatedClientSession"), "TryLoadEmbeddedOwnerProfile"), "ReadExistingKeyFile") &&
                !Calls(Find(Runtime("DedicatedClientSession"), "TryLoadEmbeddedOwnerProfile"), "LoadOrCreateKeyFile"),
                "no lazy slot allocation or key replacement can bind the owner");
        }

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Type(string name) => assembly.GetType("SailwindCoop." + name, true);
            object Invoke(Type target, object receiver, string name, params object[] args) =>
                target.GetMethod(name, all).Invoke(receiver, args);
            var slots = Type("Runtime.LocalInstanceSlot");
            var profileType = Type("Runtime.EmbeddedOwnerProfile");
            var keyReader = Type("WorldServer.IdentityCrypto");
            var ownedType = Type("WorldServer.EmbeddedOwnedWorld");
            var choiceType = Type("WorldServer.PlayableWorldSelection");
            var live = slots.GetField("_processLease", all);
            var prior = live.GetValue(null);

            string root = Path.Combine(Path.GetTempPath(), "sw-m3-real-owner-slot-" + Guid.NewGuid().ToString("N"));
            string config = Path.Combine(root, "bepin-config");
            string profiles = Path.Combine(config, "SailwindCoop");
            string worlds = Path.Combine(profiles, "embedded-worlds");
            string a = Path.Combine(root, "first-locks"), b = Path.Combine(root, "replacement-locks");
            Directory.CreateDirectory(profiles);
            string key = Path.Combine(profiles, "coop_identity.2.key"), otherKey = Path.Combine(profiles, "replacement.key");
            IDisposable initial = null, replacement = null;
            bool Read(out object prepared)
            {
                object[] args = { config, null };
                bool ok = (bool)Invoke(profileType, null, "TryRead", args);
                prepared = args[1];
                return ok;
            }
            IDisposable Acquire(string directory)
            {
                object[] args = { directory, 2, null, "" };
                Assert((bool)Invoke(slots, null, "TryAcquireSpecificInDirectory", args), "actual disposable slot lock");
                return (IDisposable)args[2];
            }
            void Seed(string path)
            {
                object identity = Invoke(keyReader, null, "LoadOrCreateKeyFile", path);
                var privateKey = (byte[])identity.GetType().GetField("PrivateKey", all).GetValue(identity);
                Array.Clear(privateKey, 0, privateKey.Length);
            }

            try
            {
                live.SetValue(null, null);
                Assert(!Read(out _) && !File.Exists(key), "an unheld slot is never selected or silently initialized");
                initial = Acquire(a);
                replacement = Acquire(b);
                live.SetValue(null, initial);
                Assert(!Read(out _) && !File.Exists(key), "read-only preparation does not create a missing key");
                Seed(key);
                Seed(otherKey);
                byte[] original = File.ReadAllBytes(key);
                Assert(Read(out var pinned), "read the actual held client's exact regular key");
                object owned = Invoke(ownedType, null, "SelectNew", worlds, key);
                object selection = Invoke(choiceType, null, "ForOwnedWorld", owned);
                bool Verify() => (bool)Invoke(profileType, pinned, "VerifySelection", selection, config);
                Assert(Verify() && (bool)Invoke(profileType, pinned, "VerifyStandardLocation", selection) &&
                    !Directory.Exists(worlds), "the actual typed storage selection matches without opening a world");
                live.SetValue(null, replacement);
                Assert(!Verify(), "a replacement lease for the same slot number cannot consume the old owner's selection");
                live.SetValue(null, initial);
                File.Copy(otherKey, key, overwrite: true);
                Assert(!Verify() && !Directory.Exists(worlds), "changed local key is refused before a world is opened");
                File.WriteAllBytes(key, original);
                Array.Clear(original, 0, original.Length);
                Assert(Verify(), "restoring the exact original selection allows the same retained slot");
            }
            finally
            {
                live.SetValue(null, prior);
                replacement?.Dispose();
                initial?.Dispose();
                foreach (string file in new[] { key, key + ".bak", otherKey, otherKey + ".bak",
                    Path.Combine(a, "slot-2.lock"), Path.Combine(b, "slot-2.lock") })
                    if (File.Exists(file)) File.Delete(file);
                foreach (string dir in new[] { a, b, profiles, config, root })
                    if (Directory.Exists(dir)) Directory.Delete(dir);
            }
        });
    }
}
