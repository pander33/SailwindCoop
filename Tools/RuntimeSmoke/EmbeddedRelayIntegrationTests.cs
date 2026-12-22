using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using Mono.Cecil;
using SailwindCoop.Net;

internal static class EmbeddedRelayIntegrationTests
{
    private const ulong HostSteamId = 76561198000012345UL;
    private const ulong OtherSteamId = 76561198000099999UL;

    internal static void Run(Action<string, Action> test, Action<Action<Assembly>> withRuntimeAssembly)
    {
        EmbeddedRelayInvitationTests.Run(test);
        test("M6 SteamJoinLink isolates EmbeddedRelay links from legacy Classic SteamPeer and Dedicated UDP links",
            TestSteamJoinLinkEmbeddedRelay);
        test("M6 EmbeddedHostController and DedicatedClientSession wire Steam Relay lifecycle, pump order and isolation",
            TestCompiledRelayWiring);
        test("M6 EmbeddedHostController stages, confirms, registers, withdraws and retires Steam Relay at runtime",
            () => TestHostRelayRuntimeLifecycle(withRuntimeAssembly));
        test("M6 DedicatedClientSession manages bounded EmbeddedRelayClient bind, reconnect and teardown",
            () => TestClientRelaySessionLifecycle(withRuntimeAssembly));
        EmbeddedRelayInviteOfferTests.Run(test);
        EmbeddedRelayInvitePreviewTests.Run(test);
    }

    private static void TestSteamJoinLinkEmbeddedRelay()
    {
        string defaultPortLink = SteamJoinLink.FormatEmbeddedRelay(HostSteamId);
        Assert(defaultPortLink == SteamJoinLink.Token + " relay:76561198000012345",
            "default virtual port formats canonical relay link");
        Assert(SteamJoinLink.TryParseTarget(defaultPortLink, out var parsed) &&
            parsed.Kind == JoinLinkTargetKind.EmbeddedRelay &&
            parsed.HostSteamId == HostSteamId && parsed.Port == 0,
            "relay link parses as EmbeddedRelay with default virtual port 0");
        Assert(SteamJoinLink.Parse(defaultPortLink) == 0UL,
            "legacy Classic SteamPeer parser must ignore relay: links");

        string customPortLink = SteamJoinLink.FormatEmbeddedRelay(HostSteamId, 27);
        Assert(customPortLink == SteamJoinLink.Token + " relay:76561198000012345:27",
            "explicit virtual port formats canonical relay link");
        Assert(SteamJoinLink.TryParseTarget(customPortLink.Split(' '), out var parsedCustom) &&
            parsedCustom.Kind == JoinLinkTargetKind.EmbeddedRelay &&
            parsedCustom.HostSteamId == HostSteamId && parsedCustom.Port == 27,
            "CLI args parse relay: link with explicit virtual port");

        // Invalid relay formats including leading zeros on SteamID64 are rejected.
        Assert(!SteamJoinLink.TryParseTarget(SteamJoinLink.Token + " relay:", out _) &&
            !SteamJoinLink.TryParseTarget(SteamJoinLink.Token + " relay:12345", out _) &&
            !SteamJoinLink.TryParseTarget(SteamJoinLink.Token + " relay:00000000000000001", out _) &&
            !SteamJoinLink.TryParseTarget(SteamJoinLink.Token + " relay:76561198000012345:70000", out _) &&
            !SteamJoinLink.TryParseTarget(SteamJoinLink.Token + " relay:76561198000012345:01", out _) &&
            !SteamJoinLink.TryParseTarget(SteamJoinLink.Token + " relay:76561198000012345:-1", out _),
            "malformed relay links and leading-zero SteamIDs are rejected");

        // Presence-only Dedicated srv: format ("143|srv:+sailwind_coop_join srv:...") remains intact with empty connect.
        string udpConnect = SteamJoinLink.FormatServer("127.0.0.1", 5599);
        Assert(SteamJoinLink.IsCompatiblePresence("143|srv:" + udpConnect, "",
            142, 143, out bool hosting, out bool dedicated, out var srvOnly) &&
            hosting && dedicated && srvOnly.Kind == JoinLinkTargetKind.DedicatedServer &&
            srvOnly.Host == "127.0.0.1" && srvOnly.Port == 5599,
            "production presence-only srv:+sailwind_coop_join format parses cleanly");

        // Presence-only relay formats (both compact and full connect suffix) work with empty connect.
        Assert(SteamJoinLink.IsCompatiblePresence("143|relay:76561198000012345", "",
            142, 143, out hosting, out dedicated, out var target) &&
            hosting && dedicated && target.Kind == JoinLinkTargetKind.EmbeddedRelay &&
            target.HostSteamId == HostSteamId && target.Port == 0,
            "presence-only compact relay tag parses with protocol 143");
        Assert(SteamJoinLink.IsCompatiblePresence("143|relay:" + customPortLink, "",
            142, 143, out hosting, out dedicated, out var fullRelayTag) &&
            hosting && dedicated && fullRelayTag.Kind == JoinLinkTargetKind.EmbeddedRelay &&
            fullRelayTag.HostSteamId == HostSteamId && fullRelayTag.Port == 27,
            "presence-only full relay connect tag parses with protocol 143");
        Assert(!SteamJoinLink.IsCompatiblePresence("142|relay:76561198000012345", defaultPortLink,
            142, 143, out hosting, out dedicated, out _) && hosting && dedicated,
            "relay presence rejects Classic protocol version 142");
        Assert(SteamJoinLink.IsCompatiblePresence("143", customPortLink,
            142, 143, out hosting, out dedicated, out var fallbackTarget) &&
            hosting && dedicated && fallbackTarget.Kind == JoinLinkTargetKind.EmbeddedRelay &&
            fallbackTarget.Port == 27,
            "connect-only relay link still identifies WorldServer protocol 143");

        // Cross-mode presence tag mismatch must never fall back to the opposite target kind.
        Assert(!SteamJoinLink.IsCompatiblePresence("143|relay:bad", udpConnect,
            142, 143, out _, out dedicated, out var badRelayFallback) && dedicated && !badRelayFallback.IsValid,
            "malformed relay presence tag must not fall back to DedicatedServer connect");
        Assert(!SteamJoinLink.IsCompatiblePresence("143|srv:bad", defaultPortLink,
            142, 143, out _, out dedicated, out var badSrvFallback) && dedicated && !badSrvFallback.IsValid,
            "malformed srv presence tag must not fall back to EmbeddedRelay connect");

        // Friend resolution enforces exact 17-digit friend SteamID match and clears stray Host.
        var dirtyAdvertised = new JoinLinkTarget { Kind = JoinLinkTargetKind.EmbeddedRelay, HostSteamId = HostSteamId, Host = "stale.example", Port = 27 };
        Assert(SteamJoinLink.TryResolveRelayFriend(true, true, true, HostSteamId, dirtyAdvertised, out var resolved) &&
            resolved.Kind == JoinLinkTargetKind.EmbeddedRelay && resolved.HostSteamId == HostSteamId &&
            resolved.Port == 27 && string.IsNullOrEmpty(resolved.Host),
            "matching Steam friend resolves normalized EmbeddedRelay target");
        Assert(!SteamJoinLink.TryResolveRelayFriend(true, true, true, OtherSteamId, parsedCustom, out _),
            "mismatched Steam friend cannot advertise another account's relay target");
        Assert(!SteamJoinLink.TryResolveRelayFriend(true, true, true, HostSteamId,
            new JoinLinkTarget { Kind = JoinLinkTargetKind.SteamPeer, HostSteamId = HostSteamId }, out _),
            "legacy SteamPeer target cannot resolve as EmbeddedRelay");
    }

    private static void TestCompiledRelayWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        var host = module.GetType("SailwindCoop.Runtime.EmbeddedHostController");
        var prep = host.NestedTypes.Single(t => t.Name == "StandardOwnerPreparation");
        var link = host.NestedTypes.Single(t => t.Name == "StandardOwnerLink");
        var ownerLink = host.NestedTypes.Single(t => t.Name == "OwnerLink");
        var client = module.GetType("SailwindCoop.Runtime.DedicatedClientSession");

        string[] Calls(TypeDefinition type, string method) =>
            type.Methods.Single(m => m.Name == method).Body.Instructions
                .Select(i => i.Operand as MethodReference).Where(m => m != null).Select(m => m.Name).ToArray();

        // StandardOwnerPreparation stages relay only after TryBindOwnerLoopbackWithLocalGuests.
        var bindCalls = Calls(prep, "TryBind");
        Assert(bindCalls.Contains("TryBindOwnerLoopbackWithLocalGuests") &&
            bindCalls.Contains("TryStageSteamRelay") &&
            Array.IndexOf(bindCalls, "TryBindOwnerLoopbackWithLocalGuests") < Array.IndexOf(bindCalls, "TryStageSteamRelay"),
            "relay staging happens only after local guest loopback bind succeeds");

        // OwnerLink confirms relay permit only after TryPublishOwner and rolls back on failure.
        var publishCalls = Calls(ownerLink, "TryPublishLocalGuestAdmission");
        Assert(publishCalls.Contains("TryPublishOwner") &&
            publishCalls.Contains("TryConfirmPublishedOwnerRelay") &&
            publishCalls.Contains("WithdrawSteamRelayOwner") &&
            Array.IndexOf(publishCalls, "TryPublishOwner") < Array.IndexOf(publishCalls, "TryConfirmPublishedOwnerRelay"),
            "relay owner permit is confirmed only after server owner publication and withdraws on rollback");

        // StandardOwnerLink.PollCore pumps relay before TryPollOwner and flushes after.
        var pollCalls = Calls(link, "PollCore");
        int pumpIdx = Array.IndexOf(pollCalls, "PumpSteamRelayToWorld");
        int pollIdx = Array.IndexOf(pollCalls, "TryPollOwner");
        int flushIdx = Array.IndexOf(pollCalls, "FlushSteamRelayToGuests");
        Assert(pumpIdx >= 0 && pollIdx > pumpIdx && flushIdx > pollIdx,
            "relay PumpToWorld runs before WorldServer poll and FlushToGuests runs after");

        // DetachOwnerAttempt and ReleaseCandidateResources retire relay cleanly.
        var detachCalls = Calls(host, "DetachOwnerAttempt");
        Assert(detachCalls.Contains("WithdrawSteamRelayOwner") && detachCalls.Contains("RetireSteamRelay") &&
            Calls(host, "ReleaseCandidateResources").Contains("RetireSteamRelay"),
            "owner detach and candidate release withdraw and retire the exact relay ticket");

        // DedicatedClientSession wires relay pump, teardown, and clean Dispose order (Stop before Clear).
        var clientPollCalls = Calls(client, "PollAndTick");
        int firstPump = Array.IndexOf(clientPollCalls, "PumpEmbeddedRelay");
        int netPoll = Array.IndexOf(clientPollCalls, "PollEvents");
        int lastPump = Array.LastIndexOf(clientPollCalls, "PumpEmbeddedRelay");
        Assert(firstPump >= 0 && netPoll > firstPump && lastPump > netPoll,
            "client PollAndTick pumps embedded relay around LiteNetLib PollEvents");
        var disposeCalls = Calls(client, "Dispose");
        Assert(Calls(client, "StopCore").Contains("StopEmbeddedRelayOnSessionTeardown") &&
            Calls(client, "Connect").Contains("ClearEmbeddedRelayHistory") &&
            Array.IndexOf(disposeCalls, "Stop") < Array.IndexOf(disposeCalls, "ClearEmbeddedRelayHistory"),
            "client StopCore tears down relay, Connect clears history, Dispose stops before clearing");

        // Neither EmbeddedHostController nor DedicatedClientSession leaks Steamworks.* types into its method signatures.
        foreach (var coreType in new[] { host, client })
        {
            foreach (var m in coreType.Methods)
            {
                Assert(!m.ReturnType.FullName.StartsWith("Steamworks", StringComparison.Ordinal),
                    "core runtime method return must not reference Steamworks: " + coreType.Name + "." + m.Name);
                foreach (var p in m.Parameters)
                    Assert(!p.ParameterType.FullName.StartsWith("Steamworks", StringComparison.Ordinal),
                        "core runtime method param must not reference Steamworks: " + coreType.Name + "." + m.Name);
            }
        }

        // WorldServer layer stays strictly Steamworks-free.
        var worldServerTypes = module.Types.Where(t => t.Namespace == "SailwindCoop.WorldServer");
        foreach (var t in worldServerTypes)
        {
            foreach (var f in t.Fields)
                Assert(!f.FieldType.FullName.StartsWith("Steamworks", StringComparison.Ordinal),
                    "WorldServer field must not reference Steamworks: " + t.FullName + "." + f.Name);
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var instr in m.Body.Instructions)
                {
                    if (instr.Operand is MemberReference mr && mr.DeclaringType != null &&
                        mr.DeclaringType.FullName.StartsWith("Steamworks", StringComparison.Ordinal))
                        Assert(false, "WorldServer method must not reference Steamworks: " + t.FullName + "." + m.Name);
                }
            }
        }
    }

    private static void TestHostRelayRuntimeLifecycle(Action<Action<Assembly>> withRuntimeAssembly)
    {
        string temp = Path.Combine(Path.GetTempPath(), "sw-m6-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            withRuntimeAssembly(assembly =>
            {
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                var hostType = assembly.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
                var candidatesType = assembly.GetType("SailwindCoop.WorldServer.EmbeddedStartCandidates", true);
                var ownedType = assembly.GetType("SailwindCoop.WorldServer.EmbeddedOwnedWorld", true);
                var selType = assembly.GetType("SailwindCoop.WorldServer.PlayableWorldSelection", true);
                var idCrypto = assembly.GetType("SailwindCoop.WorldServer.IdentityCrypto", true);
                var cfgType = assembly.GetType("SailwindCoop.WorldServer.ServerConfig", true);
                var dbType = assembly.GetType("SailwindCoop.WorldServer.WorldDatabase", true);
                var writerType = assembly.GetType("SailwindCoop.WorldServer.CheckpointWriter", true);
                var originType = assembly.GetType("SailwindCoop.WorldServer.EmbeddedWorldOrigin", true);
                var profileType = assembly.GetType("SailwindCoop.WorldServer.DedicatedWorldProfile", true);
                var admissionType = assembly.GetType("SailwindCoop.WorldServer.EmbeddedGuestAdmission", true);
                var receiptType = assembly.GetType("SailwindCoop.WorldServer.OperationReceiptRecord", true);

                // Seed a stopped canonical Embedded world with MaxClients=3.
                string keyPath = Path.Combine(temp, "owner.key");
                object id = idCrypto.GetMethod("LoadOrCreateKeyFile", all).Invoke(null, new object[] { keyPath });
                Guid ownerId = (Guid)id.GetType().GetField("PlayerId", all).GetValue(id);
                string ownerPubHex = (string)idCrypto.GetMethod("ToHex", all).Invoke(null,
                    new[] { id.GetType().GetField("PublicKey", all).GetValue(id) });
                string worldsRoot = Path.Combine(temp, "worlds");
                Guid worldGuid = Guid.NewGuid();
                string worldId = worldGuid.ToString("N");
                string worldDir = Path.Combine(worldsRoot, worldId);
                var features = profileType.GetField("RequiredFeatures", all).GetValue(null);
                object db = dbType.GetMethod("CreateDefault", all).Invoke(null, new object[] { worldId });
                dbType.GetMethod("InitializeDurableCommandWorld", all).Invoke(db, new[] { features });
                originType.GetMethod("RecordNew", all).Invoke(null, new object[] { db, ownerId, ownerPubHex });
                using (var w = (IDisposable)Activator.CreateInstance(writerType, worldDir))
                {
                    writerType.GetMethod("AcquireWorldLock", all).Invoke(w, null);
                    writerType.GetMethod("CreateFreshDurableCommandLayout", all).Invoke(w, new[] { features });
                    writerType.GetMethod("EnsureTemplate", all).Invoke(w, new object[] { null, false });
                    writerType.GetMethod("WriteAdminBaseline", all).Invoke(w, new object[] { db, Array.CreateInstance(receiptType, 0) });
                }
                object cfg = Activator.CreateInstance(cfgType);
                cfgType.GetField("WorldId", all).SetValue(cfg, worldId);
                cfgType.GetField("WorldDirectory", all).SetValue(cfg, ".");
                cfgType.GetField("Port", all).SetValue(cfg, 0);
                cfgType.GetField("MaxClients", all).SetValue(cfg, 3);
                cfgType.GetField("RequireScopedAuthorityV1", all).SetValue(cfg, true);
                File.WriteAllText(Path.Combine(worldDir, "server.config.json"),
                    (string)cfgType.GetMethod("ToJson", all).Invoke(cfg, null));

                object owned = ownedType.GetMethod("SelectCurrent", all).Invoke(null, new object[] { worldsRoot, worldGuid, keyPath });
                object selection = selType.GetMethod("ForOwnedWorld", all).Invoke(null, new[] { owned });

                using (var host = (IDisposable)Activator.CreateInstance(hostType))
                {
                    object[] prepArgs = { worldDir, selection, null };
                    Assert((bool)hostType.GetMethod("TryPrepareCanonicalCandidate", all).Invoke(host, prepArgs),
                        "prepare canonical candidate");
                    object ticket = prepArgs[2];
                    Assert((bool)hostType.GetMethod("TryOpenCanonicalCandidate", all).Invoke(host, new[] { ticket }),
                        "open canonical candidate");

                    object candidates = hostType.GetField("_startCandidates", all).GetValue(host);
                    object[] bindArgs = { ticket, ownerId, ownerPubHex, 0, null };
                    Assert((bool)candidatesType.GetMethod("TryBindOwnerLoopbackWithLocalGuests", all).Invoke(candidates, bindArgs),
                        "bind loopback listener with guest admission");
                    int boundPort = (int)bindArgs[3];
                    object admission = bindArgs[4];
                    Assert(boundPort > 0 && admission != null, "real loopback port and EmbeddedGuestAdmission allocated");

                    // ACTUALLY execute TryStageSteamRelay at runtime (catches P0-1 WorldAlive ordering bug!).
                    object[] stageArgs = { ticket, boundPort, admission, true, null, null };
                    Assert((bool)hostType.GetMethod("TryStageSteamRelay", all).Invoke(host, stageArgs),
                        "TryStageSteamRelay must succeed on an open bound candidate");
                    Assert((bool)hostType.GetProperty("HasStagedSteamRelay", all).GetValue(host, null) &&
                        (bool)hostType.GetProperty("SteamFriendsOnly", all).GetValue(host, null) &&
                        !(bool)hostType.GetProperty("SteamRelayActive", all).GetValue(host, null),
                        "staged relay is dormant until published owner confirmation and sets SteamFriendsOnly");

                    // Unmapped loopback and direct non-loopback LAN are refused by the installed classifier.
                    object[] reserveLan = { IPAddress.Parse("192.168.1.42"), 41234, null };
                    Assert(admissionType.GetMethod("TryReserve", all).Invoke(admission, reserveLan).ToString() == "Closed",
                        "staged SteamRelayOnly refuses direct LAN");
                    object[] reserveUnmapped = { IPAddress.Loopback, 41235, null };
                    Assert(admissionType.GetMethod("TryReserve", all).Invoke(admission, reserveUnmapped).ToString() == "Closed",
                        "staged SteamRelayOnly refuses unmapped loopback before publication");

                    // Cancelling the candidate retires Steam Relay cleanly and resets SteamFriendsOnly (P2-6/P2-7).
                    Assert((bool)hostType.GetMethod("TryCancelCanonicalCandidate", all).Invoke(host, new[] { ticket }),
                        "cancel canonical candidate");
                    Assert(!(bool)hostType.GetProperty("HasStagedSteamRelay", all).GetValue(host, null) &&
                        !(bool)hostType.GetProperty("SteamFriendsOnly", all).GetValue(host, null) &&
                        !(bool)hostType.GetProperty("SteamRelayActive", all).GetValue(host, null),
                        "candidate cancellation retires Steam Relay and resets SteamFriendsOnly");
                }

                // Cancelling an owner reconnect must lead to a saved, released world, not to a dead end.
                owned = ownedType.GetMethod("SelectCurrent", all).Invoke(null, new object[] { worldsRoot, worldGuid, keyPath });
                selection = selType.GetMethod("ForOwnedWorld", all).Invoke(null, new[] { owned });
                using (var host = (IDisposable)Activator.CreateInstance(hostType))
                {
                    object[] prepArgs = { worldDir, selection, null };
                    Assert((bool)hostType.GetMethod("TryPrepareCanonicalCandidate", all).Invoke(host, prepArgs) &&
                        (bool)hostType.GetMethod("TryOpenCanonicalCandidate", all).Invoke(host, new[] { prepArgs[2] }),
                        "open the reconnect fixture");
                    object policy = hostType.GetField("OwnerReconnect", all).GetValue(host);
                    var bindingType = assembly.GetType("SailwindCoop.Runtime.EmbeddedOwnerReconnectBinding", true);
                    object target = Activator.CreateInstance(bindingType, new object[] { prepArgs[2], worldId, 1UL, 7777, ownerId });
                    var stop = hostType.GetMethod("TryFinishOwnerReconnectStop", all);
                    object[] stopArgs = { null };
                    Assert(!(bool)stop.Invoke(host, stopArgs), "no reconnect, nothing to stop");
                    Assert((bool)policy.GetType().GetMethod("BeginRecovery", all).Invoke(policy, new object[] { target, false, 60.0 }) &&
                        !(bool)stop.Invoke(host, stopArgs), "a reconnect that is still waiting is not stopped behind the owner's back");
                    Assert((bool)policy.GetType().GetMethod("CancelForStop", all).Invoke(policy, null) &&
                        (bool)stop.Invoke(host, stopArgs), "a cancelled reconnect saves and stops: " + stopArgs[0]);
                    Assert(policy.GetType().GetProperty("Phase", all).GetValue(policy, null).ToString() == "Idle" &&
                        !(bool)hostType.GetProperty("RecoveryRequired", all).GetValue(host, null),
                        "the controller is ready for another start");
                    using (File.Open(Path.Combine(worldDir, "world.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                }
            });
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    private static void TestClientRelaySessionLifecycle(Action<Action<Assembly>> withRuntimeAssembly)
    {
        withRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var hostType = assembly.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
            var sessionType = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var ctxType = assembly.GetType("SailwindCoop.Sync.CoopSessionContext", true);
            var targetType = assembly.GetType("SailwindCoop.Net.EmbeddedSteamRelayTarget", true);
            var clientType = assembly.GetType("SailwindCoop.Net.EmbeddedRelayClient", true);
            var attemptType = clientType.GetNestedType("Attempt", all);
            var endType = assembly.GetType("SailwindCoop.Net.EmbeddedRelayClientEnd", true);
            var sendResultType = assembly.GetType("SailwindCoop.Net.EmbeddedRelaySendResult", true);

            // Dormant host default: SteamRelayActive is false, no staged relay, invite refused.
            using (var host = (IDisposable)Activator.CreateInstance(hostType))
            {
                Assert(!(bool)hostType.GetProperty("SteamRelayActive", all).GetValue(host, null) &&
                    !(bool)hostType.GetProperty("HasStagedSteamRelay", all).GetValue(host, null),
                    "new EmbeddedHostController starts with Steam Relay dormant");
                object[] inviteArgs = { HostSteamId, 0, null };
                Assert(!(bool)hostType.GetMethod("TryGetEmbeddedSteamRelayInvite", all).Invoke(host, inviteArgs) &&
                    string.IsNullOrEmpty((string)inviteArgs[2]),
                    "dormant EmbeddedHostController never emits a Steam Relay invite");
            }

            object ctx = Activator.CreateInstance(ctxType);
            object session = Activator.CreateInstance(sessionType, new object[] { ctx, null, null, null });
            var netField = sessionType.GetField("_net", all);
            var peerField = sessionType.GetField("_serverPeer", all);
            var relayClientField = sessionType.GetField("_embeddedRelayClient", all);
            var relayAttemptField = sessionType.GetField("_embeddedRelayAttempt", all);
            var relayTargetField = sessionType.GetField("_embeddedRelayTarget", all);
            var relayLostField = sessionType.GetField("_embeddedRelayLostAttempt", all);
            var relayPassField = sessionType.GetField("_embeddedRelayPasscode", all);

            // Dormant default: OverSteam is false and SteamHostId is 0.
            Assert(!(bool)sessionType.GetProperty("OverSteam", all).GetValue(session, null) &&
                (ulong)sessionType.GetProperty("SteamHostId", all).GetValue(session, null) == 0UL,
                "new DedicatedClientSession starts with OverSteam=false and SteamHostId=0");

            // Create valid EmbeddedSteamRelayTarget.
            object[] tryCreateArgs = { HostSteamId, 5, null };
            Assert((bool)targetType.GetMethod("TryCreate", all).Invoke(null, tryCreateArgs),
                "create valid EmbeddedSteamRelayTarget");
            object target = tryCreateArgs[2];

            // Capture release callbacks via strongly-typed delegate on runtime assembly types.
            var releases = new List<string>();
            var releaseActionType = typeof(Action<,>).MakeGenericType(attemptType, endType);
            var helperMethod = typeof(EmbeddedRelayIntegrationTests)
                .GetMethod(nameof(RecordRelease), BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(attemptType, endType);
            var onRelease = Delegate.CreateDelegate(releaseActionType, releases, helperMethod);

            var netMgr = new LiteNetLib.NetManager((LiteNetLib.INetEventListener)session) { IPv6Enabled = false };
            try
            {
                Assert(netMgr.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0) && netMgr.LocalPort > 0,
                    "start local loopback LiteNetLib client socket");
                int localPort = netMgr.LocalPort;
                netField.SetValue(session, netMgr);

                object relayClient = clientType.GetMethod("ForBoundLocalClient", all).Invoke(null, null);
                Func<bool> localStillBound = () => netMgr.IsRunning && netMgr.LocalPort == localPort;
                object[] beginArgs = { target, new IPEndPoint(IPAddress.Loopback, localPort), null, localStillBound, onRelease, null };
                var tryBeginMethod = clientType.GetMethods(all).Single(m => m.Name == "TryBegin" && m.GetParameters().Length == 6);
                Assert((bool)tryBeginMethod.Invoke(relayClient, beginArgs) && beginArgs[5] != null,
                    "stage initial EmbeddedRelayClient attempt");
                object attempt1 = beginArgs[5];
                relayClientField.SetValue(session, relayClient);
                relayAttemptField.SetValue(session, attempt1);
                relayTargetField.SetValue(session, target);
                relayPassField.SetValue(session, "secret-pass");

                Assert(!(bool)sessionType.GetProperty("OverSteam", all).GetValue(session, null),
                    "pending relay attempt does not report OverSteam before verified bind");

                bool nativeAlive = true;
                Func<bool> stillConnected = () => nativeAlive;
                var sendDelegateType = typeof(Func<,,>).MakeGenericType(typeof(byte[]), typeof(int), sendResultType);
                var sentEnumVal = Enum.Parse(sendResultType, "Sent");
                var boxType = typeof(SendResultBox<>).MakeGenericType(sendResultType);
                object box = Activator.CreateInstance(boxType, sentEnumVal);
                var sendDel = Delegate.CreateDelegate(sendDelegateType, box, boxType.GetMethod("Send"));

                object nativeLifetime1 = new object();
                object[] bindArgs = { attempt1, nativeLifetime1, 101u, HostSteamId, stillConnected, sendDel, null };
                bool boundOk = (bool)sessionType.GetMethod("TryCompleteEmbeddedRelayBind", all).Invoke(session, bindArgs);
                Assert(boundOk && bindArgs[6] != null, "TryCompleteEmbeddedRelayBind binds private loopback endpoint and dials LiteNetLib");
                object binding1 = bindArgs[6];
                int boundPort1 = (int)sessionType.GetProperty("Port", all).GetValue(session, null);
                Assert((bool)sessionType.GetProperty("OverSteam", all).GetValue(session, null) &&
                    (ulong)sessionType.GetProperty("SteamHostId", all).GetValue(session, null) == HostSteamId &&
                    (string)sessionType.GetProperty("Host", all).GetValue(session, null) == "127.0.0.1" &&
                    boundPort1 > 0 && peerField.GetValue(session) != null,
                    "bound relay session exposes OverSteam=true, exact HostSteamId and private loopback port");

                // Simulate native transport close -> OverSteam immediately flips to false (P1-3) and records ConnectionLost.
                nativeAlive = false;
                Assert((bool)sessionType.GetMethod("NotifyEmbeddedRelayClosed", all).Invoke(session, new[] { binding1, nativeLifetime1 }),
                    "NotifyEmbeddedRelayClosed retires exact binding");
                Assert(releases.Count == 1 && releases[0] == "ConnectionLost" &&
                    !(bool)sessionType.GetProperty("OverSteam", all).GetValue(session, null) &&
                    (ulong)sessionType.GetProperty("SteamHostId", all).GetValue(session, null) == 0UL,
                    "transport loss immediately clears OverSteam/SteamHostId and records ConnectionLost");

                // Reconnect through EmbeddedRelayClient.TryReconnect -> fresh loopback port distinct from boundPort1.
                peerField.SetValue(session, null);
                object[] reconnArgs = { attempt1, new IPEndPoint(IPAddress.Loopback, localPort), localStillBound, onRelease, null };
                Assert((bool)clientType.GetMethod("TryReconnect", all).Invoke(relayClient, reconnArgs) &&
                    reconnArgs[4] != null && !ReferenceEquals(reconnArgs[4], attempt1),
                    "TryReconnect creates a fresh attempt for the exact lost target");
                object attempt2 = reconnArgs[4];
                relayAttemptField.SetValue(session, attempt2);
                relayLostField.SetValue(session, null);

                nativeAlive = true;
                object nativeLifetime2 = new object();
                object[] bind2Args = { attempt2, nativeLifetime2, 102u, HostSteamId, stillConnected, sendDel, null };
                Assert((bool)sessionType.GetMethod("TryCompleteEmbeddedRelayBind", all).Invoke(session, bind2Args),
                    "reconnected attempt binds a fresh loopback endpoint");
                int boundPort2 = (int)sessionType.GetProperty("Port", all).GetValue(session, null);
                Assert(boundPort2 > 0 && boundPort2 != boundPort1,
                    "reconnected relay never reuses a previously published loopback port");

                // Explicit teardown (preserveRelayLoss: false) retires active relay, clears lost attempt, OverSteam, and passcode (P1-1/P0-2).
                sessionType.GetMethod("StopEmbeddedRelayOnSessionTeardown", all).Invoke(session, new object[] { false });
                Assert(!(bool)sessionType.GetProperty("OverSteam", all).GetValue(session, null) &&
                    (ulong)sessionType.GetProperty("SteamHostId", all).GetValue(session, null) == 0UL &&
                    relayLostField.GetValue(session) == null &&
                    (string)relayPassField.GetValue(session) == "" &&
                    releases.Count == 2 && releases[1] == "Stop",
                    "explicit teardown retires active relay and clears lost attempt, OverSteam, and passcode");

                // After explicit teardown, reconnect is refused.
                object[] blockedReconn = { attempt2, new IPEndPoint(IPAddress.Loopback, localPort), localStillBound, onRelease, null };
                Assert(!(bool)clientType.GetMethod("TryReconnect", all).Invoke(relayClient, blockedReconn),
                    "explicit Stop forbids subsequent reconnect");
            }
            finally
            {
                if (netMgr.IsRunning) netMgr.Stop();
            }
        });
    }

    private static void RecordRelease<TAttempt, TEnd>(List<string> log, TAttempt _, TEnd end) =>
        log.Add(end.ToString());

    private sealed class SendResultBox<TResult>
    {
        private readonly TResult _value;
        public SendResultBox(TResult value) { _value = value; }
        public TResult Send(byte[] _, int __) => _value;
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("M6 Relay Integration Assertion Failed: " + msg);
    }
}

internal static class EmbeddedRelayInvitationTests
{
    private const ulong Recipient = 76561198000001001UL, Owner = 76561198000001002UL, Other = 76561198000001003UL;

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static JoinLinkTarget Relay(ulong owner, int port)
    {
        if (!SteamJoinLink.TryParseTarget(SteamJoinLink.FormatEmbeddedRelay(owner, port), out var parsed))
            throw new Exception("test setup could not parse real warm invite");
        return parsed;
    }

    private static JoinLinkTarget Udp()
    {
        if (!SteamJoinLink.TryParseTarget(SteamJoinLink.FormatServer("play.example", 7777), out var parsed))
            throw new Exception("test setup could not parse real warm UDP invite");
        return parsed;
    }

    private static bool Capture(EmbeddedRelayInvitations inbox, ulong recipient, ulong owner, JoinLinkTarget link)
    {
        JoinLinkTarget none = default;
        return inbox.Capture(recipient, owner, link, ref none);
    }

    internal static void Run(Action<string, Action> test)
    {
        test("M6 warm Relay invite binds its recipient and originating account and hands off exactly once", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var link = Relay(Owner, 0);
            Check(!Capture(inbox, Recipient, Owner, link) && inbox.Open(0) == null, "not armed without a logged-in recipient");
            var window = inbox.Open(Recipient);
            Check(!inbox.TryTake(window, Recipient, out _) && inbox.IsWaiting, "poll before a selection leaves the window open");
            Check(Capture(inbox, Recipient, Owner, link), "origin matches the link");
            Check(!Capture(inbox, Recipient, Other, link) && !Capture(inbox, Recipient, Recipient, Relay(Recipient, 42)),
                "forwarded or self invites are not an owner's invitation");
            Check(inbox.TryTake(window, Recipient, out var selected) && selected.Account == Owner && selected.VirtualPort == 0,
                "only the valid owner and virtual port are handed off");
            Check(!inbox.IsWaiting && !inbox.TryTake(window, Recipient, out _) && !Capture(inbox, Recipient, Owner, link),
                "taking a route neither rearms nor replays it");
        });
        test("M6 latest accepted invitation wins, normal UDP supersedes without consuming a later Relay invite", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var w = inbox.Open(Recipient);
            Check(Capture(inbox, Recipient, Owner, Relay(Owner, 2)) && Capture(inbox, Recipient, Other, Relay(Other, 65535)),
                "two accepted overlay choices");
            Check(inbox.TryTake(w, Recipient, out var newest) && newest.Account == Other && newest.VirtualPort == 65535,
                "only the last selection is returned");
            w = inbox.Open(Recipient);
            Check(Capture(inbox, Recipient, Owner, Relay(Owner, 2)), "new offer");
            inbox.DiscardPending();
            Check(!inbox.TryTake(w, Recipient, out _) && inbox.IsWaiting, "a subsequent accepted UDP invite supersedes Relay");
            Check(SteamJoinLink.TryParseTarget(SteamJoinLink.FormatServer("play.example", 7777), out var udp) &&
                !Capture(inbox, Recipient, Owner, udp), "UDP is not a Relay destination");
            Check(Capture(inbox, Recipient, Owner, Relay(Owner, 12)) && inbox.TryTake(w, Recipient, out var next) &&
                next.VirtualPort == 12, "a later valid Relay choice can supersede UDP");
        });
        test("M6 menu replacement, cancellation, account loss and shutdown retire just their own invitation", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var old = inbox.Open(Recipient);
            var link = Relay(Owner, 12);
            Check(Capture(inbox, Recipient, Owner, link), "initial offer");
            var replacement = inbox.Open(Recipient);
            inbox.Close(old);
            Check(!inbox.TryTake(old, Other, out _) && !inbox.TryTake(replacement, Recipient, out _) && inbox.IsWaiting,
                "stale take/cancel cannot reveal or close the replacement");
            Check(Capture(inbox, Recipient, Owner, link), "replacement offer");
            Check(!inbox.ObserveAccount(0) && !inbox.TryTake(replacement, Recipient, out _), "logout invalidates the consent even after relogin");
            replacement = inbox.Open(Recipient);
            Check(Capture(inbox, Recipient, Owner, link) && !inbox.TryTake(replacement, Other, out _) && !inbox.IsWaiting,
                "changing accounts while waiting discards the route");
            var last = inbox.Open(Other);
            Check(Capture(inbox, Other, Owner, link), "different account may wait in its own new scope");
            inbox.Close(last);
            Check(!inbox.TryTake(last, Other, out _), "cancellation discards the selection");
            last = inbox.Open(Other);
            Check(Capture(inbox, Other, Owner, link), "pending before shutdown");
            inbox.Reset();
            Check(!inbox.IsWaiting && !inbox.TryTake(last, Other, out _), "shutdown discards all pending state");
        });
        test("M6 a title invite review exposes a typed exact destination once, without a join handoff", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var prior = inbox.OpenDisplayOnly(Recipient, () => true);
            var active = inbox.OpenDisplayOnly(Recipient, () => true);
            Check(!inbox.TryReview(active, Recipient, out _) &&
                !Capture(inbox, Recipient, Other, Relay(Owner, 31)), "unverified or absent invites cannot appear in the preview");
            Check(Capture(inbox, Recipient, Owner, Relay(Owner, 31)) &&
                !inbox.TryTake(active, Recipient, out _) &&
                !inbox.TryReview(prior, Other, out _), "even a pending preview cannot supply a playable handoff");
            Check(inbox.TryReview(active, Recipient, out var review) && ReferenceEquals(review.Receiver, active) &&
                review.Target.Account == Owner && review.Target.VirtualPort == 31 &&
                inbox.IsCurrentReview(review, Recipient), "private review keeps the verified typed target");
            Check(!inbox.TryReview(active, Recipient, out _) && !inbox.TryTake(active, Recipient, out _) &&
                !Capture(inbox, Recipient, Other, Relay(Other, 32)) && review.Target.Account == Owner,
                "viewing consumes only the one approved invitation; another late callback cannot retarget it");
            inbox.DiscardPending();
            Check(!inbox.IsCurrentReview(review, Recipient) && !inbox.TryTake(active, Recipient, out _),
                "an accepted UDP invite supersedes even an already displayed Relay review");
        });
        test("M6 title review is lost on menu departure or account replacement without disturbing a successor", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var active = inbox.OpenDisplayOnly(Recipient, () => true);
            Check(Capture(inbox, Recipient, Owner, Relay(Owner, 7)), "first accepted native choice");
            Check(inbox.TryReview(active, Recipient, out var first), "first review available");
            Check(!inbox.IsCurrentReview(first, 0) && !inbox.IsCurrentReview(first, Recipient),
                "a departed account cannot reuse the displayed invitation");
            var successor = inbox.OpenDisplayOnly(Other, () => true);
            inbox.Close(active);
            Check(inbox.IsCurrent(successor, Other) && Capture(inbox, Other, Owner, Relay(Owner, 8)),
                "late departure only closes its own menu generation");
            Check(inbox.TryReview(successor, Other, out var second), "independent later choice");
            inbox.Close(successor);
            Check(!inbox.IsCurrentReview(second, Other) && !inbox.TryTake(successor, Other, out _),
                "Back/cancel has no replay or connect result");
        });
        test("M6 display-only receiver preserves Dedicated UDP with either callback order", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var relay = Relay(Owner, 42);
            JoinLinkTarget udp = Udp(), queued = default;
            var shown = inbox.OpenDisplayOnly(Recipient, () => true);
            Check(inbox.Capture(Recipient, Owner, relay, ref queued) && !queued.IsValid, "Relay can first be captured");
            Check(inbox.TryReview(shown, Recipient, out var review), "Relay can be displayed");
            // Mirror the two existing SteamNative branches with the same pending UDP storage.
            inbox.DiscardPending();
            queued = udp;
            Check(!inbox.IsCurrent(shown, Recipient) && !inbox.IsCurrentReview(review, Recipient) &&
                !inbox.Capture(Recipient, Owner, relay, ref queued) &&
                queued.Kind == udp.Kind && queued.Host == udp.Host && queued.Port == udp.Port,
                "Relay then UDP closes the displayed review; a later Relay cannot suppress the queued UDP");

            var waiting = inbox.OpenDisplayOnly(Recipient, () => true);
            inbox.DiscardPending();
            Check(!inbox.IsCurrent(waiting, Recipient) &&
                !inbox.Capture(Recipient, Owner, relay, ref queued) && queued.Kind == udp.Kind,
                "UDP supersedes an empty receiver even when Relay follows in the same callback pump");

            // A UDP choice may already be queued when the preview opens, before the normal menu takes it.
            waiting = inbox.OpenDisplayOnly(Recipient, () => true);
            Check(!inbox.Capture(Recipient, Owner, relay, ref queued) &&
                !inbox.TryReview(waiting, Recipient, out _) && queued.Host == udp.Host && queued.Port == udp.Port,
                "pending UDP retains its exact endpoint even if a newer display window was opened");
            queued = default;
            var current = inbox.OpenDisplayOnly(Recipient, () => true);
            Check(inbox.Capture(Recipient, Owner, relay, ref queued) && inbox.TryReview(current, Recipient, out _),
                "after normal UDP consumption, a fresh explicit receiver can review future Relay invites");
        });
        test("M6 expired menu, profile changes and account switches revoke preview at capture time", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var relay = Relay(Owner, 42);
            JoinLinkTarget queued = default;
            bool menuCurrent = true;
            int deadline = 100, now = 99;
            object original = new object(), profile = original;
            Func<bool> scope = () => menuCurrent && now < deadline && ReferenceEquals(profile, original);
            foreach (Action invalidate in new Action[] {
                () => now = deadline, () => profile = new object(), () => menuCurrent = false })
            {
                var old = inbox.OpenDisplayOnly(Recipient, scope);
                invalidate();
                Check(!inbox.Capture(Recipient, Owner, relay, ref queued) && !inbox.IsWaiting &&
                    !inbox.TryReview(old, Recipient, out _), "stale scope is retired before menu refresh");
                now = 99; profile = original; menuCurrent = true;
            }
            var account = inbox.OpenDisplayOnly(Recipient, scope);
            Check(!inbox.Capture(Other, Owner, relay, ref queued) && !inbox.IsCurrent(account, Recipient),
                "a replacement account cannot supply an invite to the original profile");
            var accepted = inbox.OpenDisplayOnly(Recipient, scope);
            Check(inbox.Capture(Recipient, Owner, relay, ref queued), "new pending invite scoped to current UI/profile");
            profile = new object();
            Check(!inbox.TryReview(accepted, Recipient, out _), "a pending preview cannot cross a profile change");
            bool available = true;
            var broken = inbox.OpenDisplayOnly(Recipient, () => available ? true : throw new InvalidOperationException());
            available = false;
            Check(!inbox.Capture(Recipient, Owner, relay, ref queued) && !inbox.IsCurrent(broken, Recipient),
                "a disposed UI predicate cannot abort native callback processing");
        });
        test("M6 display-only receiver cannot replace or upgrade a playable receiver", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var playable = inbox.Open(Recipient);
            JoinLinkTarget queued = Udp();
            Check(inbox.OpenDisplayOnly(Recipient, () => true) == null &&
                inbox.Capture(Recipient, Owner, Relay(Owner, 42), ref queued) && !queued.IsValid &&
                !inbox.TryReview(playable, Recipient, out _) &&
                inbox.TryTake(playable, Recipient, out var handoff) && handoff.VirtualPort == 42,
                "only an explicitly playable receiver can supersede UDP and take the existing typed handoff");
        });
        test("M6 shipped Steam callback routes Relay and UDP separately without dialing, hosting or starting Steam", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            MethodDefinition Find(string name, string method) => dll.MainModule.Types.Single(t => t.Name == name)
                .Methods.Single(m => m.Name == method);
            bool Calls(MethodDefinition m, string type, string method) => m.Body.Instructions.Any(i =>
                i.Operand is MethodReference called && called.DeclaringType.Name == type && called.Name == method);
            var callback = Find("SteamNative", "OnJoinRequested");
            Check(Calls(Find("SteamNative", "Init"), "SteamFriends", "add_OnGameRichPresenceJoinRequested") &&
                Calls(callback, "SteamJoinLink", "TryParseTarget") && Calls(callback, "SteamLink", "CaptureRelayInvite") &&
                Calls(callback, "SteamLink", "SupersedeRelayInvite") &&
                callback.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldsflda &&
                    i.Operand is FieldReference field && field.Name == "_dedicatedJoinRequest"),
                "existing native callback uses the exact UDP queue for conditional supersession in the tested inbox");
            Check(Calls(Find("SteamLink", "Tick"), "EmbeddedRelayInvitations", "ObserveAccount") &&
                Calls(Find("SteamLink", "Shutdown"), "EmbeddedRelayInvitations", "Reset"), "logout and shutdown revoke the window");
            foreach (var m in new[] { callback, Find("SteamLink", "OpenRelayInviteWindow"), Find("SteamLink", "CaptureRelayInvite"),
                Find("SteamLink", "TryTakeRelayInvite") })
                Check(!m.Body.Instructions.Any(i => i.Operand is MethodReference called && (called.Name == "EnsureReady" ||
                    called.Name.StartsWith("Connect", StringComparison.Ordinal) || called.Name.StartsWith("StartHost", StringComparison.Ordinal))),
                    "only supplies a typed destination: " + m.Name);
        });
    }
}
