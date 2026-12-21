using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyEmbeddedUnityOwnerPreparation(string temp)
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var client = plugin.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
            var controller = plugin.MainModule.GetType("SailwindCoop.Runtime.EmbeddedHostController");
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(
                i => i.Operand is MethodReference call && call.Name == name);
            MethodDefinition Controller(string name) => controller.Methods.Single(m => m.Name == name);
            bool ReadsAttempt(MethodDefinition m) => m.Body.Instructions.Any(
                i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference field && field.Name == "_unityQaWholeAttempt");
            Assert(Calls(client.Methods.Single(m => m.Name == "TryPinPrivateUnityOwner"), "TryReadExisting") &&
                ReadsAttempt(Controller("TryOpenPrivateUnityQaOwner")) &&
                Calls(Controller("TryOpenPrivateUnityQaOwner"), "TryOpenPrivateUnityQaOwnerCore") &&
                Calls(Controller("TryOpenPrivateUnityQaOwnerCore"), "TryCancelPrivateUnityQaOwner") &&
                Calls(Controller("TryOpenPrivateUnityQaOwnerCore"), "CanOpenUnityQaCandidate"),
                "the independent wrapper routes to the exact existing-key, phase and cancellation core");
            Assert(ReadsAttempt(Controller("TryPreflightPrivateUnityQaManifest")) &&
                Calls(Controller("TryPreflightPrivateUnityQaManifest"), "TryPreflightPrivateUnityQaManifestCore") &&
                ReadsAttempt(Controller("TryBindPrivateUnityQaQuarantine")) &&
                ReadsAttempt(Controller("TryOpenCanonicalCandidate")) &&
                Calls(Controller("TryOpenCanonicalCandidate"), "TryOpenCanonicalCandidateCore"),
                "the independent preflight, quarantine and generic canonical opener respect held ordinary leases");
            var candidates = plugin.MainModule.GetType("SailwindCoop.WorldServer.EmbeddedStartCandidates");
            var phase = candidates.Methods.Single(m => m.Name == "CanVerifyUnityQaManifest");
            Assert(Calls(phase, "OwnsUnityQaCandidate") && Calls(phase, "get_IsIdleUnboundCandidate"),
                "manifest phase uses the exact candidate and the real transport's idle boundary");
            foreach (string entry in new[] { "TryPreflightPrivateUnityQaManifestCore", "TryBindPrivateUnityQaQuarantine" })
            {
                var method = controller.Methods.Single(m => m.Name == entry);
                var guard = method.Body.Instructions.Single(
                    i => i.Operand is MethodReference call && call.Name == "CanVerifyUnityQaManifest");
                var cleanup = method.Body.ExceptionHandlers.Single(h => h.HandlerType == ExceptionHandlerType.Finally);
                Assert(guard.Offset < cleanup.TryStart.Offset &&
                    method.Body.Instructions.Any(i => i.Offset >= cleanup.HandlerStart.Offset &&
                        i.Offset < cleanup.HandlerEnd.Offset && i.Operand is MethodReference call &&
                        call.Name == "TryCancelPrivateUnityQaOwner"),
                    entry + " checks phase before entering fail-closed cleanup");
            }
        }

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var layouts = assembly.GetType("SailwindCoop.Runtime.IsolatedUnityQa", true);
            var cfgField = layouts.GetField("_verifiedOwnerConfig", hidden);
            var runField = layouts.GetField("_verifiedOwnerRunRoot", hidden);
            var priorCfg = cfgField.GetValue(null);
            var priorRun = runField.GetValue(null);
            string bepin = Path.Combine(temp, "clientA", "BepInEx");
            string cfg = Path.Combine(bepin, "config");
            string plugins = Path.Combine(bepin, "plugins");
            string witness = Path.Combine(plugins, "EmbeddedOwnerManifestQa", "SailwindCoop.EmbeddedOwnerManifestQa.dll");
            var validatePath = layouts.GetMethod("TryGetVerifiedOwnerWitness", hidden);
            bool ValidPath(string root, out object result)
            {
                object[] call = { cfg, root, null };
                bool ok = (bool)validatePath.Invoke(null, call);
                result = call[2];
                return ok;
            }
            try
            {
                Directory.CreateDirectory(cfg);
                Directory.CreateDirectory(Path.GetDirectoryName(witness));
                cfgField.SetValue(null, cfg);
                runField.SetValue(null, temp);
                Assert(!ValidPath(plugins, out _), "missing witness is a refusal");
                File.WriteAllBytes(witness, new byte[] { 1 });
                Assert(ValidPath(plugins, out object actual) && (string)actual == witness,
                    "exact A owner witness file is allowed without treating it as a directory");
                Assert(!ValidPath(Path.Combine(temp, "clientB", "BepInEx", "plugins"), out _),
                    "B root cannot be used for owner catalog");
            }
            finally
            {
                cfgField.SetValue(null, priorCfg);
                runField.SetValue(null, priorRun);
            }

            var pinType = assembly.GetType("SailwindCoop.Runtime.EmbeddedUnityQaOwnerPin", true);
            var controllerType = assembly.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
            var crypto = assembly.GetType("SailwindCoop.WorldServer.IdentityCrypto", true);
            var selection = assembly.GetType("SailwindCoop.WorldServer.PlayableWorldSelection", true);
            object newSelection = selection.GetField("New", hidden).GetValue(null);
            var read = pinType.GetMethod("TryReadExisting", hidden);
            string key = Path.Combine(temp, "selected-qa-slot.key");
            string backup = key + ".bak";
            string run = Guid.NewGuid().ToString("N");
            bool Read(out object result)
            {
                object[] call = { run, 2, key, null };
                bool ok = (bool)read.Invoke(null, call);
                result = call[3];
                return ok;
            }

            Assert(!Read(out object pin) && pin == null && !File.Exists(key) && !File.Exists(backup),
                "missing primary/backup refuse without creating a key");
            byte[] brokenPrimary = { 1, 2, 3 };
            byte[] brokenBackup = { 7, 8, 9 };
            File.WriteAllBytes(key, brokenPrimary);
            File.WriteAllBytes(backup, brokenBackup);
            Assert(!Read(out pin) && pin == null && File.ReadAllBytes(key).SequenceEqual(brokenPrimary) &&
                File.ReadAllBytes(backup).SequenceEqual(brokenBackup),
                "combined corrupt primary/backup faults are a refusal, with both originals retained");

            string healthy = Path.Combine(temp, "fixture-healthy-slot.key");
            crypto.GetMethod("LoadOrCreateKeyFile", hidden).Invoke(null, new object[] { healthy });
            File.Copy(healthy, backup, overwrite: true);
            Assert(Read(out object healthyPin) && File.ReadAllBytes(key).SequenceEqual(brokenPrimary),
                "already existing valid backup is accepted without replacing primary");
            File.Delete(backup);
            Assert(!Read(out pin) && pin == null, "corruption after initial validated pin is refused on re-read");

            var controller = Activator.CreateInstance(controllerType);
            try
            {
                var candidates = controllerType.GetField("_startCandidates", hidden).GetValue(controller);
                var prepare = candidates.GetType().GetMethod("TryPrepare", hidden);
                object Candidate(string world)
                {
                    object[] args = { world, newSelection, null };
                    Assert((bool)prepare.Invoke(candidates, args), "prepare no-write managed candidate fixture");
                    return args[2];
                }
                var prepType = controllerType.GetNestedType("UnityOwnerPreparation", BindingFlags.NonPublic);
                var prepField = controllerType.GetField("_unityQaOwner", hidden);
                var open = controllerType.GetMethod("TryOpenPrivateUnityQaOwner", hidden);
                var has = candidates.GetType().GetProperty("HasCandidate", hidden);
                string retiredWorld = Path.Combine(temp, "retired");
                var owned = prepType.GetConstructors(hidden).Single().Invoke(new[] { Candidate(retiredWorld), null, healthyPin });
                prepField.SetValue(controller, owned);
                Assert(!(bool)open.Invoke(controller, new[] { owned }) && !(bool)has.GetValue(candidates) && !Directory.Exists(retiredWorld),
                    "pre-open failed proof retires its own exact candidate without opening a world");

                string replacement = Path.Combine(temp, "replacement");
                var next = prepType.GetConstructors(hidden).Single().Invoke(new[] { Candidate(replacement), null, healthyPin });
                prepField.SetValue(controller, next);
                Assert(!(bool)open.Invoke(controller, new[] { owned }) && (bool)has.GetValue(candidates) &&
                    ReferenceEquals(prepField.GetValue(controller), next) && !Directory.Exists(replacement),
                    "an old callback cannot retire or write a replacement candidate");
                var preflight = controllerType.GetMethod("TryPreflightPrivateUnityQaManifest", hidden);
                var bind = controllerType.GetMethod("TryBindPrivateUnityQaQuarantine", hidden);
                object[] bindArgs = { next, "unused", "not-a-token", -1 };
                Assert(!(bool)preflight.Invoke(controller, new object[] { next, "unused" }) &&
                    !(bool)bind.Invoke(controller, bindArgs) && bindArgs[2] == null && (int)bindArgs[3] == 0 &&
                    (bool)has.GetValue(candidates) && ReferenceEquals(prepField.GetValue(controller), next) &&
                    !Directory.Exists(replacement),
                    "pre-open manifest/bind calls fail without exposing outputs, opening a world or retiring its ticket");

                var attemptType = assembly.GetType("SailwindCoop.Runtime.EmbeddedUnityWholeAttempt", true);
                var attemptField = controllerType.GetField("_unityQaWholeAttempt", hidden);
                var ordinaryOpen = controllerType.GetMethod("TryOpenPrivateUnityQaOrdinary", hidden);
                var canonicalOpen = controllerType.GetMethod("TryOpenCanonicalCandidate", hidden);
                object nextTicket = prepType.GetField("Candidate", hidden).GetValue(next);
                long tick = 0;
                int retire = 0;
                object Lease(object holder) => Activator.CreateInstance(attemptType, hidden, null,
                    new object[] { holder, (Action)(() => retire++), (Func<long>)(() => tick), 10L }, null);
                object exactAttempt = Lease(next);
                object wrongAttempt = Lease(owned);
                attemptField.SetValue(controller, exactAttempt);
                object[] stagedBindArgs = { next, "unused", "not-a-token", -1 };
                Assert(!(bool)open.Invoke(controller, new[] { next }) &&
                    !(bool)canonicalOpen.Invoke(controller, new[] { nextTicket }) &&
                    !(bool)preflight.Invoke(controller, new object[] { next, "unused" }) &&
                    !(bool)bind.Invoke(controller, stagedBindArgs) && stagedBindArgs[2] == null &&
                    (int)stagedBindArgs[3] == 0 &&
                    !(bool)ordinaryOpen.Invoke(controller, new object[] { next, null }) &&
                    !(bool)ordinaryOpen.Invoke(controller, new[] { next, wrongAttempt }) &&
                    (bool)has.GetValue(candidates) && ReferenceEquals(prepField.GetValue(controller), next) &&
                    retire == 0 && !Directory.Exists(replacement),
                    "independent open/preflight/bind reject a held attempt; ordinary open rejects absent and stale leases");
                tick = 10;
                Assert(!(bool)ordinaryOpen.Invoke(controller, new[] { next, exactAttempt }) && retire == 1 &&
                    !Directory.Exists(replacement), "expired exact lease retires once before world open");
                // Synthetic retirement callback only counts; exercise the controller
                // exact cancellation below while the same no-write candidate remains.
                attemptField.SetValue(controller, null);

                // Exercise the post-consumption lifetime boundary without opening
                // a world or creating a transport in this managed fixture.
                candidates.GetType().GetField("_prepared", hidden).SetValue(candidates, null);
                Assert(!(bool)open.Invoke(controller, new[] { next }) && (bool)has.GetValue(candidates) &&
                    ReferenceEquals(prepField.GetValue(controller), next) && !Directory.Exists(replacement),
                    "duplicate Open after preparation was consumed cannot tear down the current candidate");
                var cancel = controllerType.GetMethod("TryCancelCanonicalCandidate", hidden);
                Assert(!(bool)cancel.Invoke(controller, new[] { prepType.GetField("Candidate", hidden).GetValue(owned) }) &&
                    ReferenceEquals(prepField.GetValue(controller), next),
                    "stale canonical cancel leaves replacement preparation attached");
                Assert((bool)cancel.Invoke(controller, new[] { prepType.GetField("Candidate", hidden).GetValue(next) }) &&
                    prepField.GetValue(controller) == null && !Directory.Exists(replacement),
                    "exact canonical cancel retires owner preparation without creating a world");

                string stoppedWorld = Path.Combine(temp, "stopped-private-owner");
                var stopped = prepType.GetConstructors(hidden).Single().Invoke(new[] { Candidate(stoppedWorld), null, healthyPin });
                prepField.SetValue(controller, stopped);
                var stop = controllerType.GetMethod("Stop", hidden);
                stop.Invoke(controller, null);
                stop.Invoke(controller, null);
                Assert(prepField.GetValue(controller) == null && !(bool)has.GetValue(candidates) &&
                    !(bool)open.Invoke(controller, new[] { stopped }) && !Directory.Exists(stoppedWorld),
                    "repeated Stop clears the exact QA owner and never opens its world");

                string disposedWorld = Path.Combine(temp, "disposed-private-owner");
                var disposed = prepType.GetConstructors(hidden).Single().Invoke(new[] { Candidate(disposedWorld), null, healthyPin });
                prepField.SetValue(controller, disposed);
                ((IDisposable)controller).Dispose();
                Assert(prepField.GetValue(controller) == null && !(bool)has.GetValue(candidates) &&
                    !(bool)open.Invoke(controller, new[] { disposed }) && !Directory.Exists(disposedWorld),
                    "Dispose retires the owner preparation before child shutdown");
            }
            finally { ((IDisposable)controller).Dispose(); }
        });
    }
}
