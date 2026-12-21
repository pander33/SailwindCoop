using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void RunEmbeddedQaGuestMembershipTests()
    {
        Test("Temporary private guest membership has no ordinary join or persistence caller", VerifyEmbeddedQaGuestMembershipBoundary);
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        if (plugin.MainModule.GetType("SailwindCoop.Runtime.EmbeddedQaGuestMembershipLease") != null)
        {
            Test("Temporary membership observes only exact B after ordinary signed Hello and still does not admit it",
                VerifyEmbeddedQaGuestMembershipPolicy);
            Test("Temporary private membership fails closed on expiry, revoke, restart and a swapped policy store",
                VerifyEmbeddedQaGuestMembershipLifecycle);
        }
    }

    private static void VerifyEmbeddedQaGuestMembershipBoundary()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        var store = module.GetType("SailwindCoop.WorldServer.IdentityStore");
        var lease = module.GetType("SailwindCoop.Runtime.EmbeddedQaGuestMembershipLease");
        var controller = module.GetType("SailwindCoop.Runtime.EmbeddedHostController");
        var candidates = module.GetType("SailwindCoop.WorldServer.EmbeddedStartCandidates");
        var authorize = store.Methods.Single(m => m.Name == "AuthorizeJoin");
        bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(
            i => i.Operand is MethodReference call && call.Name == name);
        if (lease == null)
        {
            Assert(!store.Methods.Any(m => m.Name == "TryObservePrivateQaAllowlistMiss" || m.Name == "AuthorizeJoinCore") &&
                !controller.Methods.Any(m => m.Name == "ReadPrivateQaGuestOrdinaryIdentity") &&
                !candidates.Methods.Any(m => m.Name == "ReadUnityQaGuestOrdinaryIdentity") &&
                Calls(authorize, "Verify") && Calls(authorize, "IsBanned") && Calls(authorize, "IsWhitelisted"),
                "release uses the unchanged direct ordinary verifier and contains no temporary membership entry");
            return;
        }
        var authFlow = store.Methods.Single(m => m.Name == "AuthorizeJoinCore");
        var verdict = store.Methods.Single(m => m.Name == "TryObservePrivateQaAllowlistMiss");
        var issue = lease.Methods.Single(m => m.Name == "TryIssue");
        var membership = lease.Methods.Single(m => m.Name == "TryReadEffectiveMembershipForHello");
        var controllerPolicy = controller.Methods.Single(m => m.Name == "ReadPrivateQaGuestOrdinaryIdentity");
        var candidatePolicy = candidates.Methods.Single(m => m.Name == "ReadUnityQaGuestOrdinaryIdentity");
        var external = module.Types.Where(t => t != lease).SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
        var bindingCaller = external.Single(m => Calls(m, "TryBindOrdinarySession"));
        Assert(!lease.IsPublic && issue.Parameters[0].ParameterType.Name == "PrivateQaOwnerLink" &&
            issue.Parameters[2].ParameterType.Name == "EmbeddedHostController" &&
            lease.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody).Any(m => Calls(m, controllerPolicy.Name)) &&
            lease.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody).Any(m => Calls(m, "ReadPrivateQaSelectedGuestOwner")) &&
            Calls(issue, "CanIssuePrivateQaGuestMembership") &&
            Calls(controller.Methods.Single(m => m.Name == "CanIssuePrivateQaGuestMembership"), "HasOnlyUnityQaOwnerForNewGuest") &&
            Calls(controllerPolicy, "IsPrivateUnityQaOfferLinkObservable") && Calls(controllerPolicy, candidatePolicy.Name) &&
            Calls(candidatePolicy, "TryDescribeUnityQaOrdinaryPort") && Calls(candidatePolicy, "get_IsSessionLocked") &&
            Calls(candidatePolicy, "get_Identity") &&
            issue.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "GuestPlan") &&
            Calls(authorize, authFlow.Name) && !Calls(authorize, verdict.Name) &&
            Calls(verdict, authFlow.Name) && Calls(membership, verdict.Name) &&
            Calls(authFlow, "Verify") && Calls(authFlow, "IsBanned") && Calls(authFlow, "IsWhitelisted") &&
            lease.Fields.All(f => f.FieldType.FullName != "System.Byte[]" && f.FieldType.FullName != "System.String") &&
            !lease.Methods.Where(m => m.HasBody).Any(m => new[] { "AddWhitelist", "GrantAdmin", "RemoveWhitelist",
                "Send", "Connect", "Accept", "WriteCheckpoint", "LoadOrCreateKeyFile" }.Any(name => Calls(m, name))) &&
            !external.Any(m => Calls(m, "TryReadEffectiveMembershipForHello")) &&
            bindingCaller.DeclaringType.Name == "EmbeddedQaGuestCarrierWindow" &&
            bindingCaller.Name == "TryBindPublishedOrdinaryMapping" &&
            !Calls(bindingCaller, "AuthorizeJoin") && !Calls(bindingCaller, "CompleteAuthenticatedJoin"),
            "only the private ordinary map can attach the lease; no caller uses its diagnostic verifier, stores keys, changes ACL or joins");
    }

    private static void VerifyEmbeddedQaGuestMembershipPolicy() => VerifyEmbeddedQaGuestMembership(adversarial: false);
    private static void VerifyEmbeddedQaGuestMembershipLifecycle() => VerifyEmbeddedQaGuestMembership(adversarial: true);

    private static void VerifyEmbeddedQaGuestMembership(bool adversarial)
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Get(string path) => assembly.GetType("SailwindCoop." + path, true);
            object New(Type type, params object[] args) => Activator.CreateInstance(type, all, null, args, null);
            object Invoke(Type type, object target, string name, params object[] args) =>
                type.GetMethod(name, all).Invoke(target, args);
            Delegate Read(Type result, Func<object> read) =>
                Expression.Lambda(typeof(Func<>).MakeGenericType(result),
                    Expression.Convert(Expression.Invoke(Expression.Constant(read)), result)).Compile();
            object Field(object obj, string name) => obj.GetType().GetField(name, all).GetValue(obj);
            void Set(object obj, string name, object value) => obj.GetType().GetField(name, all).SetValue(obj, value);

            var cut = Get("Runtime.EmbeddedQaGuestOwnerCut");
            var guest = Get("Runtime.EmbeddedUnityQaGuestSlotProof");
            var stage = Get("Runtime.EmbeddedUnityQaStagePin");
            var plansType = Get("Runtime.EmbeddedQaGuestPlanMailbox");
            var leaseType = Get("Runtime.EmbeddedQaGuestMembershipLease");
            var pin = Get("Runtime.EmbeddedUnityQaOwnerPin");
            var controllerType = Get("Runtime.EmbeddedHostController");
            var linkType = controllerType.GetNestedType("PrivateQaOwnerLink", all);
            var status = Get("Runtime.EmbeddedHostStatus");
            var scoped = Get("Net.ScopedJoinKey");
            var store = Get("WorldServer.IdentityStore");
            var identities = Get("WorldServer.IdentityCrypto");
            var configType = Get("WorldServer.ServerConfig");
            var sessionType = Get("WorldServer.WorldClientSession");
            var helloType = Get("Net.HelloExtMsg");
            var version = (int)Get("Net.Protocol").GetField("Version", all).GetValue(null);

            string run = Guid.NewGuid().ToString("N"), world = Guid.NewGuid().ToString("N");
            Guid serverRun = Guid.NewGuid();
            var candidate = new object(); var peer = new object(); var slotLease = new object();
            const uint ownerSession = 31, guestSession = 32;
            const int slot = 2, port = 24972;
            var link = New(linkType, null, null, port, 31L);
            Set(link, "Published", true); // A bit alone is not a real retained owner/candidate.
            const string pass = "synthetic QA fixture passcode";
            var a = Invoke(identities, null, "GenerateIdentity");
            var b = Invoke(identities, null, "GenerateIdentity");
            var other = Invoke(identities, null, "GenerateIdentity");
            Guid aId = (Guid)Field(a, "PlayerId"), bId = (Guid)Field(b, "PlayerId");
            string Hex(object identity) => (string)Invoke(identities, null, "ToHex", Field(identity, "PublicKey"));
            string aKey = Hex(a), bKey = Hex(b);
            var view = New(status, Enum.Parse(status.GetNestedType("Core", all), "Retained"),
                Enum.Parse(status.GetNestedType("Owner", all), "PublishedRoute"), port, 1, 1, 7L, false, true);
            object[] pairArgs = { run, new string('a', 64), null };
            Assert((bool)Invoke(stage, null, "TryCreateExpected", pairArgs), "synthetic reviewed pair");
            var expected = pairArgs[2];
            var owner = New(pin, run, 0, aId, aKey);
            var observedB = New(guest, expected, slot, bId, bKey);
            object Cut(ulong epoch = 5, Guid? processRun = null)
            {
                object admission = New(scoped, processRun ?? serverRun, ownerSession, 3u, epoch, 1L, 9UL, 4u);
                object[] args = { view, link, candidate, peer, slotLease, port, 31L, world, admission, aId, 20u,
                    owner, expected, null };
                Assert((bool)Invoke(cut, null, "TryCapture", args), "published synthetic A scope");
                return args[13];
            }
            var displayed = Cut();
            object current = displayed;
            long now = 100L;
            bool open = true, policyMovesOwner = false;
            int replacePolicyAfterOwnerReads = 0;
            object liveOrdinaryStore = null, replacementStore = null;
            var target = Read(cut, () =>
            {
                var before = current;
                if (policyMovesOwner) current = Cut(epoch: 6);
                if (replacePolicyAfterOwnerReads > 0 && --replacePolicyAfterOwnerReads == 0)
                    liveOrdinaryStore = replacementStore;
                return before;
            });
            object Config(bool steam = false)
            {
                var cfg = New(configType);
                Set(cfg, "WorldId", world);
                Set(cfg, "Passcode", pass);
                Set(cfg, "RequireVerifiedSteamIdentity", steam);
                ((System.Collections.Generic.IList<string>)Field(cfg, "WhitelistIds")).Add(aKey);
                return cfg;
            }
            object Select(object plans)
            {
                object[] args = { displayed, displayed, slot, observedB, null };
                Assert((bool)Invoke(plansType, plans, "TrySelect", args), "one managed planning candidate");
                return args[4];
            }
            object Issue(object plans, object selection, Func<object> readPolicy = null)
            {
                var source = Read(store, readPolicy ?? (() => open ? liveOrdinaryStore : null));
                object[] args = { plans, selection, source, target, new Func<long>(() => now), 20L, null };
                bool ok = (bool)Invoke(leaseType, null, "TryIssueCore", args);
                Assert(ok == (args[6] != null), "refusals never publish a lease");
                return args[6];
            }
            object Session(uint id, string endpoint = "127.0.0.1:24973")
            {
                var session = New(sessionType);
                Set(session, "SessionId", id);
                Set(session, "Endpoint", endpoint);
                Set(session, "Challenge", Enumerable.Repeat((byte)0x45, 32).ToArray());
                Set(session, "ChallengeIssued", true);
                return session;
            }
            object Hello(object id, object session, string code = pass, string forWorld = null, int? protocol = null, byte mode = 1)
            {
                var hello = New(helloType);
                forWorld = forWorld ?? world;
                int v = protocol ?? version;
                var pub = Field(id, "PublicKey");
                var transcript = Invoke(identities, null, "BuildHelloSignaturePayload", v, forWorld, pub, Field(session, "Challenge"));
                Set(hello, "ProtocolVersion", v);
                Set(hello, "WorldId", forWorld);
                Set(hello, "IdentityPubKey", pub);
                Set(hello, "Passcode", code);
                Set(hello, "RequestedMode", mode);
                Set(hello, "AuthSignature", Invoke(identities, null, "Sign", Field(id, "PrivateKey"), transcript));
                return hello;
            }
            bool Normal(object ordinary, object session, object hello, out string detail)
            {
                object[] args = { hello, world, version, Field(session, "Challenge"), Guid.Empty, null, null };
                bool ok = (bool)Invoke(store, ordinary, "AuthorizeJoin", args);
                detail = (string)args[6];
                return ok;
            }
            bool Observe(object lease, object selection, object carrier, object session, object hello)
            {
                object[] args = { selection, carrier, session, hello, Guid.Empty };
                bool ok = (bool)Invoke(leaseType, lease, "TryReadEffectiveMembershipForHello", args);
                Assert((Guid)args[4] == (ok ? bId : Guid.Empty), "only the planned B public identity can be observed");
                return ok;
            }
            object cfg = Config();
            var ordinaryStore = liveOrdinaryStore = New(store, cfg);
            replacementStore = New(store, Config());
            Invoke(store, replacementStore, "Ban", bKey);
            string unchanged = (string)Invoke(configType, cfg, "ToJson");
            var plan = Field(link, "GuestPlan");
            var selection = Select(plan);
            var reservation = new object();
            var pendingB = Session(guestSession);
            bool Bind(object lease, object selected, object exact, uint id) =>
                (bool)Invoke(leaseType, lease, "TryBindCarrier", selected, exact, id);
            bool BindSession(object lease, object selected, object exact, object session) =>
                (bool)Invoke(leaseType, lease, "TryBindOrdinarySession", selected, exact, session);
            bool Alive(object lease, object selected) => (bool)Invoke(leaseType, lease, "IsCurrent", selected);

            try
            {
                if (adversarial)
                {
                    object chosen = selection;
                    Tuple<object, IDisposable> Fresh()
                    {
                        Assert((bool)Invoke(plansType, plan, "TryForget", chosen), "forget the exact old selected candidate");
                        chosen = Select(plan);
                        var nextLease = (IDisposable)Issue(plan, chosen);
                        Assert(nextLease != null, "one fresh explicit B plan has fresh membership evidence");
                        return Tuple.Create(chosen, nextLease);
                    }

                    replacePolicyAfterOwnerReads = 1;
                    Assert(Issue(plan, selection) == null && ReferenceEquals(liveOrdinaryStore, replacementStore),
                        "the very same A metadata cannot carry another policy store into a new lease");
                    liveOrdinaryStore = ordinaryStore;
                    using (var scopedLease = (IDisposable)Issue(plan, selection))
                    {
                        Assert(scopedLease != null && Alive(scopedLease, selection), "membership starts under the exact owner cut");
                        current = Cut(epoch: 6);
                        Assert(!Alive(scopedLease, selection), "world epoch change revokes the exact membership");
                        current = displayed;
                        Assert(!Alive(scopedLease, selection), "an earlier epoch cannot retry the disposed scope");
                    }
                    var restarted = Fresh();
                    using (restarted.Item2)
                    {
                        current = Cut(processRun: Guid.NewGuid());
                        Assert(!Alive(restarted.Item2, restarted.Item1), "a new server run never inherits membership on the same world");
                        current = displayed;
                        Assert(!Alive(restarted.Item2, restarted.Item1), "restoring old data cannot revive a previous process lease");
                    }
                    var expiring = Fresh();
                    using (expiring.Item2)
                    {
                        now += 20L;
                        Assert(!Alive(expiring.Item2, expiring.Item1), "membership is closed at the exact expiration boundary");
                    }
                    var rewind = Fresh();
                    using (rewind.Item2)
                    {
                        now--;
                        Assert(!Alive(rewind.Item2, rewind.Item1), "clock reversal closes, never extends, membership");
                        now += 2L;
                        Assert(!Alive(rewind.Item2, rewind.Item1), "catching up the clock cannot revive the revoked lease");
                    }
                    var locked = Fresh();
                    using (locked.Item2)
                    {
                        open = false;
                        Assert(!Alive(locked.Item2, locked.Item1), "the ordinary host session lock wins");
                        open = true;
                        Assert(!Alive(locked.Item2, locked.Item1), "unlocking does not renew a former guest lease");
                    }
                    var raced = Fresh();
                    using (raced.Item2)
                    {
                        policyMovesOwner = true;
                        Assert(!Alive(raced.Item2, raced.Item1),
                            "a scope replacement while reading the host policy cannot reuse the earlier owner cut");
                        policyMovesOwner = false;
                        current = displayed;
                    }
                    var swapped = Fresh();
                    using (swapped.Item2)
                    {
                        Assert(Bind(swapped.Item2, swapped.Item1, reservation, guestSession) &&
                            BindSession(swapped.Item2, swapped.Item1, reservation, pendingB),
                            "bind exact pending B under its unchanged current ordinary store");
                        var validB = Hello(b, pendingB);
                        replacePolicyAfterOwnerReads = 3; // First two reads precede ordinary verification.
                        Assert(!Observe(swapped.Item2, swapped.Item1, reservation, pendingB, validB) &&
                            ReferenceEquals(liveOrdinaryStore, replacementStore),
                            "a store swap in the post-verification callbacks suppresses the successful membership observation");
                        liveOrdinaryStore = ordinaryStore;
                        Assert(!Alive(swapped.Item2, swapped.Item1), "restoring the first actual store cannot revive that observation");
                    }
                    var widened = Fresh();
                    using (widened.Item2)
                    {
                        Invoke(store, ordinaryStore, "AddWhitelist", bKey);
                        Assert(!Alive(widened.Item2, widened.Item1), "modified ordinary ACL is no longer the exact owner-only policy");
                        Invoke(store, ordinaryStore, "RemoveWhitelist", bKey);
                        Assert(!Alive(widened.Item2, widened.Item1), "restoring the ordinary ACL does not revive temporary evidence");
                    }
                    var disposed = Fresh();
                    var successor = Fresh();
                    using (successor.Item2)
                    {
                        Assert(!Alive(disposed.Item2, disposed.Item1), "replacing B in this exact mailbox revokes the old plan");
                        disposed.Item2.Dispose();
                        Assert(Alive(successor.Item2, successor.Item1) && !Alive(disposed.Item2, disposed.Item1),
                            "disposing an earlier reservation cannot revoke a different planned lease");
                    }
                    var steamPlans = New(plansType);
                    var steamPolicy = New(store, Config(steam: true));
                    Assert(Issue(steamPlans, Select(steamPlans), () => steamPolicy) == null,
                        "a required Steam verifier is never replaced by temporary loopback evidence");
                    Assert(unchanged == (string)Invoke(configType, cfg, "ToJson"), "expiry/revoke/restart and policy probes persist no config");
                    return;
                }

                var detachedController = New(controllerType);
                object[] unattached = { link, selection, detachedController, null };
                Assert(!(bool)Invoke(leaseType, null, "TryIssue", unattached) && unattached[3] == null,
                    "a published marker and matching plan cannot supply the actual host's policy without a retained candidate");
                using var lease = (IDisposable)Issue(plan, selection);
                Assert(lease != null && Issue(plan, selection) == null &&
                    !Bind(lease, selection, reservation, ownerSession) && Bind(lease, selection, reservation, guestSession) &&
                    !Bind(lease, selection, new object(), guestSession + 1), "one QA lease and one non-owner carrier");
                Assert(!BindSession(lease, selection, reservation, Session(guestSession, "example.invalid:24973")) &&
                    BindSession(lease, selection, reservation, pendingB) &&
                    !BindSession(lease, selection, reservation, Session(guestSession)),
                    "only one exact pending loopback peer, not the same session number on a replacement");

                var valid = Hello(b, pendingB);
                Assert(Normal(ordinaryStore, pendingB, Hello(a, pendingB), out _) &&
                    !Normal(ordinaryStore, pendingB, valid, out string deny) && deny.Contains("allowlist") &&
                    Observe(lease, selection, reservation, pendingB, valid),
                    "ordinary B still fails while the private read observes only its authenticated allowlist miss");
                object[] readMiss = { valid, world, version, Field(pendingB, "Challenge"), Guid.Empty, null };
                Assert((bool)Invoke(store, ordinaryStore, "TryObservePrivateQaAllowlistMiss", readMiss) &&
                    (Guid)readMiss[4] == bId && (string)readMiss[5] == bKey,
                    "ordinary rejection reports the exact public key that ordinary verification checked");
                // Fault-inject an inconsistent planner output, not alternate identities with equal derived IDs.
                Set(selection, "GuestPublicKey", Hex(other));
                Assert(!Observe(lease, selection, reservation, pendingB, valid),
                    "a matching actor alone cannot stand in for the selected public key");
                Set(selection, "GuestPublicKey", bKey);
                Assert(Observe(lease, selection, reservation, pendingB, valid),
                    "the same verified Hello matches again only with the exact selected public key");
                Assert(!Observe(lease, selection, new object(), pendingB, valid) &&
                    !Observe(lease, selection, reservation, Session(guestSession), valid) &&
                    !Observe(lease, selection, reservation, pendingB, Hello(other, pendingB)) &&
                    !Observe(lease, selection, reservation, pendingB, Hello(b, pendingB, code: "wrong")) &&
                    !Observe(lease, selection, reservation, pendingB, Hello(b, pendingB, forWorld: Guid.NewGuid().ToString("N"))) &&
                    !Observe(lease, selection, reservation, pendingB, Hello(b, pendingB, protocol: version + 1)) &&
                    !Observe(lease, selection, reservation, pendingB, Hello(b, pendingB, mode: 0)),
                    "foreign reservation, peer or actor and wrong passcode, world, protocol or mode cannot count");
                var anotherChallenge = Session(guestSession);
                Set(anotherChallenge, "Challenge", Enumerable.Repeat((byte)0x46, 32).ToArray());
                Assert(!Observe(lease, selection, reservation, pendingB, Hello(b, anotherChallenge)),
                    "only the bound pending session's actual nonce is consulted");
                Set(pendingB, "ChallengeIssued", false);
                Assert(!Observe(lease, selection, reservation, pendingB, valid),
                    "no observation after an ordinary handler spends that nonce");
                Set(pendingB, "ChallengeIssued", true);
                var invalid = Hello(b, pendingB);
                Set(invalid, "AuthSignature", Array.Empty<byte>());
                Assert(!Observe(lease, selection, reservation, pendingB, invalid), "a missing signature is never an allowlist-only miss");
                var needsSteam = Hello(b, pendingB);
                Set(needsSteam, "SteamTicketOpt", new byte[] { 1 });
                Assert(!Observe(lease, selection, reservation, pendingB, needsSteam), "the observation never skips a later Steam gate");
                Assert(!(bool)Invoke(store, ordinaryStore, "IsWhitelisted", bId, bKey) &&
                    !(bool)Invoke(store, ordinaryStore, "IsAdmin", bId, bKey, "") &&
                    unchanged == (string)Invoke(configType, cfg, "ToJson") &&
                    (Guid)Field(pendingB, "PlayerId") == Guid.Empty && (uint)Field(pendingB, "NetId") == 0,
                    "no persistent config, privilege or authenticated session is installed");
                Invoke(store, ordinaryStore, "Ban", bKey);
                Assert(!Observe(lease, selection, reservation, pendingB, valid) && !Alive(lease, selection),
                    "the narrower ordinary ban revokes the exact temporary membership");
                Invoke(store, ordinaryStore, "Unban", bKey);
                Assert(!Alive(lease, selection) && Issue(plan, selection) == null,
                    "removing the ban cannot silently reissue the expired selection");
            }
            finally
            {
                foreach (var identity in new[] { a, b, other })
                {
                    var secret = (byte[])Field(identity, "PrivateKey");
                    Array.Clear(secret, 0, secret.Length);
                }
            }
        });
    }
}
