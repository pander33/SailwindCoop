using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void RunEmbeddedQaGuestPlanTests()
    {
        Test("Private second-client planning follows the real read-only A prerequisites", VerifyEmbeddedQaGuestPlanBoundary);
        Test("Private B carrier keeps the one-peer ordinary listener and actual post-auth boundary", VerifyEmbeddedQaGuestCarrierBoundary);
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        if (plugin.MainModule.GetType("SailwindCoop.Runtime.EmbeddedQaGuestPlanMailbox") != null)
        {
            Test("Private second-client planning is bounded and owned by the exact published A", VerifyEmbeddedQaGuestPlanLifetime);
            Test("Private A pairing input is frozen and a held slot must use the exact A lock path",
                VerifyEmbeddedQaGuestPlanOwnerPair);
            Test("Private B observations are short-lived, exact, one-shot and retire with A", VerifyEmbeddedQaGuestObservationHandoff);
            Test("Private B observation cannot survive lease replacement, reentry or a reversed clock", VerifyEmbeddedQaGuestObservationReentry);
            Test("Private B carrier follows one exact ordinary observation and retires it once", VerifyEmbeddedQaGuestCarrierLifetime);
            Test("Only the exact reserved pending B can retain A across the private one-to-two peer boundary", VerifyEmbeddedQaGuestCarrierRetention);
        }
    }

    private static void VerifyEmbeddedQaGuestPlanBoundary()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var module = plugin.MainModule;
            TypeDefinition Runtime(string name) => module.GetType("SailwindCoop.Runtime." + name);
            var coop = Runtime("CoopBehaviour");
            var host = Runtime("EmbeddedHostController");
            MethodDefinition Find(TypeDefinition t, string name) => t.Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(
                i => i.Operand is MethodReference call && call.Name == name);
            var planner = Runtime("EmbeddedQaGuestPlanMailbox");
            if (planner == null)
            {
                Assert(Runtime("EmbeddedQaGuestOwnerCut") == null && Runtime("EmbeddedQaGuestObservationHandoff") == null &&
                    Runtime("EmbeddedQaGuestObservationSource") == null &&
                    Runtime("EmbeddedQaSupervisorObservationSource") == null &&
                    Runtime("EmbeddedQaPublicObservation") == null &&
                    Runtime("EmbeddedQaInheritedObservationEndpoint") == null &&
                    Runtime("EmbeddedQaInheritedObservationChannel") == null &&
                    Runtime("EmbeddedQaObservationFrame") == null &&
                    !coop.Methods.Any(m => m.Name == "TrySelectPrivateQaGuestPlan" || m.Name == "TryStagePrivateQaGuestObservation"),
                    "only the private QA artifact contains the planning candidate");
                return;
            }

            var request = Find(coop, "TrySelectPrivateQaGuestPlan");
            var stage = Find(coop, "TryStagePrivateQaGuestObservation");
            var read = Find(coop, "ReadPrivateQaGuestPlanningOwnerOrEmpty");
            var bridge = Runtime("EmbeddedQaGuestObservationHandoff");
            var source = Runtime("EmbeddedQaGuestObservationSource");
            var supervisor = Runtime("EmbeddedQaSupervisorObservationSource");
            var supervisorA = Find(supervisor, "TryOpenOnOwner");
            var supervisorB = Find(supervisor, "TryOpenOnGuest");
            var endpoint = Runtime("EmbeddedQaInheritedObservationEndpoint");
            var channel = Runtime("EmbeddedQaInheritedObservationChannel");
            var ownerEndpoint = Find(endpoint, "TryAttachOnOwner");
            var guestEndpoint = Find(endpoint, "TryAttachOnGuest");
            var runtimeMethods = module.Types.SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
            Assert(!supervisor.IsPublic && !supervisor.Methods.Any(m => m.Name == "CreateSynthetic") &&
                Calls(supervisorA, "TryReadPrivateQaGuestPlanningOwner") &&
                Calls(supervisorB, "TryRead") && supervisorB.Parameters[0].ParameterType.FullName == source.FullName &&
                Calls(ownerEndpoint, supervisorA.Name) && Calls(guestEndpoint, supervisorB.Name) &&
                !runtimeMethods.Where(m => m != ownerEndpoint && m != guestEndpoint)
                    .Any(m => Calls(m, supervisorA.Name) || Calls(m, supervisorB.Name)),
                "the private adapter is the only optional consumer of the existing verified source views");

            string[] forbiddenEndpoint = { "GetProcessById", "OpenStandardInput", "OpenStandardOutput", "GetEnvironmentVariable",
                "Connect", "Accept", "Start", "AuthorizeJoin", "AddWhitelist", "GrantAdmin", "LoadOrCreateKeyFile" };
            Assert(!endpoint.IsPublic && channel.IsAbstract && !channel.IsPublic &&
                !endpoint.Methods.Any(m => m.Name == "TryAttachSynthetic") &&
                !module.Types.Any(t => t.BaseType?.FullName == channel.FullName) &&
                ownerEndpoint.Parameters[0].ParameterType.FullName == channel.FullName &&
                guestEndpoint.Parameters[0].ParameterType.FullName == channel.FullName &&
                !runtimeMethods.Any(m => Calls(m, ownerEndpoint.Name) || Calls(m, guestEndpoint.Name) ||
                    Calls(m, "PumpOnceOnControlThread")) &&
                endpoint.Methods.Where(m => m.HasBody).All(m => !forbiddenEndpoint.Any(n => Calls(m, n))) &&
                Calls(Find(endpoint, "PumpOnceOnControlThread"), "OnControlThread") &&
                Calls(Find(endpoint, "Reply"), "TryReadRequest") && Calls(Find(endpoint, "Complete"), "TakeCompletion"),
                "QA endpoint consumes only bounded inherited mailbox evidence on the bound control thread; no bootstrap or game caller");
            var consume = Find(bridge, "TryConsume");
            var ticket = bridge.NestedTypes.Single(t => t.Name == "Ticket");
            Assert(!ticket.IsNestedPublic && ticket.Fields.Select(f => f.Name).OrderBy(n => n).SequenceEqual(
                new[] { "_owner", "Generation" }.OrderBy(n => n)),
                "a handed-out ticket does not contain an identity, slot, transport or path");
            var offer = Find(bridge, "TryStage");
            var observe = Find(coop, "TryReadPrivateQaGuestPlanningOwner");
            var route = Find(host, "ReadPrivateOwnerStatus");
            var reads = coop.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody &&
                m.Name.Contains("TryReadPrivateQaGuestPlanningOwner")).ToArray();
            Assert(request.Parameters.Count == 2 && request.Parameters[0].ParameterType.Name == "Ticket" &&
                Calls(request, consume.Name) && Calls(stage, offer.Name) && !Calls(request, "TrySelect") &&
                Calls(request, read.Name) && Calls(stage, read.Name) && Calls(read, observe.Name) &&
                Calls(consume, "TrySelect") && Calls(consume, "TryRead") && Calls(offer, "TryRead") &&
                Calls(Find(source, "TryCreate"), "TryReadPrivateQaGuestSlotProof") &&
                Calls(observe, "TryGetVerifiedOwnerPair") && Calls(observe, "WithActivePrivateQaLease") &&
                reads.Any(m => Calls(m, "get_EmbeddedOwnerPlaying") && Calls(m, route.Name) && Calls(m, "TryCapture") &&
                    Calls(m, "MatchesHeldSlot") && Calls(m, "TryGetVerifiedOwnerPair")) &&
                Calls(route, "TryReadPrivateQaOwnerRoute") && Calls(route, "MatchesUnityQaOrdinaryPublishedServerRoute") &&
                Calls(Find(Runtime("EmbeddedQaGuestOwnerCut"), "TryCapture"), "GetBlock"),
                "the request is tied to current verified A/held slot/exact live server cut and uses the owner-only status");
            var linkAdapter = host.NestedTypes.Single(t => t.Name == "PrivateQaOwnerLink");
            Assert(Calls(Find(host, "OnOwnerDetached"), "ForgetOwner") &&
                Calls(Find(host, "OnOwnerDetached"), "RetireOwner") &&
                Calls(Find(coop, "ForgetOwnerJoin"), "Forget") &&
                Calls(Find(linkAdapter, "Forget"), "ForgetOwner") &&
                Calls(Find(linkAdapter, "Forget"), "RetireOwner") &&
                Calls(Find(coop, "PumpEmbeddedOwnerServer"), "AfterPoll") &&
                Calls(Find(linkAdapter, "AfterPoll"), "ReconcilePrivateQaGuestPlan") &&
                Calls(Find(coop, "ReconcilePrivateQaGuestPlan"), "get_HasPending") &&
                Calls(Find(coop, "ReconcilePrivateQaGuestPlan"), "TryReadPrivateQaGuestPlanningOwner") &&
                Calls(Find(coop, "ReconcilePrivateQaGuestPlan"), "TryRetainPrivateQaGuestPlan") &&
                Calls(Find(coop, "ReconcilePrivateQaGuestPlan"), "TryForget"),
                "the real owner pump and both exact retirement paths clear the planning observation");

            string[] forbidden = { "Send", "Connect", "Accept", "TryBindEmbeddedOwnerLoopback",
                "TryPrepareUnityQaAccess", "GrantAdmin", "TryAcceptVerifiedIdentity", "LoadOrCreateKeyFile",
                "ReadExistingKeyFile", "WriteCheckpoint", "TryCancelOwnerPreparation",
                "TryReadPrivateUnityQaRoutePair", "GetEnvironmentVariable" };
            Assert(!new[] { stage, request, observe, route, offer, consume, Find(planner, "TrySelect"), Find(source, "TryRead") }.Concat(reads)
                .Any(m => forbidden.Any(n => Calls(m, n))) &&
                !module.Types.SelectMany(t => t.Methods).Where(m => m.HasBody)
                    .Any(m => Calls(m, request.Name) || Calls(m, stage.Name)),
                "no connection, identity, ACL, transport, write or application caller consumes this private planning request");
        }
    }

    private static void VerifyEmbeddedQaGuestPlanOwnerPair()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const string runVar = "SAILWIND_COOP_UNITY_QA_RUN";
            const string pairVar = "SAILWIND_COOP_UNITY_QA_PAIR_MANIFEST_SHA256";
            const string company = "Raw Lion Workshop";
            var qa = assembly.GetType("SailwindCoop.Runtime.IsolatedUnityQa", true);
            var prior = new[] { "_lockRoot", "_verifiedOwnerConfig", "_verifiedOwnerRunRoot",
                "_verifiedGuestProfile", "_verifiedOwnerPair" }.Select(n => qa.GetField(n, all))
                .ToDictionary(f => f, f => f.GetValue(null));
            var runState = qa.GetProperty("VerifiedRunId", all);
            object previousRun = runState.GetValue(null);
            string previousRunVar = Environment.GetEnvironmentVariable(runVar), previousPairVar = Environment.GetEnvironmentVariable(pairVar);
            string run = Guid.NewGuid().ToString("N");
            string root = Path.Combine(Path.GetTempPath(), "SailwindCoop.UnityQA", run);
            string a = Path.Combine(root, "clientA"), b = Path.Combine(root, "clientB");
            string aLocks = Path.Combine(a, "qa-instances"), bLocks = Path.Combine(b, "qa-instances");
            string aSlot = Path.Combine(aLocks, "slot-2.lock"), bSlot = Path.Combine(bLocks, "slot-2.lock");
            string expected = new string('a', 64), changed = new string('b', 64);
            bool Configure(string home, string copy)
            {
                string product = "SailwindCoopUnityQA_" + run + "_" + copy;
                string saves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", company, product);
                return (bool)qa.GetMethod("TryConfigure", all).Invoke(null, new object[] { home,
                    Path.Combine(home, "Sailwind_Data"), Path.Combine(home, "BepInEx", "config"), saves, company, product });
            }
            object A()
            {
                object[] args = { null };
                bool found = (bool)qa.GetMethod("TryGetVerifiedOwnerPair", all).Invoke(null, args);
                Assert(found == (args[0] != null), "the owner pair getter does not return a partial observation");
                return args[0];
            }
            string Digest(object pinned)
            {
                object stage = pinned.GetType().GetField("Stage", all).GetValue(pinned);
                return (string)stage.GetType().GetField("ManifestSha256", all).GetValue(stage);
            }
            bool Matches(object pinned, int slot, string lockPath) =>
                (bool)pinned.GetType().GetMethod("MatchesHeldSlot", all).Invoke(pinned, new object[] { slot, lockPath });

            try
            {
                Directory.CreateDirectory(aLocks);
                Directory.CreateDirectory(bLocks);
                File.WriteAllText(aSlot, "synthetic held A path");
                File.WriteAllText(bSlot, "synthetic different process path");
                Environment.SetEnvironmentVariable(runVar, run);
                Environment.SetEnvironmentVariable(pairVar, expected);
                Assert(Configure(a, "A"), "the synthetic A layout is checked by the real configure entry");
                object pinnedA = A();
                Assert(pinnedA != null && Digest(pinnedA) == expected &&
                    Matches(pinnedA, 2, aSlot) && !Matches(pinnedA, 2, bSlot) && !Matches(pinnedA, 3, aSlot),
                    "only the literal checked A run and local-slot file can be observed");

                Environment.SetEnvironmentVariable(pairVar, changed);
                Assert(ReferenceEquals(pinnedA, A()) && Digest(A()) == expected,
                    "an environment change cannot replace the pair of an already checked live A");
                Assert(Configure(b, "B") && A() == null,
                    "a guest copy never retains the earlier A pairing observation");
                Environment.SetEnvironmentVariable(pairVar, null);
                Assert(Configure(a, "A") && A() == null,
                    "the normal A-only configuration remains unable to plan a guest without explicit supervision");
            }
            finally
            {
                foreach (var saved in prior) saved.Key.SetValue(null, saved.Value);
                runState.SetValue(null, previousRun);
                Environment.SetEnvironmentVariable(runVar, previousRunVar);
                Environment.SetEnvironmentVariable(pairVar, previousPairVar);
                if (File.Exists(aSlot)) File.Delete(aSlot);
                if (File.Exists(bSlot)) File.Delete(bSlot);
                foreach (string dir in new[] { aLocks, bLocks, a, b, root })
                    if (Directory.Exists(dir)) Directory.Delete(dir);
            }
        });
    }

    private static void VerifyEmbeddedQaGuestPlanLifetime()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Type(string name) => assembly.GetType("SailwindCoop." + name, true);
            object New(Type type, params object[] args) => Activator.CreateInstance(type, all, null, args, null);
            object Invoke(Type type, object target, string name, params object[] args) =>
                type.GetMethod(name, all).Invoke(target, args);
            var mailbox = Type("Runtime.EmbeddedQaGuestPlanMailbox");
            var cut = Type("Runtime.EmbeddedQaGuestOwnerCut");
            var guest = Type("Runtime.EmbeddedUnityQaGuestSlotProof");
            var stage = Type("Runtime.EmbeddedUnityQaStagePin");
            var pin = Type("Runtime.EmbeddedUnityQaOwnerPin");
            var status = Type("Runtime.EmbeddedHostStatus");
            var key = Type("Net.ScopedJoinKey");
            var identities = Type("WorldServer.IdentityCrypto");
            string run = Guid.NewGuid().ToString("N"), world = Guid.NewGuid().ToString("N");
            Guid serverRun = Guid.NewGuid();
            var link = new object(); var candidate = new object(); var peer = new object(); var lease = new object();

            string PublicIdentity(out Guid id)
            {
                object synthetic = Invoke(identities, null, "GenerateIdentity");
                var generated = synthetic.GetType();
                byte[] secret = (byte[])generated.GetField("PrivateKey", all).GetValue(synthetic);
                Array.Clear(secret, 0, secret.Length);
                id = (Guid)generated.GetField("PlayerId", all).GetValue(synthetic);
                return (string)Invoke(identities, null, "ToHex", generated.GetField("PublicKey", all).GetValue(synthetic));
            }

            var aKey = PublicIdentity(out var aId);
            var bKey = PublicIdentity(out var bId);
            object Pair(string runId, char marker)
            {
                object[] args = { runId, new string(marker, 64), null };
                Assert((bool)Invoke(stage, null, "TryCreateExpected", args), "ordinary synthetic approved pairing");
                return args[2];
            }

            const int port = 24972, selectedSlot = 2;
            var expected = Pair(run, 'a');
            var otherPair = Pair(run, 'b');
            var owner = New(pin, run, selectedSlot, aId, aKey);
            var selectedB = New(guest, expected, selectedSlot, bId, bKey);
            var wrongPairB = New(guest, otherPair, selectedSlot, bId, bKey);
            var wrongSlotB = New(guest, expected, selectedSlot + 1, bId, bKey);
            var echoesOwner = New(guest, expected, selectedSlot, aId, aKey);
            object Status(string core = "Retained", string phase = "PublishedRoute", int peers = 1, bool loopback = true) =>
                New(status, Enum.Parse(status.GetNestedType("Core", all), core), Enum.Parse(status.GetNestedType("Owner", all), phase),
                    port, 1, peers, 7L, false, loopback);
            object Capture(object view = null, object linkPin = null, object candidatePin = null, object peerPin = null,
                object slotLease = null, long ticket = 31, ulong epoch = 5, object pair = null, Guid? netRun = null,
                bool missingLease = false)
            {
                object admission = New(key, netRun ?? serverRun, 2u, 3u, epoch, 1L, 9UL, 4u);
                object[] args = { view ?? Status(), linkPin ?? link, candidatePin ?? candidate, peerPin ?? peer,
                    missingLease ? null : slotLease ?? lease, port, ticket, world, admission, aId, 20u,
                    owner, pair ?? expected, null };
                bool ok = (bool)Invoke(cut, null, "TryCapture", args);
                return ok ? args[13] : null;
            }

            object published = Capture();
            Assert(published != null && Capture(view: Status(phase: "NotPublished")) == null &&
                Capture(view: Status(phase: "LostPublishedRoute")) == null &&
                Capture(view: Status(core: "PreparingStop")) == null &&
                Capture(view: Status(peers: 2)) == null && Capture(view: Status(loopback: false)) == null &&
                Capture(epoch: 0) == null && Capture(missingLease: true) == null,
                "only published A in a loopback-only, one-peer world with a held slot can form prerequisites");

            var box = New(mailbox);
            bool Pick(object approved, object current, object evidence, int slot, out object selection)
            {
                object[] args = { approved, current, slot, evidence, null };
                bool ok = (bool)Invoke(mailbox, box, "TrySelect", args);
                selection = args[4];
                return ok;
            }
            bool Has() => (bool)mailbox.GetProperty("HasSelection", all).GetValue(box);
            bool Current(object selection, object ownerCut) => (bool)Invoke(mailbox, box, "IsSelected", selection, ownerCut);
            Assert(!Pick(published, published, null, selectedSlot, out _) &&
                !Pick(published, published, wrongPairB, selectedSlot, out _) &&
                !Pick(published, published, wrongSlotB, selectedSlot, out _) &&
                !Pick(published, published, echoesOwner, selectedSlot, out _) && !Has(),
                "no implicit participant, cross-run/pair, wrong B slot, or owner's identity as guest");
            Assert(Pick(published, published, selectedB, selectedSlot, out var first) && Has() &&
                !Pick(published, published, selectedB, selectedSlot, out _) && Current(first, published),
                "one explicit B observation can be planned once without a second slot being issued");
            foreach (var changed in new[] { Capture(linkPin: new object()), Capture(candidatePin: new object()),
                Capture(peerPin: new object()), Capture(slotLease: new object()), Capture(ticket: 32),
                Capture(epoch: 6), Capture(pair: otherPair), Capture(pair: Pair(run, 'a')),
                Capture(netRun: Guid.NewGuid()) })
                Assert(changed != null && !Current(first, changed), "no old plan can be reused with a new A cut");

            object next = Capture(epoch: 6);
            Invoke(mailbox, box, "Reconcile", next);
            Assert(!Has() && !Pick(published, next, selectedB, selectedSlot, out _),
                "a newly published A rejects the old displayed cut");
            Assert(Pick(next, next, selectedB, selectedSlot, out var second),
                "a fresh exact displayed cut can be explicitly selected");
            Assert(!(bool)Invoke(mailbox, box, "TryForget", first), "an earlier approval cannot clear a successor selection");
            Invoke(mailbox, box, "ForgetOwner", new object());
            Assert(Current(second, next), "an earlier owner link cannot retire a different owner's choice");
            Invoke(mailbox, box, "ForgetOwner", link);
            Assert(!Current(second, next) && !Has(), "the exact retiring link revokes its selection immediately");

            var coopType = Type("Runtime.CoopBehaviour");
            var unused = FormatterServices.GetUninitializedObject(coopType);
            object[] attempt = { published, selectedSlot, null, null };
            object[] consume = { null, null };
            Assert(!(bool)Invoke(coopType, unused, "TryStagePrivateQaGuestObservation", attempt) && attempt[3] == null &&
                !(bool)Invoke(coopType, unused, "TrySelectPrivateQaGuestPlan", consume) && consume[1] == null,
                "the application entry cannot accept an observation in the absence of the real A route");
        });
    }
}
