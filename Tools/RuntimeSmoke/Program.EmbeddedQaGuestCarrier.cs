using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyEmbeddedQaGuestCarrierBoundary()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        TypeDefinition World(string name) => module.GetType("SailwindCoop.WorldServer." + name);
        var carrier = World("LiteNetLibWorldTransport");
        var candidates = World("EmbeddedStartCandidates");
        var window = World("EmbeddedQaGuestCarrierWindow");
        MethodDefinition Find(TypeDefinition type, string name) =>
            type.Methods.Single(m => m.Name == name || m.Name.EndsWith("." + name, StringComparison.Ordinal));
        bool Calls(MethodDefinition method, string target) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference reference && reference.Name == target);

        if (window == null)
        {
            Assert(World("EmbeddedQaGuestCarrierResult") == null &&
                !carrier.Methods.Any(m => m.Name.Contains("GuestObservation") || m.Name.Contains("GuestPostAuth")) &&
                !candidates.Methods.Any(m => m.Name.Contains("UnityQaGuestCarrier")),
                "shipping builds contain no second-client QA carrier seam");
            return;
        }

        Assert(!window.IsPublic && !World("EmbeddedQaGuestCarrierResult").IsPublic &&
            window.NestedTypes.Single(t => t.Name == "Ticket").Fields.Count == 0,
            "a guest ticket is an opaque reference without settings, keys or endpoint");
        var bind = Find(carrier, "TryBindUnityQaOrdinaryLoopback");
        var cap = bind.Body.Instructions.Single(i => i.OpCode.Code == Code.Stfld &&
            i.Operand is FieldReference field && field.Name == "_maxClients");
        Assert(cap.Previous.OpCode.Code == Code.Ldc_I4_1 && Calls(bind, "CreateUnityQaGuestObservation") &&
            !Find(carrier, "OnConnectionRequest").Body.Instructions.Any(i => i.Operand is MethodReference reference &&
                (reference.Name.Contains("Guest") || reference.DeclaringType.Name == window.Name)),
            "the exact private listener still has one peer and no second-request path");
        Assert(Calls(Find(candidates, "TryPollStagedUnityQaOrdinary"), "ReconcileUnityQaGuestObservation") &&
            Calls(Find(carrier, "OnPeerDisconnected"), "ForgetUnityQaGuestMapping") &&
            Calls(Find(carrier, "Dispose"), "CloseUnityQaGuestObservation"),
            "ordinary private pump, exact disconnect and disposal own observation lifetime");
        var reserve = Find(candidates, "TryReserveUnityQaGuestCarrier");
        var observe = Find(candidates, "TryObserveUnityQaGuestCarrierPostAuth");
        var nestedReads = candidates.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
        var witnessReads = window.NestedTypes.SelectMany(t => t.Methods).Concat(window.Methods)
            .Where(m => m.HasBody && m.Name.Contains("HasExactOffer")).ToArray();
        Assert(Calls(Find(candidates, "HasLiveUnityQaGuestCarrierOwner"), "WithActivePrivateQaLease") &&
            nestedReads.Any(m => Calls(m, "MatchesLiveCarrierOwner") && Calls(m, "TryReadPrivateQaOwnerRoute") &&
                Calls(m, "MatchesUnityQaOrdinaryPublishedServerRoute")) &&
            nestedReads.Any(m => Calls(m, "HasLiveUnityQaGuestCarrierOwner") && Calls(m, "IsSelected")) &&
            Calls(observe, "TryReadUnityQaGuestCarrierPeer") && Calls(observe, "TryObserveUnityQaGuestPostAuth") &&
            witnessReads.Any(m => Calls(m, "MatchesApprovedWitness")) &&
            Calls(Find(candidates, "TryReadUnityQaGuestCarrierPeer"), "TryReadUnityQaGuestMappedPeer") &&
            Calls(Find(carrier, "TryReadUnityQaGuestMappedPeer"), "MatchesUnityQaOrdinaryMappedPeer"),
            "the seam reads the actual ordinary mapped candidate and offered witness, not a phase supplied by the caller");
        string[] disallowed = { "Connect", "Accept", "Start", "DisconnectPeer", "AddWhitelist", "GrantAdmin", "AuthorizeJoin", "WriteCheckpoint" };
        Assert(new[] { reserve, observe, Find(candidates, "TryTrackUnityQaGuestCarrier") }.Concat(window.Methods.Where(m => m.HasBody))
            .All(m => !disallowed.Any(n => Calls(m, n))), "the observation never starts a route or grants access");
    }

    private static void VerifyEmbeddedQaGuestCarrierLifetime()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            Type Get(string path) => assembly.GetType("SailwindCoop." + path, true);
            object New(Type type, params object[] args) => Activator.CreateInstance(type, all & ~BindingFlags.Static, null, args, null);
            object Call(Type type, object target, string name, params object[] args) => type.GetMethod(name, all).Invoke(target, args);
            void Set(object target, string field, object value) => target.GetType().GetField(field, all).SetValue(target, value);

            var windowType = Get("WorldServer.EmbeddedQaGuestCarrierWindow");
            var cutType = Get("Runtime.EmbeddedQaGuestOwnerCut");
            var slotType = Get("Runtime.EmbeddedUnityQaGuestSlotProof");
            var pairType = Get("Runtime.EmbeddedUnityQaStagePin");
            var pinType = Get("Runtime.EmbeddedUnityQaOwnerPin");
            var statusType = Get("Runtime.EmbeddedHostStatus");
            var sessionType = Get("WorldServer.WorldClientSession");
            var stageType = Get("WorldServer.PeerJoinStage");
            var mailboxType = Get("Runtime.EmbeddedQaGuestPlanMailbox");
            var selectionType = mailboxType.GetNestedType("Selection", all);
            string run = Guid.NewGuid().ToString("N"), world = Guid.NewGuid().ToString("N");
            var a = Guid.NewGuid(); var b = Guid.NewGuid();
            var link = new object(); var candidate = new object(); var mappedOwner = new object(); var localLease = new object();
            object[] pairArgs = { run, new string('a', 64), null };
            Assert((bool)Call(pairType, null, "TryCreateExpected", pairArgs), "synthetic reviewed package pin");
            var pin = New(pinType, run, 0, a, new string('b', 64));
            var proof = New(slotType, pairArgs[2], 2, b, new string('c', 64));
            var status = New(statusType, Enum.Parse(statusType.GetNestedType("Core", all), "Retained"),
                Enum.Parse(statusType.GetNestedType("Owner", all), "PublishedRoute"), 24972, 1, 1, 7L, false, true);
            Guid serverRun = Guid.NewGuid();
            object Capture(ulong epoch)
            {
                object[] args = { status, link, candidate, mappedOwner, localLease, 24972, 31L, world,
                    New(Get("Net.ScopedJoinKey"), serverRun, 2u, 3u, epoch, 1L, 9UL, 4u), a, 20u, pin, pairArgs[2], null };
                Assert((bool)Call(cutType, null, "TryCapture", args), "synthetic read-only owner cut");
                return args[13];
            }
            var owner = Capture(5);
            object Choose() => New(selectionType, owner, proof);
            var choice = Choose();
            long ticks = 30L;
            var window = New(windowType, new Func<long>(() => ticks), 5L);
            var peer = new object();
            object session = New(sessionType);
            Set(session, "SessionId", 50u);
            object latest = choice, exactTicket = null;
            bool retain = true, scopeCurrent = true, foundExistingMembership = true;
            Action policyEffect = null, boundEffect = null;
            string witness = new string('0', 64);
            var policy = typeof(Func<,>).MakeGenericType(selectionType, typeof(bool));
            var boundPolicy = typeof(Func<,,,>).MakeGenericType(selectionType, typeof(object), typeof(uint), typeof(bool));
            var selectedArg = Expression.Parameter(selectionType, "selection");
            var reservationArg = Expression.Parameter(typeof(object), "reservation");
            var assignedArg = Expression.Parameter(typeof(uint), "assigned");
            Func<object, bool> currentCheck = s =>
            { policyEffect?.Invoke(); return retain && ReferenceEquals(s, latest); };
            Func<object, bool> scopeCheck = s => scopeCurrent && ReferenceEquals(s, latest);
            Func<object, object, uint, bool> boundCheck = (s, r, id) =>
            { boundEffect?.Invoke(); return foundExistingMembership && ReferenceEquals(r, exactTicket) && id == 50u; };
            Delegate scope = Expression.Lambda(policy,
                Expression.Invoke(Expression.Constant(scopeCheck), Expression.Convert(selectedArg, typeof(object))),
                selectedArg).Compile();
            Delegate current = Expression.Lambda(policy,
                Expression.Invoke(Expression.Constant(currentCheck), Expression.Convert(selectedArg, typeof(object))),
                selectedArg).Compile();
            Delegate bound = Expression.Lambda(boundPolicy,
                Expression.Invoke(Expression.Constant(boundCheck), Expression.Convert(selectedArg, typeof(object)), reservationArg, assignedArg),
                selectedArg, reservationArg, assignedArg).Compile();
            bool Reserve(object selected, object cut, Delegate access, out object ticket)
            {
                object[] args = { selected, cut, scope, access, bound, null };
                bool ok = (bool)Call(windowType, window, "TryReserve", args);
                ticket = args[5];
                Assert(ok == (ticket != null), "refusals never produce a pending carrier observation");
                return ok;
            }
            bool Track(object r, object netPeer, object mapped) => (bool)Call(windowType, window, "TryTrackMapped", r, netPeer, mapped);
            bool Observe(object r, object netPeer, object mapped) =>
                (bool)Call(windowType, window, "TryObserveOrdinaryPostAuth", r, netPeer, mapped, witness);
            bool HasPending() => (bool)windowType.GetProperty("HasPending", all).GetValue(window);
            Array One(string type, object value)
            {
                var one = Array.CreateInstance(Get(type), 1);
                one.SetValue(value, 0);
                return one;
            }
            object ApprovedCatalog()
            {
                var plugin = New(Get("Net.ModPlugin"));
                Set(plugin, "Guid", "com.sailwind.coop.qa.embedded-manifest-witness");
                Set(plugin, "Version", "1.0.0");
                var file = New(Get("Net.ModListFile"));
                Set(file, "Path", "SailwindCoop.EmbeddedOwnerManifestQa.dll");
                Set(file, "Size", 1);
                Set(file, "Hash", new byte[32]);
                var entry = New(Get("Net.ModEntry"));
                Set(entry, "Folder", "EmbeddedOwnerManifestQa");
                Set(entry, "Complete", true);
                Set(entry, "Plugins", One("Net.ModPlugin", plugin));
                Set(entry, "Files", One("Net.ModListFile", file));
                var catalog = New(Get("WorldServer.ServerModCatalogSnapshot"));
                Set(catalog, "Entries", One("Net.ModEntry", entry));
                return catalog;
            }
            void Offer(object mapped, Guid actor, string publicKey, object catalog = null)
            {
                Set(mapped, "Stage", Enum.Parse(stageType, "CheckingMods"));
                Set(mapped, "PendingAuthHello", New(Get("Net.HelloExtMsg")));
                Set(mapped, "PendingAuthPlayerId", actor);
                Set(mapped, "PendingAuthPubKeyHex", publicKey);
                Set(mapped, "OfferedModCatalog", catalog ?? ApprovedCatalog());
            }

            Assert(!Reserve(choice, owner, null, out _) && !Reserve(choice, Capture(6), current, out _) && !HasPending(),
                "no membership or a replacement A cut cannot stage anything");
            retain = false;
            Assert(!Reserve(choice, owner, current, out _), "a denied ordinary selection cannot create a reservation");
            retain = true;
            policyEffect = () => scopeCurrent = false;  // outer read may report success after withdrawing A's choice
            Assert(!Reserve(choice, owner, current, out _) && !HasPending(),
                "a withdrawn exact plan cannot become a reservation even when the ordinary callback reports success");
            scopeCurrent = true;
            policyEffect = null;
            Assert(Reserve(choice, owner, current, out exactTicket) && !Reserve(Choose(), owner, current, out _),
                "only one explicitly retained observation fits");
            Assert(Track(exactTicket, peer, session) && !Track(exactTicket, new object(), session) &&
                !Observe(exactTicket, peer, session), "the exact mapped candidate waits for ordinary post-auth");
            object sameIdDifferentObject = New(sessionType);
            Set(sameIdDifferentObject, "SessionId", 50u);
            Offer(sameIdDifferentObject, b, new string('c', 64));
            Offer(session, a, new string('c', 64));
            Assert(!Observe(exactTicket, peer, sameIdDifferentObject) && !Observe(exactTicket, peer, session) && HasPending(),
                "the same numeric session or a different authenticated actor cannot claim the exact observation");
            Offer(session, b, new string('d', 64));
            Assert(!Observe(exactTicket, peer, session) && HasPending(), "same player with a different verified key remains outside");
            Offer(session, b, new string('c', 64));
            Assert(!Observe(exactTicket, new object(), session) && Observe(exactTicket, peer, session) &&
                !Observe(exactTicket, peer, session) && !Reserve(choice, owner, current, out _),
                "the actual existing ordinary offer is read just once, for the current peer and explicit selection");
            Assert((uint)sessionType.GetField("NetId", all).GetValue(session) == 0u &&
                sessionType.GetField("Stage", all).GetValue(session).ToString() == "CheckingMods",
                "the observer grants no net identity or Playing state");

            latest = Choose();
            Set(session, "Stage", Enum.Parse(stageType, "Connected"));
            Assert(Reserve(latest, owner, current, out exactTicket) && Track(exactTicket, peer, session),
                "stage one exact candidate before an ordinary offer is replaced");
            Offer(session, b, new string('c', 64));
            var equivalentReplacement = ApprovedCatalog();
            boundEffect = () => Set(session, "OfferedModCatalog", equivalentReplacement);
            Assert(!Observe(exactTicket, peer, session) && !HasPending(),
                "an equivalent but replaced ordinary catalog cannot satisfy an in-flight observation");
            boundEffect = null;

            latest = Choose();
            Set(session, "Stage", Enum.Parse(stageType, "Connected"));
            Assert(Reserve(latest, owner, current, out exactTicket) && Track(exactTicket, peer, session),
                "stage a fresh candidate before owner consent is withdrawn at readback");
            Offer(session, b, new string('c', 64));
            boundEffect = () => latest = Choose(); // the returned bound membership is otherwise unchanged
            Assert(!Observe(exactTicket, peer, session) && !HasPending(),
                "a true bound callback does not preserve a replaced A selection");
            boundEffect = null;

            latest = Choose();
            Assert(Reserve(latest, owner, current, out exactTicket), "new explicit selection stages again");
            Set(session, "Stage", Enum.Parse(stageType, "Connected"));
            foundExistingMembership = false;
            Assert(!Track(exactTicket, peer, session) && !HasPending(),
                "mapping without the exact ordinary one-shot membership burns the observation");
            foundExistingMembership = true;

            latest = Choose();
            Assert(Reserve(latest, owner, current, out exactTicket), "fresh reservation before expiry");
            ticks += 5L;
            Assert(!Track(exactTicket, peer, session) && !HasPending(), "expiry is exclusive even before the next pump");
            latest = Choose();
            Assert(Reserve(latest, owner, current, out exactTicket) && Track(exactTicket, peer, session),
                "replacement is independently retained");
            Call(windowType, window, "ForgetMapped", new object(), 50u);
            Assert(HasPending(), "a stale disconnect with the same numeric session cannot retire the new peer");
            Call(windowType, window, "ForgetMapped", peer, 50u);
            Assert(!HasPending(), "the exact carrier disconnect clears the reservation");

            latest = Choose();
            Assert(Reserve(latest, owner, current, out exactTicket) && Track(exactTicket, peer, session),
                "ordinary mapping and current membership must survive together");
            policyEffect = () => Set(session, "SessionId", 51u);
            Call(windowType, window, "Reconcile");
            Assert(!HasPending(), "policy reentry may not preserve a changed mapped session ID");
            Set(session, "SessionId", 50u);
            policyEffect = null;

            latest = Choose();
            Assert(Reserve(latest, owner, current, out exactTicket), "valid before a backward clock");
            ticks--;
            Call(windowType, window, "Reconcile");
            Assert(!HasPending(), "backward time is not a renewed observation");
            ticks += 2L;
            latest = Choose();
            policyEffect = () => Call(windowType, window, "Retire");
            Assert(!Reserve(latest, owner, current, out _) && !HasPending(), "a reentrant stop cannot stage after retirement");
            policyEffect = null;
            Assert(!Reserve(latest, owner, current, out _), "the old carrier never rearms after stop");
        });
    }

}
