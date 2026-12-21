using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteNetLib;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void RunEmbeddedQaGuestStockJoinTests()
    {
        Test("Private guest trace observes stock cuts only and is absent from shipping", VerifyEmbeddedQaGuestStockJoinBoundary);
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        if (plugin.MainModule.GetType("SailwindCoop.WorldServer.EmbeddedQaGuestStockJoinObservation") == null) return;
        Test("Normal signed Hello still refuses a guest missing from the ordinary allowlist",
            () => VerifyEmbeddedQaGuestStockJoinFixture(allowed: false, stale: false));
        Test("Only the ordinary approved offer and pre-cleanup response advance the guest trace",
            () => VerifyEmbeddedQaGuestStockJoinFixture(allowed: true, stale: false));
        Test("Replacement Hello/catalog or revoked scope never becomes an offer witness",
            () => VerifyEmbeddedQaGuestStockJoinFixture(allowed: true, stale: true));
    }

    private static void VerifyEmbeddedQaGuestStockJoinBoundary()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        TypeDefinition World(string name) => plugin.MainModule.GetType("SailwindCoop.WorldServer." + name);
        var host = World("WorldServerHost");
        var trace = World("EmbeddedQaGuestStockJoinObservation");
        MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name || m.Name.EndsWith("." + name, StringComparison.Ordinal));
        List<Instruction> CodeOf(TypeDefinition type, string name) => Find(type, name).Body.Instructions.ToList();
        bool Calls(Instruction i, string name) => i.Operand is MethodReference m && m.Name == name;
        var hello = CodeOf(host, "HandleHelloExt");
        var mods = CodeOf(host, "HandleModSyncResult");
        Assert(hello.Count(i => Calls(i, "AuthorizeJoin")) == 1 &&
            !hello.Any(i => Calls(i, "TryObservePrivateQaAllowlistMiss") || Calls(i, "TryReadEffectiveMembershipForHello")),
            "the ordinary handler authenticates once, never with the diagnostic membership verifier");
        if (trace == null)
        {
            Assert(!host.Fields.Any(f => f.Name == "_unityQaGuestStockJoin") &&
                !host.Methods.Any(m => m.Name.Contains("QaGuestStock")) &&
                !hello.Concat(mods).Any(i => i.Operand is MethodReference m && m.Name.Contains("StockOffer")),
                "Full and Thunderstore have no private observer, scope or stock handler hooks");
            return;
        }

        int consumed = hello.FindIndex(i => Calls(i, "ObserveConsumedChallenge"));
        int result = hello.FindIndex(i => Calls(i, "ObserveOrdinaryResult"));
        int arm = hello.FindIndex(i => Calls(i, "CaptureApprovedStockOffer"));
        int send = hello.FindIndex(arm, i => Calls(i, "SendToPeer"));
        int report = hello.FindIndex(i => Calls(i, "ObserveStockOfferSendReturned"));
        int beforeCleanup = mods.FindIndex(i => Calls(i, "ObserveModSyncBeforeCleanup"));
        int clear = mods.FindIndex(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f && f.Name == "PendingAuthHello");
        Assert(!trace.IsPublic && consumed > hello.FindLastIndex(i =>
                i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f && f.Name == "ChallengeIssued") &&
            consumed < hello.FindIndex(i => Calls(i, "AuthorizeJoin")) && result > hello.FindIndex(i => Calls(i, "AuthorizeJoin")) &&
            arm > result && send > arm && report > send &&
            beforeCleanup >= 0 && beforeCleanup < clear &&
            clear < mods.FindIndex(i => Calls(i, "IsWhitelisted")),
            "real stock handler supplies the consumed challenge, actual decision, send and pre-cleanup packet");
        var carrier = World("LiteNetLibWorldTransport");
        var candidates = World("EmbeddedStartCandidates");
        Assert(CodeOf(candidates, "TryTrackUnityQaGuestCarrier").Any(i => Calls(i, "AttachUnityQaGuestStockJoin")) &&
            CodeOf(candidates, "TryObserveUnityQaGuestCarrierPostAuth").Count(i => Calls(i, "HasCurrentPrivateQaGuestStockOffer")) == 2 &&
            CodeOf(carrier, "AttachUnityQaGuestStockJoin").Any(i => Calls(i, "AttachStockJoin")) &&
            CodeOf(World("EmbeddedQaGuestCarrierWindow"), "AttachStockJoin").Any(i => Calls(i, "AttachPrivateQaGuestStockJoin")) &&
            CodeOf(World("EmbeddedQaGuestCarrierWindow"), "DropPending").Any(i => Calls(i, "Revoke")) &&
            !CodeOf(carrier, "OnConnectionRequest").Any(i => i.Operand is MethodReference m && m.Name.Contains("StockJoin")),
            "only the bound private pair can consume a read-only offer witness; no request or listener change");
        Assert(!trace.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions).Any(i =>
            i.Operand is MethodReference m && new[] { "AuthorizeJoin", "TryObservePrivateQaAllowlistMiss",
                "SendToPeer", "DisconnectPeer", "CompleteAuthenticatedJoin", "IsAdmin", "IsWhitelisted" }.Contains(m.Name)),
            "the observer produces no network, role, access or profile decision");
    }

    private static void VerifyEmbeddedQaGuestStockJoinFixture(bool allowed, bool stale) => WithRuntimeAssembly(assembly =>
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        Type Get(string name) => assembly.GetType("SailwindCoop." + name, throwOnError: true);
        object New(Type type, params object[] args) => Activator.CreateInstance(type, all & ~BindingFlags.Static, null, args, null);
        object Call(Type type, object target, string name, params object[] args) => type.GetMethod(name, all).Invoke(target, args);
        object Read(object target, string name) => target.GetType().GetField(name, all).GetValue(target);
        void Set(object target, string name, object value) => target.GetType().GetField(name, all).SetValue(target, value);
        object Property(object target, string name) => target.GetType().GetProperty(name, all).GetValue(target);
        Array One(string type, object value)
        {
            var a = Array.CreateInstance(Get(type), 1); a.SetValue(value, 0); return a;
        }

        var transportType = Get("WorldServer.EmbeddedWorldServer");
        var hostType = Get("WorldServer.WorldServerHost");
        var identityType = Get("WorldServer.IdentityCrypto");
        var helloType = Get("Net.HelloExtMsg");
        var cutType = Get("Runtime.EmbeddedQaGuestOwnerCut");
        var stagePinType = Get("Runtime.EmbeddedUnityQaStagePin");
        var statusType = Get("Runtime.EmbeddedHostStatus");
        var choiceType = Get("Runtime.EmbeddedQaGuestPlanMailbox").GetNestedType("Selection", all);
        var catalogType = Get("WorldServer.ServerModCatalogSnapshot");
        object aIdentity = Call(identityType, null, "GenerateIdentity"), bIdentity = Call(identityType, null, "GenerateIdentity");
        object unrelated = Call(identityType, null, "GenerateIdentity");
        var a = (Guid)Read(aIdentity, "PlayerId");
        var b = (Guid)Read(bIdentity, "PlayerId");
        var bKey = (byte[])Read(bIdentity, "PublicKey");
        var aHex = (string)Call(identityType, null, "ToHex", Read(aIdentity, "PublicKey"));
        var bHex = (string)Call(identityType, null, "ToHex", bKey);
        int protocol = (int)Get("Net.Protocol").GetField("Version", all).GetRawConstantValue();
        byte channel = (byte)Get("Net.PeerExt").GetField("InteractiveChannel", all).GetRawConstantValue();
        byte modMode = (byte)helloType.GetField("ModeFlagModCheck", all).GetRawConstantValue();

        const string pass = "temporary-fixture-pass";
        string world = Guid.NewGuid().ToString("N"), run = Guid.NewGuid().ToString("N");
        string tmp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        string dir = Path.Combine(tmp, "SailwindCoop.StockJoinSmoke-" + run);
        string witness = new string('0', 64);
        var configType = Get("WorldServer.ServerConfig");
        var config = New(configType);
        Set(config, "WorldId", world); Set(config, "Passcode", pass); Set(config, "ShareMods", false);
        var whitelist = (List<string>)Read(config, "WhitelistIds");
        whitelist.Add(aHex);
        if (allowed) whitelist.Add(bHex); // Positive control. Default private QA has no such entry.
        object ApprovedCatalog()
        {
            var p = New(Get("Net.ModPlugin")); Set(p, "Guid", "com.sailwind.coop.qa.embedded-manifest-witness"); Set(p, "Version", "1.0.0");
            var f = New(Get("Net.ModListFile")); Set(f, "Path", "SailwindCoop.EmbeddedOwnerManifestQa.dll");
            Set(f, "Size", 1); Set(f, "Hash", new byte[32]);
            var e = New(Get("Net.ModEntry")); Set(e, "Folder", "EmbeddedOwnerManifestQa"); Set(e, "Complete", true);
            Set(e, "Plugins", One("Net.ModPlugin", p)); Set(e, "Files", One("Net.ModListFile", f));
            var cat = New(catalogType); Set(cat, "Entries", One("Net.ModEntry", e));
            return cat;
        }

        Assert(!Directory.Exists(dir), "unique synthetic fixture root");
        try
        {
            // The common server and real stock packet handlers, with only
            // in-memory serializer/queues. No Unity, sockets or profile.
            using var transport = (IDisposable)New(transportType, dir, config);
            var host = Property(transport, "Host");
            var db = Property(host, "Database");
            var players = (IDictionary)Read(db, "Players");
            var sessions = (IDictionary)Property(Property(host, "Sessions"), "ById");
            var store = Property(host, "Identity");
            var sharing = Property(host, "ModSharing");
            var catalog = ApprovedCatalog();
            Set(sharing, "_hasExplicitSource", true); Set(sharing, "_cacheDirty", false); Set(sharing, "_cached", catalog);
            var scope = New(Get("Net.ScopedJoinKey"), Read(host, "_scopedRunId"), 90u, 13u,
                Read(db, "WorldEpoch"), 4L, 9UL, 2u);
            object[] stageArgs = { run, new string('a', 64), null };
            Assert((bool)Call(stagePinType, null, "TryCreateExpected", stageArgs), "reviewed synthetic reference pair");
            var pin = New(Get("Runtime.EmbeddedUnityQaOwnerPin"), run, 0, a, aHex);
            var bPin = New(Get("Runtime.EmbeddedUnityQaGuestSlotProof"), stageArgs[2], 2, b, bHex);
            var status = New(statusType, Enum.Parse(statusType.GetNestedType("Core", all), "Retained"),
                Enum.Parse(statusType.GetNestedType("Owner", all), "PublishedRoute"),
                24972, 1, 1, 7L, false, true);
            object[] cut = { status, new object(), new object(), new object(), new object(), 24972, 1L, world, scope,
                a, 17u, pin, stageArgs[2], null };
            Assert((bool)Call(cutType, null, "TryCapture", cut), "fixture supplies the otherwise unavailable private route");
            var selection = New(choiceType, cut[13], bPin);
            Assert(!(bool)Call(store.GetType(), store, "IsAdmin", b, bHex, ""), "positive fixture is never an administrator");
            object MakeHello(byte mode, byte[] challenge = null, string code = pass, bool withSteam = false, object identity = null)
            {
                var h = New(helloType);
                Set(h, "ProtocolVersion", protocol); Set(h, "RequestedMode", mode); Set(h, "WorldId", world);
                Set(h, "PlayerName", "Stock join fixture");
                if (mode == 0) return h;
                identity = identity ?? bIdentity;
                var pub = Read(identity, "PublicKey");
                Set(h, "IdentityPubKey", pub); Set(h, "Passcode", code);
                var payload = Call(identityType, null, "BuildHelloSignaturePayload", protocol, world, pub, challenge);
                Set(h, "AuthSignature", Call(identityType, null, "Sign", Read(identity, "PrivateKey"), payload));
                if (withSteam) Set(h, "SteamTicketOpt", new byte[] { 1, 2, 3 });
                return h;
            }

            void Deliver(uint id, object message) =>
                Call(transportType, transport, "DeliverFromPeer", id, channel, DeliveryMethod.ReliableOrdered, message);
            bool GetPacket(uint id, string type, out object message)
            {
                object[] args = { id, null };
                while ((bool)Call(transportType, transport, "TryDequeueToPeer", args))
                {
                    if (Read(args[1], "Type").ToString() != type) continue;
                    message = Call(args[1].GetType(), args[1], "ReadMessage");
                    return true;
                }
                message = null;
                return false;
            }
            string Phase(object trace) => Property(trace, "LastObserved").ToString();
            bool Offer(object session) => (bool)Call(hostType, host, "HasCurrentPrivateQaGuestStockOffer", session);
            string Disconnected(uint id, string reason)
            {
                object[] args = { id, null, null };
                Assert((bool)Call(transportType, transport, "IsPeerDisconnected", args) &&
                    args[1].ToString() == reason, "disconnect uses the ordinary reason: " + reason);
                Assert(!sessions.Contains(id) && players.Count == 0 && (int)Property(host, "PlayingCount") == 0,
                    "no pending mapping, profile, Ready or Playing was produced");
                return (string)args[2];
            }

            void Case(string scenario)
            {
                uint id = (uint)Call(transportType, transport, "ConnectLocalPeer", "127.0.0.1:24973");
                var session = sessions[id];
                bool current = true, probeRecursive = false, recursiveOffer = false;
                int scopeCalls = 0;
                bool Current()
                {
                    if (probeRecursive && ++scopeCalls == 1) recursiveOffer = Offer(session);
                    return current;
                }
                var trace = Call(hostType, host, "AttachPrivateQaGuestStockJoin", session, selection,
                    catalog, witness, new Func<bool>(Current));
                Assert(trace != null && Phase(trace) == "None" && !Offer(session), "an armed observer is not admission");

                if (scenario == "NoChallenge")
                {
                    Deliver(id, MakeHello(modMode, (byte[])Read(session, "Challenge")));
                    Assert(Disconnected(id, "SessionLocked").Contains("challenge") && Phase(trace) == "None",
                        "no out-of-order stock attempt can record a consumed challenge");
                    return;
                }
                Deliver(id, MakeHello(0));
                Assert(GetPacket(id, "HelloExtAck", out var ack) && Phase(trace) == "None" &&
                    (bool)Read(session, "ChallengeIssued"), "an actual mode-zero ACK is not authentication");
                Deliver(id, MakeHello(modMode, (byte[])Read(ack, "ChallengeOrAck"),
                    code: scenario == "WrongPasscode" ? "wrong-fixture-pass" : pass, withSteam: scenario == "Steam",
                    identity: scenario == "WrongDeclaredKey" ? unrelated : null));

                if (!allowed)
                {
                    string detail = Disconnected(id, "SessionLocked");
                    string expected = scenario == "WrongPasscode" ? "passcode" : "allowlist";
                    bool exactDeclaredKey = scenario != "WrongDeclaredKey";
                    Assert(detail.IndexOf(expected, StringComparison.OrdinalIgnoreCase) >= 0 &&
                        Phase(trace) == (exactDeclaredKey ? "OrdinaryDenied" : "None") &&
                        Property(trace, "ObservedRejection").ToString() == (exactDeclaredKey ? "SessionLocked" : "None") &&
                        !Offer(session) && !GetPacket(id, "ModManifest", out _),
                        "real stock refusal stays final; a different declared key contributes no trace for B");
                    return;
                }

                if (scenario == "Steam")
                {
                    Assert(Disconnected(id, "SessionLocked").Contains("Steam") && Phase(trace) == "None" &&
                        !Offer(session), "stock optional Steam rejection stays outside this loopback trace");
                    return;
                }

                Assert(GetPacket(id, "ModManifest", out var manifest) && (bool)Read(manifest, "FilesOffered") == false &&
                    ((Array)Read(manifest, "Mods")).Length == 1 && Phase(trace) == "ManifestSendReturned" &&
                    Read(session, "Stage").ToString() == "CheckingMods" && !(bool)Read(session, "ChallengeIssued") &&
                    (string)Read(Read(session, "PendingAuthHello"), "Passcode") == "" &&
                    (Guid)Read(session, "PendingAuthPlayerId") == b && (Guid)Read(session, "PlayerId") == Guid.Empty &&
                    (uint)Read(session, "NetId") == 0 && players.Count == 0 && Offer(session),
                    "the wallet/profile/Playing path has not run; the private trace follows the actual approved pending offer");

                if (scenario == "RecursiveRead")
                {
                    probeRecursive = true;
                    Assert(Offer(session) && !recursiveOffer && scopeCalls == 1 && Phase(trace) == "ManifestSendReturned",
                        "a recursive diagnostic read can't publish or consume evidence in the outer read");
                    probeRecursive = false;
                }
                object priorHello = Read(session, "PendingAuthHello");
                if (scenario == "SwapHello") Set(session, "PendingAuthHello", MakeHello(0));
                if (scenario == "SwapCatalog") Set(session, "OfferedModCatalog", ApprovedCatalog());
                if (scenario == "Revoked") current = false;
                if (scenario == "SwapSession")
                {
                    object other = New(session.GetType());
                    Set(other, "SessionId", id); sessions[id] = other;
                }

                if (stale)
                {
                    Assert(!Offer(session), "an exact witness cannot report a stale pair");
                    Set(session, "PendingAuthHello", priorHello); Set(session, "OfferedModCatalog", catalog);
                    sessions[id] = session; current = true;
                    Assert(!Offer(session), "restoring visible fields cannot revive the discarded observation");
                }

                bool proceed = scenario == "OrdinaryBan";
                if (proceed) Call(store.GetType(), store, "Ban", bHex); // In-memory positive fixture; no config write.
                var result = New(Get("Net.ModSyncResultMsg"));
                Set(result, "Decision", Enum.Parse(Get("Net.ModSyncDecision"), proceed ? "Proceed" : "Abort"));
                Deliver(id, result);
                var why = Disconnected(id, proceed ? "SessionLocked" : "None");
                Assert((!proceed || why.Contains("banned")) && Read(session, "PendingAuthHello") == null &&
                    Read(session, "OfferedModCatalog") == null && (Guid)Read(session, "PendingAuthPlayerId") == Guid.Empty &&
                    !Offer(session) && Phase(trace) == (stale ? "None" : "ModSyncResponseObserved") &&
                    !GetPacket(id, "SpawnGrant", out _),
                    "the handler owns cleanup; seeing a response (including a refused Proceed) is not completing join");
            }

            if (!allowed) { Case("NoChallenge"); Case("WrongPasscode"); Case("AllowlistMiss"); Case("WrongDeclaredKey"); }
            else if (stale) { Case("SwapHello"); Case("SwapCatalog"); Case("SwapSession"); Case("Revoked"); }
            else { Case("Steam"); Case("Abort"); Case("RecursiveRead"); Case("OrdinaryBan"); }
        }
        finally
        {
            if (Directory.Exists(dir) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(dir)), tmp,
                    StringComparison.OrdinalIgnoreCase) && !(new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint)))
                Directory.Delete(dir, true);
        }
    });
}
