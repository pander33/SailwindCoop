using System.Linq;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void TestSteamClientInitializationOwnership(System.Reflection.Assembly asm,
        System.Func<System.Exception, bool> isTerminal)
    {
        const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var leaseType = asm.GetType("SailwindCoop.Net.SteamClientInitLease", true);
        var ensure = leaseType.GetMethod("EnsureInitialized", Hidden);
        var release = leaseType.GetMethod("Release", Hidden);
        object lease = System.Activator.CreateInstance(leaseType);
        bool valid = true;
        int starts = 0, stops = 0;
        System.Action start = () => valid = true;
        System.Action stop = () => valid = false;
        System.Action startClient = () => { starts++; start(); };
        System.Action stopClient = () => { stops++; stop(); };
        System.Func<bool> isValid = () => valid;
        void EnsureInitialized() => ensure.Invoke(lease, new object[] { isValid, startClient, stopClient });
        void Release() => release.Invoke(lease, new object[] { stopClient });
        System.Exception Failure()
        {
            try { EnsureInitialized(); }
            catch (System.Reflection.TargetInvocationException e) { return e.InnerException; }
            throw new System.InvalidOperationException("Half-initialized Steam must not be reported as ready.");
        }

        EnsureInitialized();
        Release();
        Assert(starts == 0 && stops == 0 && valid, "borrowing another plugin's valid Steam client must not stop or restart it");

        valid = false;
        start = () => throw new System.InvalidOperationException("SteamApi_Init returned false");
        Assert(!isTerminal(Failure()) && starts == 1 && stops == 0,
            "Steam not running before initializing is recoverable and needs no Steam shutdown");

        start = () => { valid = true; throw new System.InvalidOperationException("Dispatch init failed"); };
        var firstFailure = Failure();
        Assert(firstFailure.Message == "Dispatch init failed" && starts == 2 && stops == 1 && !valid,
            "Facepunch raised IsValid before setup failed: roll back our own attempt without hiding the failure");

        start = () => valid = true;
        EnsureInitialized();
        Assert(starts == 3 && stops == 1 && valid, "a proven rollback allows the next native initialization");
        Release();
        Assert(starts == 3 && stops == 2 && !valid, "shutdown only the successfully owned client");

        start = () => { valid = true; throw new System.InvalidOperationException("Dispatch init failed"); };
        foreach (bool cleared in new[] { false, true })
        {
            lease = System.Activator.CreateInstance(leaseType);
            valid = false;
            stop = () => { valid = !cleared; throw new System.InvalidOperationException("Interface teardown failed"); };
            int beforeStarts = starts, beforeStops = stops;
            var restart = Failure();
            Assert(isTerminal(restart) && restart.Message.Contains("Restart Sailwind") &&
                starts == beforeStarts + 1 && stops == beforeStops + 1 && valid == !cleared,
                "a failed rollback needs a restart regardless of whether it cleared Facepunch's IsValid");
            valid = true; // Could be a new externally owned client by the next frame.
            Assert(isTerminal(Failure()) && starts == beforeStarts + 1 && stops == beforeStops + 1,
                "unprovable cleanup must never restart, adopt or stop a subsequently visible external wrapper");
            Release();
            Assert(stops == beforeStops + 1, "plugin shutdown must not handle an unproven client as an owned success");
        }
    }

    private static void TestDedicatedUiReview()
    {
        const ulong FriendId = 76561198000000000UL;
        Assert(SteamJoinLink.TryResolveFriend(true, true, true, FriendId, "game.example", 7777, out var server) &&
            server.Kind == JoinLinkTargetKind.DedicatedServer && server.Host == "game.example" && server.Port == 7777,
            "a compatible friend's Dedicated endpoint must never route through their Steam peer");
        foreach (string retired in new[] { "steam:76561198000000000", "76561198000000000", "[steam:76561198000000000]:7777" })
        {
            Assert(!SteamJoinLink.TryResolveFriend(true, true, true, FriendId, retired, 7777, out var relay) &&
                !relay.IsValid, "Steam friends cannot publish a retired relay endpoint");
            string relayInvite = SteamJoinLink.Token + " srv:[steam:76561198000000000]:7777";
            Assert(!SteamJoinLink.TryParseTarget(relayInvite, out _) &&
                !SteamJoinLink.TryParseTarget(relayInvite.Split(' '), out _),
                "warm callback and cold-start argument both reject legacy relay");
        }
        Assert(!SteamJoinLink.TryResolveFriend(true, true, false, FriendId, "", 0, out var local) && !local.IsValid,
            "a Classic friend must never be treated as a Dedicated server");
        Assert(!SteamJoinLink.TryResolveFriend(true, false, true, FriendId, "game.example", 7777, out var version) &&
            !version.IsValid, "incompatible Dedicated advertisement must never fall back to Classic");
        Assert(!SteamJoinLink.TryResolveFriend(true, true, true, FriendId, "", 0, out var noAddress) && !noAddress.IsValid &&
            !SteamJoinLink.TryResolveFriend(true, true, true, FriendId, "bad host", 7777, out var invalid) && !invalid.IsValid,
            "Dedicated friend without a verified endpoint must stay disabled");
        Assert(!SteamJoinLink.IsCompatiblePresence("142", SteamJoinLink.Token + " srv:game.example",
            143, out bool hosting, out bool dedicated, out _) && hosting && dedicated,
            "an unavailable Dedicated connect endpoint must not look like a Classic friend");
        Assert(!SteamJoinLink.IsCompatiblePresence("142|SRV:unavailable", SteamJoinLink.Format(FriendId),
            143, out _, out dedicated, out _) && dedicated,
            "a Dedicated tag must not fall through to Classic when its endpoint is malformed");

        const string warmInvite = SteamJoinLink.Token + " srv:game.example:7779";
        Assert(SteamJoinLink.TryParseTarget(warmInvite, out var warm) &&
            SteamJoinLink.TryParseTarget(warmInvite.Split(' '), out var cold) &&
            warm.Kind == JoinLinkTargetKind.DedicatedServer && cold.Kind == warm.Kind &&
            warm.Host == "game.example" && cold.Host == warm.Host && warm.Port == 7779 && cold.Port == warm.Port,
            "both Steam delivery paths must resolve the same Dedicated UDP endpoint");

        var udpBookmark = new SavedHostEntry { Transport = JoinTransport.Lan, IsDedicated = true, Address = "game.example", Port = 7779 };
        var classic = new SavedHostEntry { Transport = JoinTransport.Lan, Address = "old.example", Port = 7777 };
        var relayBookmark = new SavedHostEntry { Transport = JoinTransport.Steam, IsDedicated = true, Address = FriendId.ToString(), Port = 7777 };
        var invalidBookmark = new SavedHostEntry { Transport = JoinTransport.Lan, IsDedicated = true, Address = "old.example", Port = 0 };
        Assert(udpBookmark.IsDedicatedUdpEndpoint && !classic.IsDedicatedUdpEndpoint &&
            !relayBookmark.IsDedicatedUdpEndpoint && !invalidBookmark.IsDedicatedUdpEndpoint &&
            HostBookmarks.DedicatedWithoutLiveStatus(new[] { classic, relayBookmark, null, udpBookmark, invalidBookmark }, _ => false).Single() == udpBookmark,
            "show and probe Dedicated UDP bookmarks only; leave legacy bookmarks on disk");

        WithRuntimeAssembly(asm =>
        {
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            // Exercise the real transport-independent gate, without opening Steam or LAN sockets.
            var controllerType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var tickRegistration = controllerType.GetMethod("TickSteamInviteRegistration", Hidden);
            Assert(tickRegistration != null, "startup registration gate must exist in the production assembly");
            int attempts = 0;
            bool available = false, started = false, terminalFailure = false;
            System.Func<bool> ensureReceiver = () => { attempts++; return started = available; };
            float nextAttempt = 0f, retrySeconds = 0f;
            void RegisterAt(float time, bool ready)
            {
                object[] args = { time, ready, terminalFailure, ensureReceiver, nextAttempt, retrySeconds };
                tickRegistration.Invoke(null, args);
                nextAttempt = (float)args[4];
                retrySeconds = (float)args[5];
            }
            for (float time = 0f; time < 3f; time += .25f) RegisterAt(time, false);
            Assert(attempts == 0, "passive Steam init must stay off the game's first frames");
            RegisterAt(3f, false);
            Assert(attempts == 1 && !started, "start warm invite registration without opening a discovery tab");
            for (float time = 3.25f; time < 18f; time += .25f) RegisterAt(time, false);
            Assert(attempts == 1, "an unavailable Steam client must not be reinitialized on every frame");
            RegisterAt(18f, false);
            RegisterAt(47f, false);
            Assert(attempts == 2, "offline retries must back off between attempts");
            available = true;
            RegisterAt(48f, false);
            Assert(attempts == 3 && started, "starting Steam during the startup window allows warm invites");
            RegisterAt(500f, started);
            Assert(attempts == 3, "a ready Steam API must not be reinitialized");
            attempts = 0;
            nextAttempt = retrySeconds = 0f;
            available = started = false;
            foreach (float time in new[] { 3f, 18f, 48f, 108f, 228f }) RegisterAt(time, false);
            Assert(attempts == 5 && retrySeconds == 120f && nextAttempt == 348f,
                "after the old startup budget Steam must continue at the capped interval");
            for (float time = 228.25f; time < 348f; time += .25f) RegisterAt(time, false);
            Assert(attempts == 5, "long offline sessions must not poll Steam between deadlines");
            RegisterAt(348f, false);
            RegisterAt(5000f, false);
            Assert(attempts == 7 && nextAttempt == 5120f,
                "a long gap between Unity frames must cause only one retry, not a barrage");
            available = true;
            RegisterAt(5119.75f, false);
            RegisterAt(5120f, false);
            Assert(attempts == 8 && started, "Steam started after a long offline period can still receive warm invites");
            RegisterAt(16000f, started);
            Assert(attempts == 8, "ready Steam must not be reinitialized after a late success");

            var steamType = asm.GetType("SailwindCoop.Net.SteamLink", true);
            var explainFailure = steamType.GetMethod("ExplainInitFailure", Hidden);
            bool IsTerminal(System.Exception error)
            {
                object[] args = { error, false };
                explainFailure.Invoke(null, args);
                return (bool)args[1];
            }
            Assert(!IsTerminal(new System.Exception("SteamApi_Init returned false")) &&
                !IsTerminal(new System.InvalidOperationException("Steam is starting")) &&
                IsTerminal(new System.TypeInitializationException("Steamworks", new System.DllNotFoundException())) &&
                IsTerminal(new System.EntryPointNotFoundException()) &&
                IsTerminal(new System.IO.FileLoadException()) && IsTerminal(new System.PlatformNotSupportedException()),
                "missing or incompatible dependencies stop passive retries, Steam availability does not");
            terminalFailure = true;
            RegisterAt(20000f, false);
            RegisterAt(30000f, false);
            Assert(attempts == 8, "broken dependencies must not keep retrying on Unity's main thread");
            TestSteamClientInitializationOwnership(asm, IsTerminal);

            var admissionType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var profileFlags = admissionType.GetMethod("HasRequiredDedicatedProfileFlags", Hidden);
            Assert(profileFlags != null, "Dedicated challenge and grant use a common profile policy");
            var flagsType = asm.GetType("SailwindCoop.Net.HelloExtServerFlags", true);
            uint Flag(string name) => System.Convert.ToUInt32(System.Enum.Parse(flagsType, name));
            uint[] requiredFlags = { Flag("ScopedAuthorityV1"), Flag("DeckHandoverFence"), Flag("ExactMoneyOffers") };
            uint fullProfile = requiredFlags.Aggregate(0u, (flags, flag) => flags | flag);
            bool ValidProfile(uint flags) => (bool)profileFlags.Invoke(null, new object[] { flags });
            Assert(ValidProfile(fullProfile) && ValidProfile(fullProfile | Flag("VanillaExchange")) &&
                requiredFlags.All(flag => !ValidProfile(fullProfile & ~flag)),
                "both Dedicated admission phases require the exact hand-transfer and scoped-simulation baseline");
            var recovery = asm.GetType("SailwindCoop.Sync.RecoveryPatches", true);
            var pending = recovery.GetField("_pendingDedicatedRequestId", Hidden);
            var resolved = recovery.GetField("_dedicatedBoatResolved", Hidden);
            var succeeded = recovery.GetField("_dedicatedRecoverySucceeded", Hidden);
            var notify = recovery.GetMethod("NotifyDedicatedRecoveryResolved", Hidden);
            pending.SetValue(null, 37u);
            resolved.SetValue(null, false);
            succeeded.SetValue(null, false);
            foreach (uint other in new[] { 0u, 36u, 0x80000025u })
                notify.Invoke(null, new object[] { other, true });
            Assert(!(bool)resolved.GetValue(null) && !(bool)succeeded.GetValue(null) && (uint)pending.GetValue(null) == 37u,
                "broadcast, unrelated or admin receipt completed a pending player recovery");
            notify.Invoke(null, new object[] { 37u, false });
            Assert((bool)resolved.GetValue(null) && !(bool)succeeded.GetValue(null) && (uint)pending.GetValue(null) == 0u,
                "refused receipt must resolve the wait without marking recovery succeeded");
            pending.SetValue(null, 38u);
            resolved.SetValue(null, false);
            succeeded.SetValue(null, false);
            notify.Invoke(null, new object[] { 38u, true });
            Assert((bool)resolved.GetValue(null) && (bool)succeeded.GetValue(null) && (uint)pending.GetValue(null) == 0u,
                "only our accepted receipt should consume and succeed the outstanding recovery");
            var sessionType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var session = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(sessionType);
            var rosterProperty = sessionType.GetProperty("LatestCrewRoster");
            var roster = System.Activator.CreateInstance(rosterProperty.PropertyType);
            roster.GetType().GetField("CrewBoatIndices").SetValue(roster, new ushort[] { 10, 1000 });
            rosterProperty.SetValue(session, roster);
            Assert((ushort)recovery.GetMethod("ResolveCandidateRecoveryBoatIndex", Hidden)
                .Invoke(null, new[] { session }) == 0, "missing incident hull must not move either of two registered vessels");
        });

        var history = new DedicatedAdminReplyHistory();
        Assert(history.TryBeginCommand(2f, pause: true) && history.CommandPending &&
            history.CommandStatus(3f, true).StartsWith("Waiting"), "accepted pause requires a pending reply");
        history.Record("unrelated notification");
        Assert(!history.TryBeginCommand(4f, pause: false) && history.CommandPending,
            "overlapping commands must not compete for the same untagged result");
        Assert(history.CommandStatus(14f, false).Contains("Reconnect") && history.CommandPending,
            "expired wait must show recovery without attributing a late reply to a retry");
        history.CompleteCommand("Paused=True", 15f);
        Assert(!history.CommandPending && history.CommandStatus(15f, false).Length == 0 &&
            history.CommandStatus(15f, true) == "Paused=True" && history.CommandStatus(21f, true).Length == 0,
            "matching result must end F8 wait and briefly show pause outcome in native menu");
        Assert(history.TryBeginCommand(22f, pause: false), "next command should be enabled after the reply");
        history.Clear();
        history.CompleteCommand("late", 23f);
        Assert(!history.CommandPending && history.CommandStatus(23f, true).Length == 0,
            "disconnect clears waiting, and a result without a request cannot resurrect it");

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string name, string method) => plugin.MainModule.Types
                .Single(t => t.Name == name).Methods.Single(m => m.Name == method);
            bool Calls(MethodDefinition m, string type, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == type && r.Name == name);

            var tickSteam = Find("CoopBehaviour", "TickSteamJoin");
            var tickInstructions = tickSteam.Body.Instructions.ToList();
            int startup = tickInstructions.FindIndex(i => i.Operand is MethodReference r && r.Name == "TickSteamInviteRegistration");
            int coldLaunch = tickInstructions.FindIndex(i => i.Operand is MethodReference r && r.Name == "GetCommandLineArgs");
            Assert(startup >= 0 && coldLaunch > startup &&
                Calls(tickSteam, "SteamLink", "get_Ready") &&
                Calls(tickSteam, "SteamLink", "get_PassiveInitFailureIsTerminal") &&
                Calls(Find("CoopBehaviour", ".cctor"), "SteamLink", "EnsureReady") &&
                !Calls(tickSteam, "SteamLink", "Shutdown") &&
                !tickInstructions.Any(i => i.Operand is FieldReference f && f.Name == "UseSteam") &&
                Calls(tickSteam, "SteamLink", "TakeDedicatedJoinRequest") &&
                Calls(tickSteam, "CoopBehaviour", "StartDedicatedClientSession") &&
                !Calls(tickSteam, "CoopBehaviour", "StartSteamClientSession"),
                "warm registration, cold launch and native UDP join remain independent of discovery preferences");
            var ack = Find("DedicatedClientSession", "HandleHelloExtAck");
            Assert(ack.Body.Instructions.Count(i => i.Operand is MethodReference r &&
                r.Name == "HasRequiredDedicatedProfileFlags") == 2,
                "the challenge and the final world grant must use the same required-flags predicate");
            var ensureSteam = Find("SteamLink", "EnsureReady");
            Assert(!Calls(ensureSteam, "SteamLink", "get_PassiveInitFailureIsTerminal") &&
                Calls(ensureSteam, "SteamLink", "set_PassiveInitFailureIsTerminal") &&
                Calls(ensureSteam, "String", "Equals"),
                "manual Steam actions can retry dependency failures and repeated failures do not spam logs");
            var steamInit = Find("SteamNative", "Init");
            int clientInit = steamInit.Body.Instructions.ToList().FindIndex(i =>
                i.Operand is MethodReference r && r.DeclaringType.Name == "SteamClientInitLease" && r.Name == "EnsureInitialized");
            int hookInvite = steamInit.Body.Instructions.ToList().FindIndex(i =>
                i.Operand is MethodReference r && r.DeclaringType.Name == "SteamFriends" && r.Name == "add_OnGameRichPresenceJoinRequested");
            Assert(clientInit >= 0 && hookInvite > clientInit &&
                Calls(Find("SteamNative", "Shutdown"), "SteamClientInitLease", "Release") &&
                Calls(steamInit, "SteamNative", "OnJoinRequested") &&
                Find("SteamNative", "OnJoinRequested").Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stsfld &&
                    i.Operand is FieldReference f && f.Name == "_dedicatedJoinRequest"),
                "the actual Steam client initializer must subscribe a callback that queues Dedicated endpoints");
            var watchedEndpoints = Find("CoopBehaviour", "RefreshWatchedServerEndpoints");
            Assert(Calls(watchedEndpoints, "HostBookmarks", "IsDedicatedUdpEndpoint") &&
                Calls(watchedEndpoints, "SavedHostEntry", "get_IsDedicatedUdpEndpoint") &&
                Calls(watchedEndpoints, "LanSearch", "WatchEndpoint"), "both last-join config and bookmarks must follow the Dedicated watch predicate");

            var controller = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
            var awake = Find("CoopBehaviour", "Awake");
            Assert(Calls(awake, "CoopBehaviour", "get_SessionClock") &&
                Calls(awake, "CoopBehaviour", "get_SessionRegistry") &&
                !awake.Body.Instructions.Any(i => i.Operand is MethodReference called &&
                    called.DeclaringType.Name == "CoopNet" && called.Name.StartsWith("add_On")),
                "the WorldServer runtime must own the clock and registry without subscribing to legacy sessions");
            var reset = Find("CoopBehaviour", "ResetClientSession");
            Assert(Calls(Find("CoopBehaviour", "TeardownSession"), "CoopBehaviour", "ResetClientSession") &&
                Calls(Find("CoopBehaviour", "OnApplicationQuit"), "CoopBehaviour", "ResetClientSession") &&
                Calls(reset, "NetRegistry", "Clear") && Calls(reset, "NetClock", "Reset"),
                "leaving and quitting must reset shared client state independently of the Classic transport");
            foreach (string type in new[] { "VoiceSync", "BetterPortsDockSync", "OfficeStateSync" })
            {
                var sync = plugin.MainModule.Types.Single(t => t.Name == type);
                Assert(sync.Fields.All(f => f.FieldType.Name != "CoopNet") &&
                    sync.Methods.All(m => m.Parameters.All(p => p.ParameterType.Name != "CoopNet") &&
                        (!m.HasBody || !m.Body.Instructions.Any(i => i.Operand is MethodReference call &&
                            call.DeclaringType.Name == "CoopNet"))), type + " depends on Classic transport");
            }
            Assert(Calls(Find("VoiceSync", "OnRemoteVoice"), "SessionGateway", "IsFromServer") &&
                Calls(Find("VoiceSync", "DrainOutboundToNetwork"), "SessionGateway", "Send"),
                "voice packets must use the WorldServer session in both directions");
            void ExpectNoticeOnly(string start, string reason)
            {
                var calls = Find("CoopBehaviour", start).Body.Instructions.Select(i => i.Operand)
                    .OfType<MethodReference>().ToArray();
                Assert(calls.Length == 1 && calls[0].Name == "Notice", start + ": " + reason);
            }
            ExpectNoticeOnly("StartHostSession", "the retired Classic host must stay disabled");
            // Replace only these two assertions when the public WorldServer host is ready.
            ExpectNoticeOnly("StartStandaloneBubbleWorldSession", "new world hosting is not public yet");
            ExpectNoticeOnly("StartEmbeddedBubbleHostSession", "save hosting is not public yet");
            Assert(Calls(Find("CoopMenuUI", "JoinUniversal"), "CoopBehaviour", "StartDedicatedClientSession") &&
                Calls(Find("CoopBehaviour", "ConnectReconnectDirect"), "CoopBehaviour", "StartDedicatedClientSessionCore") &&
                Calls(Find("CoopBehaviour", "RetryJoin"), "CoopBehaviour", "StartDedicatedClientSession") &&
                !Calls(Find("CoopBehaviour", "TickSteamJoin"), "CoopBehaviour", "StartSteamClientSession"),
                "manual join, reconnect, failed retry and Steam invites have a single Dedicated route");
            var config = plugin.MainModule.Types.Single(t => t.Name == "CoopConfig");
            foreach (string retired in new[] { "SharedWallet", "DiceStakes", "KnockdownByItems", "CatchThrownItems",
                "ListenIp", "SteamFriendsOnly", "AnnounceOnLan" })
                Assert(config.Fields.All(f => f.Name != retired), retired + " must not select a local multiplayer rule");

            var tiltPreference = config.Fields.Single(f => f.Name == "ReduceKnockdownCameraMotion");
            var cameraEffect = Find("PlayerKnockdown", "Show");
            Assert(cameraEffect.Body.Instructions.Any(i => i.Operand is FieldReference f && f.FullName == tiltPreference.FullName) &&
                !plugin.MainModule.Types.Where(t => t != config).SelectMany(t => t.Methods)
                    .Any(m => m.HasBody && m != cameraEffect && m.Body.Instructions
                        .Any(i => i.Operand is FieldReference f && f.FullName == tiltPreference.FullName)),
                "the accessibility preference may change only the local rendering of a knockdown");
            Assert(Calls(Find("PlayerKnockdown", "Tick"), "SessionGateway", "IsGameplayConnected") &&
                Calls(Find("ItemCatchSync", "CanCatchNow"), "CoopBehaviour", "get_PlayingCoop"),
                "falling and catching must stay in the existing connected gameplay path");
            Assert(Calls(Find("WalletSync", "OnWalletState"), "WalletSync", "ApplyDedicatedSnapshot") &&
                Calls(Find("CoopMenuUI", "Snapshot"), "WalletSync", "get_Shared") &&
                controller.Methods.Where(m => m.HasBody).All(m => !Calls(m, "WalletSync", "OnWalletDelta")),
                "Dedicated owns its wallet policy and the menu cannot change that policy locally");
            var udp = Find("CoopBehaviour", "StartDedicatedClientSessionCore");
            Assert(Calls(udp, "JoinPreferences", "TryNormalizeHost") && Calls(udp, "DedicatedClientSession", "Connect") &&
                !Calls(udp, "DedicatedClientSession", "ConnectSteam") &&
                !Calls(Find("DedicatedClientSession", "ConnectSteam"), "SteamLink", "OpenClient"),
                "there is no player-facing or callable Dedicated Steam relay connection");
            Assert(Calls(Find("RecoveryPatches", "get_Client"), "SessionGateway", "get_IsDedicatedPlaying") &&
                Calls(Find("RecoveryPatches", "PreRecoverBoat"), "RecoveryPatches", "get_Client") &&
                Calls(Find("RecoveryPatches", "PreRecoverBoat"), "RecoveryPatches", "WaitDedicatedRecovery") &&
                Calls(Find("BoatTeleport", "TickTargetBoat"), "BoatTeleport", "JoinReadyDeck") &&
                Calls(Find("PlayerSync", "SendLocalPose"), "BoatTeleport", "get_JoiningCrewVessel") &&
                Calls(Find("DebugPanel", "RequestAdminTeleport"), "LocalEmbark", "Hull") &&
                !Calls(Find("DebugPanel", "RequestAdminTeleport"), "RecoveryPatches", "DebugPrepareTeleport") &&
                !Calls(Find("DebugPanel", "RequestAdminTeleport"), "VesselRelocationRunner", "StartPlayerOnlyRelocation") &&
                Calls(Find("DebugPanel", "CompleteAdminTeleport"), "VesselRelocationRunner", "StartPlayerOnlyRelocation"),
                "recovery requires a playing WorldServer client and confirmed-only join/teleport wiring");
            Assert(Calls(Find("CoopMenuUI", "JoinFriend"), "CoopMenuUI", "TryResolveSteamFriend") &&
                Calls(Find("CoopMenuUI", "TryResolveSteamFriend"), "SteamJoinLink", "TryResolveFriend"),
                "the shared action must check compatibility, not just the rendered button");
            Assert(Calls(Find("GameMenuUI", "RefreshPausePage"), "CoopBehaviour", "DedicatedAdminStatus") &&
                Calls(Find("CoopMenuUI", "Snapshot"), "CoopBehaviour", "DedicatedAdminStatus") &&
                Calls(Find("DedicatedClientSession", "HandleWorldAdminReply"), "DedicatedAdminReplyHistory", "CompleteCommand"),
                "F8 and native pause menus must use live request state from the ordered reply");
            int activeProtocolVersion = (int)plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.Protocol")
                .Fields.Single(f => f.Name == "Version" && f.HasConstant).Constant;
            Assert(Calls(Find("CoopReport", "Build"), "CoopReport", "ActiveProtocolVersion") &&
                Calls(Find("WaterDump", "Write"), "CoopReport", "ActiveProtocolVersion") &&
                Find("CoopReport", "ActiveProtocolVersion").Body.Instructions.Any(i =>
                    i.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4 && (int)i.Operand == activeProtocolVersion),
                "both reports must use the active mode rather than always reporting Dedicated");
        }
    }
}
