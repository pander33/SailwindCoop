using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static class FastReconnectTests
{
    internal static void Run(Action<string, Action> test, Func<string> findRepoRoot,
        Func<string, string> resolveGameRootDir, Action<Action<Assembly>> withRuntime)
    {
        test("fast reconnect policy validates resume tokens, versions, hosts, and 300 s window", () => {
            var worldA = new Guid("11223344556677889900aabbccddeeff");
            var worldB = new Guid("ffeeddccbbaa00998877665544332211");
            string tokenA = FastReconnectPolicy.BuildWorldToken(worldA, 41);
            Assert(tokenA == "resume:v1:11223344556677889900aabbccddeeff:41", "unexpected token format: " + tokenA);
            Assert(FastReconnectPolicy.BuildWorldToken(Guid.Empty, 41) == "", "empty guid produced token");
            Assert(FastReconnectPolicy.BuildWorldToken(worldA, -1) == "", "negative version produced token");

            Assert(FastReconnectPolicy.TryParseWorldToken(tokenA, out Guid parsedGuid, out int parsedVersion) &&
                parsedGuid == worldA && parsedVersion == 41, "failed to parse built token");
            foreach (string bad in new[]
            {
                null,
                "",
                "resume:v2:" + worldA.ToString("N") + ":41",
                "resume:v1:" + Guid.Empty.ToString("N") + ":41",
                "resume:v1:" + worldA.ToString("D") + ":41",
                "resume:v1:" + worldA.ToString("N"),
                "resume:v1:" + worldA.ToString("N") + ":041",
                "resume:v1:" + worldA.ToString("N") + ":-1",
                "resume:v1:" + worldA.ToString("N") + ":41:extra",
                "resume:v1:not-a-guid:41",
            })
                Assert(!FastReconnectPolicy.TryParseWorldToken(bad, out _, out _), "accepted invalid token: " + bad);

            Assert(FastReconnectPolicy.TokensMatch(tokenA, FastReconnectPolicy.BuildWorldToken(worldA, 41)),
                "matching world tokens rejected");
            Assert(!FastReconnectPolicy.TokensMatch(tokenA, FastReconnectPolicy.BuildWorldToken(worldB, 41)),
                "different world guids matched");
            Assert(!FastReconnectPolicy.TokensMatch(tokenA, FastReconnectPolicy.BuildWorldToken(worldA, 42)),
                "different game versions matched");
            Assert(!FastReconnectPolicy.TokensMatch(tokenA, ""), "empty host token matched");

            var hostLan = new JoinTarget(JoinTransport.Lan, "Host.Example", 7777, "Guest");
            var sameLan = new JoinTarget(JoinTransport.Lan, "host.example", 7777, "OtherName");
            var diffPort = new JoinTarget(JoinTransport.Lan, "host.example", 7778, "Guest");
            var hostSteam = new JoinTarget(JoinTransport.Steam, "76561198000000042", 0, "Guest", "Skipper");
            var sameSteam = new JoinTarget(JoinTransport.Steam, "76561198000000042", 0, "Guest");

            Assert(FastReconnectPolicy.MaxOfflineSeconds == 300.0, "unexpected MaxOfflineSeconds");
            Assert(FastReconnectPolicy.DedicatedTemplateMatches("AB1234", "ab1234") &&
                !FastReconnectPolicy.DedicatedTemplateMatches("ab1234", "abcd") &&
                !FastReconnectPolicy.DedicatedTemplateMatches("", ""),
                "dedicated reconnect must require the same non-empty template hash");
            Assert(FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                playing: true, currentlyLoading: false, leavingWorld: false, waitingForOwnSave: false,
                inHostWorldCopy: true, discardLoadedWorld: false, hasSharedPrefabProblem: false,
                restartPending: false, elapsedOfflineSec: 0.0), "valid 0 s LAN fast reconnect rejected");
            Assert(FastReconnectPolicy.CanAttemptFastReconnect(sameSteam, hostSteam, tokenA,
                playing: true, currentlyLoading: false, leavingWorld: false, waitingForOwnSave: false,
                inHostWorldCopy: true, discardLoadedWorld: false, hasSharedPrefabProblem: false,
                restartPending: false, elapsedOfflineSec: 300.0), "valid 300 s Steam boundary fast reconnect rejected");

            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, 300.001), "expired >300 s window allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, -0.1), "negative offline window allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, double.NaN), "NaN offline window allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, double.PositiveInfinity), "+Infinity offline window allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(diffPort, hostLan, tokenA,
                true, false, false, false, true, false, false, false, 5.0), "mismatched host allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, "",
                true, false, false, false, true, false, false, false, 5.0), "empty token allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                false, false, false, false, true, false, false, false, 5.0), "not playing allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, true, false, false, true, false, false, false, 5.0), "currentlyLoading allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, true, false, true, false, false, false, 5.0), "leavingWorld allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, true, true, false, false, false, 5.0), "waitingForOwnSave allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, false, false, false, false, 5.0), "solo world (!inHostWorldCopy) allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, true, false, false, 5.0), "discardLoadedWorld allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, true, false, 5.0), "hasSharedPrefabProblem allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, true, 5.0), "restartPending allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, 5.0, recovering: true), "recovering allowed");
        });

        test("Classic guest snapshots redact private reputation from disk bytes before transfer",
            () => withRuntime(VerifyClassicGuestSnapshot));
        test("fast in-place reconnect host, fallback, handshake, and reconciliation paths are wired", VerifyFastReconnectWiring);
        test("WorldPortCatalog resolves 32 ports, ships/houses, 50% sell refund, and compass LocationHint",
            () => VerifyWorldPortCatalog(findRepoRoot(), resolveGameRootDir(findRepoRoot())));
    }

    private static void VerifyClassicGuestSnapshot(Assembly plugin)
    {
        const string key = "SailwindCoop.LiveHostSession";
        const string privateKey = "SailwindCoop.EO.FeeReputation.Steam.76561234567890123";
        const string cartReceipt = "SailwindCoop.ClassicCarrier.v1.11223344556677889900aabbccddeeff.76561234567890123.latest";
        const string rentalReceipt = "SailwindCoop.EoRental1.0110000100001234.11223344556677889900aabbccddeeff";
        var token = Guid.NewGuid();
        var type = plugin.GetType("SailwindCoop.Sync.SaveTransferSync", true);
        var stamp = type.GetMethod("StampLiveSessionToken", BindingFlags.Static | BindingFlags.NonPublic);
        var native = Assembly.Load(plugin.GetReferencedAssemblies().Single(refId => refId.Name == "Assembly-CSharp"));
        var save = native.GetType("SaveContainer", true);
        var modData = save.GetField("modData");
        byte[] Sanitize(byte[] data, Guid active) => (byte[])stamp.Invoke(null, new object[] { data, active });
        byte[] Serialize(object value)
        {
            using (var stream = new MemoryStream())
            {
                new BinaryFormatter().Serialize(stream, value);
                return stream.ToArray();
            }
        }
        Dictionary<string, string> Read(byte[] data)
        {
            using (var stream = new MemoryStream(data))
                return (Dictionary<string, string>)modData.GetValue(new BinaryFormatter().Deserialize(stream));
        }
        var disk = FormatterServices.GetUninitializedObject(save);
        modData.SetValue(disk, new Dictionary<string, string>
        {
            [privateKey] = "30,40,50,100",
            [cartReceipt] = "1def0000000000000000000000000000",
            [rentalReceipt] = "private-rental-checkpoint-row",
            [key] = token.ToString("N"),
            ["test.ordinary"] = "untouched",
        });
        byte[] original = Serialize(disk);
        foreach (var active in new[] { Guid.Empty, token })
        {
            var clean = Read(Sanitize(original, active));
            Assert(!clean.ContainsKey(privateKey) && !clean.ContainsKey(cartReceipt) && !clean.ContainsKey(rentalReceipt) &&
                clean["test.ordinary"] == "untouched",
                "actual disk ledger must be stripped even with no token or a matching token");
            Assert(clean.ContainsKey(key) == (active != Guid.Empty), "resume token presence mismatch");
        }
        Assert(Read(original).ContainsKey(privateKey), "source disk bytes were modified");
        modData.SetValue(disk, null);
        byte[] legacy = Serialize(disk);
        Assert(ReferenceEquals(legacy, Sanitize(legacy, Guid.Empty)),
            "valid clean legacy snapshot can be forwarded unchanged only after successful parsing");
        Assert(Read(Sanitize(legacy, token))[key] == token.ToString("N"),
            "legacy snapshot did not get live-session token");
        foreach (byte[] invalid in new[] { Array.Empty<byte>(), new byte[] { 1, 2, 3 }, Serialize("not a SaveContainer") })
        {
            bool refused = false;
            try { Sanitize(invalid, Guid.Empty); }
            catch (TargetInvocationException error) when (error.InnerException is SerializationException ||
                    error.InnerException is InvalidDataException) { refused = true; }
            Assert(refused, "invalid or unparseable disk contents could fall back to raw bytes");
        }
    }

    private static void VerifyFastReconnectWiring()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var coop = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            var transfer = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SaveTransferSync");
            var coopNet = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.CoopNet");
            var peerSession = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.PeerSession");
            var shipyard = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShipyardSync");
            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var dicePatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.DiceSavePatches");
            var houseDoors = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.HouseDoorSync");
            var forage = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ForageSync");
            var shop = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShopSync");
            var avatarSender = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.AvatarSnapshotSender");
            var shattered = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShatteredSeasCompat");
            var originCatchUp = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.OriginCatchUp");
            var windTotem = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.WindTotemSync");
            var charts = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ChartSync");
            var sleep = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SleepSync");
            var sleepPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SleepPatches");
            var anchor = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.AnchorSync");
            var bilge = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BilgePumpSync");
            var forageSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ForageSync");
            var controls = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ControlsSync");
            var mooring = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MooringSync");
            var interactions = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.InteractionSync");
            var gameMenuPause = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.GameMenuPause");
            var recoveryPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.RecoveryPatches");
            var missions = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MissionSync");
            var vittles = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.VittlesCompat");
            var clothesline = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ClotheslineCompat");
            var economyCompat = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.EconomyOverhaulCompat");
            var nandCompat = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.NandCommandCompat");
            var diceInput = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DiceTableInput");
            var itemCatch = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemCatchSync");

            // Host fast-resume: HandleHostProceed tries TryFastResumePeer first, sends FastResumeRejectRawSentinel
            // immediately if the peer supplied a mismatched token, and only falls through to StreamSaveToClient otherwise.
            var hostProceed = Method(coop, "HandleHostProceed");
            var tryFast = Method(coop, "TryFastResumePeer");
            var sendFast = Method(transfer, "SendFastResumeTo");
            var sendReject = Method(transfer, "SendFastResumeRejectTo");
            Assert(CalledBefore(hostProceed, "TryFastResumePeer", "StreamSaveToClient") &&
                Calls(hostProceed, "TryGetPeerWorldId") && Calls(hostProceed, "SendFastResumeRejectTo"),
                "HandleHostProceed must try TryFastResumePeer, reject stale client tokens via SendFastResumeRejectTo, else stream save");
            Assert(Calls(tryFast, "TryGetPeerWorldId") && Calls(tryFast, "EnsureHostLiveSessionGuid") &&
                Calls(tryFast, "TryPrepareWorldCompatibility") && Calls(tryFast, "SendFastResumeTo"),
                "TryFastResumePeer missing world token verification or SendFastResumeTo");
            Assert(!Calls(tryFast, "Hold") && !Calls(tryFast, "SaveGame") && !Calls(tryFast, "StreamSaveToClient"),
                "TryFastResumePeer must not pause world, run SaveGame, or start StreamSaveToClient");
            Assert(!Calls(sendFast, "Hold") && !Calls(sendFast, "SaveGame") &&
                !Calls(sendReject, "Hold") && !Calls(sendReject, "SaveGame"),
                "SendFastResumeTo and SendFastResumeRejectTo must not pause world or call SaveGame");
            Assert(sendFast.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                m.DeclaringType.Name == "SaveSnapshotBeginMsg" && m.Name == ".ctor") &&
                sendReject.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                m.DeclaringType.Name == "SaveSnapshotBeginMsg" && m.Name == ".ctor"),
                "SendFastResumeTo and SendFastResumeRejectTo must send SaveSnapshotBeginMsg");

            // Host stamps ephemeral SailwindCoop.LiveHostSession GUID on start, initial save stream (even unforced),
            // and rotates/clears it on world change and teardown.
            Assert(!Calls(Method(coop, "StartHostSession"), "EnsureHostLiveSessionGuid"),
                "retired host entry must not create a peer session");
            Assert(AllMethods(coop).Any(m => m.HasBody && Calls(m, "ReadHostSaveBytes") && Calls(m, "EnsureHostLiveSessionGuid")),
                "StreamSaveToClientInner must capture live host session GUID before reading save bytes");
            Assert(AllMethods(coop).Any(m => m.HasBody && Calls(m, "StampLiveSessionToken") && Calls(m, "Pack")),
                "StreamSaveToClientInner background task must call StampLiveSessionToken before Pack");
            Assert(Calls(Method(coop, "ReloadGameScenes"), "NotifyWorldChanging") &&
                Calls(Method(coop, "TeardownSession"), "NotifyWorldChanging") &&
                AllMethods(dicePatches).Any(m => m.HasBody && Calls(m, "NotifyWorldChanging")),
                "World load, new game, ReloadGameScenes, and TeardownSession must invalidate ephemeral live host session GUID");

            // Client fallback: TriggerFastReconnectFallback notifies host before Raise -> ExecuteFastReconnectFallback -> BeginWorldJoin.
            var onBegin = Method(transfer, "OnBegin");
            var handleFast = Method(transfer, "HandleFastResumeBegin");
            var fallback = Method(transfer, "TriggerFastReconnectFallback");
            var execFallback = Method(coop, "ExecuteFastReconnectFallback");
            Assert(Calls(onBegin, "HandleFastResumeBegin") && Calls(onBegin, "TriggerFastReconnectFallback"),
                "SaveTransferSync.OnBegin must route fast-resume sentinel and fallback");
            Assert(handleFast.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "CanCompleteFastResume") &&
                Calls(Method(coop, "CanFastReconnectTo"), "CanAttemptFastReconnect") &&
                Method(coop, "CanFastReconnectTo").Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_R8 && i.Operand is double d && double.IsPositiveInfinity(d)),
                "HandleFastResumeBegin must re-check CanCompleteFastResume and CanFastReconnectTo must fail closed when offline clock is unset");
            Assert(CalledBefore(fallback, "NotifyHostLoaded", "Invoke"),
                "TriggerFastReconnectFallback must call NotifyHostLoaded(false) before firing fallback");
            Assert(Calls(Method(transfer, "NotifyHostLoaded"), "Broadcast") &&
                Method(transfer, "NotifyHostLoaded").Body.Instructions.Any(i => i.Operand is MethodReference m &&
                    m.DeclaringType.Name == "ClientWorldLoadedMsg" && m.Name == ".ctor"),
                "NotifyHostLoaded must broadcast ClientWorldLoadedMsg");
            Assert(Calls(execFallback, "TeardownSession") && Calls(execFallback, "BeginWorldJoin") &&
                Calls(Method(coop, "BeginWorldJoin"), "LeaveWorld"),
                "ExecuteFastReconnectFallback must tear down socket and enter BeginWorldJoin -> LeaveWorld");
            Assert(Method(coop, "TeardownSession").Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld &&
                i.Operand is FieldReference f && f.Name == "_clientCoopWorldLoaded"),
                "TeardownSession must clear _clientCoopWorldLoaded");
            Assert(Calls(Method(coop, "RequestWorldJoin"), "CanFastReconnectTo") &&
                Calls(Method(coop, "StartReconnectAttempt"), "CanFastReconnectTo"),
                "Both manual RequestWorldJoin and StartReconnectAttempt must gate on CanFastReconnectTo");

            // Handshake safety: host WorldIdProvider never returns a token (Role.Client gated); ValidateHello checks WorldIdProvider;
            // HandleHello saves ClientWorldId on PeerSession.
            Assert(peerSession.Fields.Any(f => f.Name == "ClientWorldId"),
                "PeerSession missing ClientWorldId field");
            var validateHello = Method(coopNet, "ValidateHello");
            var handleHello = Method(coopNet, "HandleHello");
            Assert(Calls(validateHello, "Invoke") &&
                validateHello.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "WorldIdProvider"),
                "CoopNet.ValidateHello lost WorldIdProvider check");
            Assert(handleHello.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "ClientWorldId"),
                "CoopNet.HandleHello must store PeerSession.ClientWorldId");
            var awakeWorldIdLambda = AllMethods(coop).Where(m => m.HasBody &&
                m.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_fastReconnectInFlight")).ToArray();
            Assert(awakeWorldIdLambda.Any(m => Calls(m, "get_Role")),
                "CoopBehaviour WorldIdProvider delegate must restrict client token sending strictly to Role.Client");

            // State, interaction & world-baseline reconciliation wiring.
            var handleFastInst = handleFast.Body.Instructions.ToList();
            int completedIdx = handleFastInst.FindIndex(i => i.Operand is FieldReference f && f.Name == "OnFastResumeCompleted");
            int prepIdx = handleFastInst.FindIndex(i => i.Operand is MethodReference m && m.Name == "PrepareInPlaceRejoin");
            Assert(completedIdx >= 0 && prepIdx > completedIdx && Calls(handleFast, "NotifyHostLoaded"),
                "HandleFastResumeBegin must invoke OnFastResumeCompleted before PrepareInPlaceRejoin and NotifyHostLoaded");

            var sessionGateway = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SessionGateway");
            var send = Method(sessionGateway, "Send");
            Assert(sessionGateway.Methods.All(m => m.Parameters.All(p => p.ParameterType.Name != "CoopNet") &&
                (!m.HasBody || !m.Body.Instructions.Any(i => i.Operand is MethodReference call &&
                    (call.DeclaringType.Name == "CoopNet" || call.DeclaringType.Name == "NetPeer" && call.Name == "Send")))),
                "WorldServer gateway must never route through CoopNet or send directly to a peer");
            Assert(Calls(Method(sessionGateway, "IsAwaitingWorldSync"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(sessionGateway, "IsGameplayConnected"), "IsAwaitingWorldSync") &&
                Calls(Method(sessionGateway, "IsBubbleMember"), "get_HasBubbleAssignment") &&
                Calls(Method(sessionGateway, "DrivesRemoteBoat"), "get_HasBubbleAssignment") &&
                Calls(Method(sessionGateway, "CanReceiveModState"), "get_IsDedicatedCatchingUp") &&
                Calls(send, "IsGameplayConnected") &&
                Calls(Method(sessionGateway, "IsGameplayConnected"), "get_IsDedicatedPlaying") &&
                Calls(Method(sessionGateway, "IsGameplayConnected"), "get_IsConnected") && send.Body.Instructions.Any(i => i.Operand is MethodReference target &&
                    target.DeclaringType.Name == "DedicatedClientSession" && target.Name == "Send") &&
                Calls(Method(sessionGateway, "RelayBubble"), "BlockHandoverItemMessage") &&
                Calls(Method(sessionGateway, "RelayBubble"), "get_CurrentEnvelopeSenderNetId"),
                "Gameplay sends need Playing, assigned authority and relay handover protection");

            Assert(Calls(Method(coop, "get_PlayingCoop"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(coop, "Update"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(coop, "FixedUpdate"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(coop, "OnGameMessage"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(avatarSender, "LateUpdate"), "get_ClientAwaitingWorldSync") &&
                GatesAwaitingWorldSync(Method(items, "get_IsClientSession")) &&
                items.Methods.Where(m => m.Name == "RefreshItems" && m.HasBody).Any(m => Calls(m, "get_ClientAwaitingWorldSync")),
                "ClientAwaitingWorldSync must gate pre-resume gameplay sync across runtime and ItemSync");
            var request = Method(items, "OnItemRequest");
            var legacyPeer = Method(items, "LegacyPeerCanExchange");
            var instructions = request.Body.Instructions;
            var gate = instructions.Single(i => i.Operand is MethodReference call && call.Name == "LegacyPeerCanExchange");
            var apply = instructions.Single(i => i.Operand is MethodReference call && call.Name == "ApplyAcceptedItemRequest");
            var playingGate = instructions.Last(i => i.Offset < gate.Offset &&
                i.Operand is MethodReference call && call.Name == "get_IsDedicatedPlaying");
            var legacyTransport = legacyPeer.Body.Instructions.Single(i =>
                i.Operand is MethodReference call && call.Name == "get_LegacyTransport");
            var transportBranch = legacyTransport.Next?.Next;
            Assert(HandoffProductionTests.HasWorldServerLegacyItemFence(items) &&
                transportBranch != null && (transportBranch.OpCode.Code == Code.Brtrue ||
                    transportBranch.OpCode.Code == Code.Brtrue_S) &&
                transportBranch.Next?.OpCode == OpCodes.Pop &&
                transportBranch.Next.Next?.OpCode == OpCodes.Ldc_I4_0 &&
                transportBranch.Next.Next.Next?.OpCode == OpCodes.Ret &&
                transportBranch.Operand is Instruction admitted &&
                admitted.Next?.Operand is MethodReference peerGuard && peerGuard.DeclaringType.Name == "CoopNet" &&
                peerGuard.Name == "CanPeerExchangeItems" &&
                gate.Next?.Operand is Instruction write && write.Offset <= apply.Offset &&
                gate.Next.Next?.OpCode == OpCodes.Ret &&
                (gate.Next.OpCode.Code == Code.Brtrue || gate.Next.OpCode.Code == Code.Brtrue_S) &&
                playingGate.Next?.Operand == write &&
                (playingGate.Next.OpCode.Code == Code.Brtrue || playingGate.Next.OpCode.Code == Code.Brtrue_S) &&
                CalledBefore(request, "IsBubbleLeader", "ApplyAcceptedItemRequest") &&
                CalledBefore(request, "SenderNetId", "ApplyAcceptedItemRequest") &&
                CalledBefore(request, "LocalNetId", "ApplyAcceptedItemRequest"),
                "A current WorldServer actor or a verified ready Classic peer must be admitted before host mutation");
            Assert(Method(coop, "CancelReconnect").Body.Instructions.Any(i =>
                i.Operand is FieldReference f && f.Name == "_fastReconnectFallbackPending"),
                "CancelReconnect must handle pending fast-reconnect fallback");

            var clearItems = Method(items, "Clear");
            var recordShared = Method(items, "RecordHostSharedId");
            Assert(Calls(clearItems, "PreserveHostIdsForOfflineRejoin") && !Calls(clearItems, "get_Role") &&
                recordShared.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_hostIds") &&
                recordShared.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_lastKnownSharedIds"),
                "ItemSync.Clear and RecordHostSharedId must preserve runtime shared IDs unconditionally across Net.Stop");

            var prepRejoin = Method(items, "PrepareInPlaceRejoin");
            var releaseHands = Method(items, "ReleaseClientHandsAndControlsForRejoin");
            var reassignBelt = Method(items, "ReassignBeltIdsAndReconcileShared");
            Assert(Calls(prepRejoin, "PreserveHostIdsForOfflineRejoin") &&
                Calls(prepRejoin, "ReleaseClientHandsAndControlsForRejoin") &&
                Calls(prepRejoin, "ReassignBeltIdsAndReconcileShared") &&
                Calls(releaseHands, "FindObjectsOfType") &&
                AllMethods(items).Any(m => m.HasBody && Calls(m, "UnStickyClick") && Calls(m, "Unclick") && Calls(m, "OnUnactivate")) &&
                (Calls(reassignBelt, "Broadcast") || Calls(reassignBelt, "Send")),
                "PrepareInPlaceRejoin must preserve host IDs, release held items/controls, and reassign/reconcile belt items");
            Assert(Method(items, "SendManifest").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_tombstones"),
                "ItemSync.SendManifest must replay host _tombstones");
            Assert(Calls(Method(items, "ReleaseUnsharedCollision"), "CollectPersonalBeltIds"),
                "ItemSync.ReleaseUnsharedCollision must exclude personal belt IDs");
            var onGameMessage = Method(coop, "OnGameMessage");
            Assert(Calls(onGameMessage, "ResendBoatState") &&
                onGameMessage.Body.Instructions.Any(i => i.Operand is MethodReference m && m.DeclaringType.Name == "HouseDoorSync" && m.Name == "SendBaseline") &&
                onGameMessage.Body.Instructions.Any(i => i.Operand is MethodReference m && m.DeclaringType.Name == "ForageSync" && m.Name == "SendBaseline") &&
                onGameMessage.Body.Instructions.Any(i => i.Operand is MethodReference m && m.DeclaringType.Name == "ShopSync" && m.Name == "SendBaseline"),
                "ClientWorldLoaded must send HouseDoorSync, ForageSync, and ShopSync baselines + ResendBoatState");
            var doorBaseline = Method(houseDoors, "SendBaseline");
            int stOpenIdx = doorBaseline.Body.Instructions.ToList().FindIndex(i =>
                i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f &&
                f.DeclaringType.Name == "HouseDoorMsg" && f.Name == "Open");
            Assert(stOpenIdx > 0 && doorBaseline.Body.Instructions[stOpenIdx - 1].OpCode != OpCodes.Ldc_I4_1 &&
                Calls(Method(forage, "SendBaseline"), "TryGetCooldown") &&
                Calls(Method(shop, "SendBaseline"), "Send"),
                "HouseDoorSync, ForageSync, and ShopSync baselines missing required implementation");
            var shipBaseline = Method(shipyard, "SendBaseline");
            Assert(Calls(shipBaseline, "GetCurrentObjects"),
                "ShipyardSync.SendBaseline must scan SaveLoadManager.GetCurrentObjects() for all PurchasableBoat ownership");
            Assert(Calls(Method(items, "SetSaveBaseline"), "Add") &&
                Method(items, "SetSaveBaseline").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_lastLoadedSaveIdentity"),
                "ItemSync.SetSaveBaseline must persist _lastLoadedSaveIdentity across disconnects");
            Assert(Calls(Method(coop, "ReloadGameScenes"), "ResetLoadedWorldBaseline") &&
                !Calls(Method(coop, "StartHostSession"), "ResetLoadedWorldBaseline"),
                "scene reload must reset the baseline; refused hosting must not touch the loaded world");

            // Pre-resume host/client gameplay isolation & Shattered Seas local-only boat tolerance.
            Assert(Calls(onGameMessage, "CanPeerExchangeItems"),
                "CoopBehaviour.OnGameMessage must gate host gameplay dispatch on CanPeerExchangeItems");
            Assert(coopNet.Fields.Any(f => f.Name == "SuppressClientGameplaySend") &&
                Calls(Method(coopNet, "Broadcast"), "ClientGameplaySendSuppressed") &&
                Calls(Method(coopNet, "SendMod"), "ClientGameplaySendSuppressed") &&
                Calls(Method(coopNet, "SendUnreliableFiltered"), "ClientGameplaySendSuppressed"),
                "the explicit legacy compatibility carrier retains its optional suppression hook");
            var liveClient = plugin.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
            var outboundGate = Method(liveClient, "CanSendScopedMessage");
            Assert(new[] { "Send", "SendWalletTransfer", "SendMarketEnvelope" }.All(name =>
                    Calls(Method(liveClient, name), "CanSendScopedMessage")) &&
                Calls(outboundGate, "AllowedBeforeLive") &&
                Calls(outboundGate, "get_HasPublishedWorldSession") &&
                new[] { "_joinCommitted", "_scopedLiveReceived", "_projectingScopedJoin" }.All(name =>
                    Method(liveClient, "get_HasPublishedWorldSession").Body.Instructions.Any(
                    i => i.Operand is FieldReference f && f.Name == name)) &&
                !Method(coop, "Awake").Body.Instructions.Any(i =>
                    i.Operand is FieldReference f && f.Name == "SuppressClientGameplaySend"),
                "the actual Dedicated transport must fence gameplay sends until the verified live grant, not depend on Classic");
            Assert(Calls(Method(items, "NotifyPickup"), "get_IsConnectedSession") &&
                Calls(Method(items, "NotifyDrop"), "get_IsConnectedSession") &&
                Calls(Method(items, "OnLocalInventory"), "get_IsConnectedSession") &&
                Calls(Method(items, "ForwardUnseal"), "get_IsClientSession") &&
                Calls(Method(items, "NotifyClientAuthored"), "get_IsClientSession") &&
                Calls(Method(items, "get_IsSessionActive"), "get_IsConnectedSession") &&
                Calls(Method(originCatchUp, "IsClient"), "get_PlayingCoop"),
                "ItemSync Harmony hooks and OriginCatchUp must gate client execution on IsClientSession / PlayingCoop");
            Assert(Calls(Method(shattered, "LiveWorldBoatProblem"), "LocalWorldUsesBoat") &&
                Method(shattered, "LocalWorldUsesBoat").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "extraSetting") &&
                Calls(handleFast, "InvalidateLoadedHostWorld") &&
                Calls(handleFast, "TriggerFastReconnectFallback"),
                "ShatteredSeasCompat.LiveWorldBoatProblem must allow unused local-only dock boats and HandleFastResumeBegin must fallback/invalidate on divergence or rejection");
            Assert(Calls(Method(items, "ForwardUnseal"), "get_Role") &&
                Calls(Method(items, "ForwardUnseal"), "get_IsClientSession"),
                "ForwardUnseal must allow vanilla only for non-Client roles and hold unseals while awaiting world sync");
            Assert(Calls(Method(items, "DestroyClientEntry"), "DetachFromContainersBeforeDestroy") &&
                Calls(Method(items, "DetachFromContainersBeforeDestroy"), "RefreshCrateWindow") &&
                Calls(Method(items, "ApplyScalarState"), "HideInventory"),
                "DestroyClientEntry must detach items from CrateInventory/CargoCarrier and ApplyScalarState must refresh resealed crates");
            Assert(Calls(Method(windTotem, "RemoteOrb"), "get_IsConnectedSession") &&
                Calls(Method(windTotem, "NotifyOrb"), "get_IsConnectedSession") &&
                GatesAwaitingWorldSync(Method(windTotem, "get_IsConnectedSession")) &&
                Calls(Method(charts, "Prepare"), "get_IsConnectedSession") &&
                Calls(Method(charts, "NotifyChanged"), "get_IsConnectedSession") &&
                GatesAwaitingWorldSync(Method(charts, "get_IsConnectedSession")),
                "WindTotemSync/OrbCarrySync and ChartSync must gate pre-resume hooks on !ClientAwaitingWorldSync");
            var detach = Method(items, "DetachFromContainersBeforeDestroy");
            var releaseHeld = Method(items, "ReleaseHeldFromPointer");
            Assert(Calls(detach, "HideUI") &&
                Calls(detach, "HideInventory") &&
                Calls(detach, "SetParent") &&
                Calls(detach, "ChangePage") &&
                Calls(detach, "ReleaseHeldFromPointer") &&
                CalledBefore(releaseHeld, "OnDrop", "DropItem"),
                "DetachFromContainersBeforeDestroy must clean up containers/UIs and call OnDrop before DropItem");
            Assert(Calls(Method(coop, "HandleFastResumeCompleted"), "EndSoloSleepForRejoin") &&
                GatesAwaitingWorldSync(Method(sleep, "get_Connected")) &&
                Calls(Method(sleepPatches, "PreWakeUp"), "get_OwnsSleep"),
                "SleepSync and SleepPatches must allow vanilla solo wake-up and clean solo sleep on fast resume");
            Assert(GatesAwaitingWorldSync(Method(anchor, "get_Connected")) &&
                GatesAwaitingWorldSync(Method(bilge, "get_Ready")) &&
                GatesAwaitingWorldSync(Method(houseDoors, "get_Connected")) &&
                GatesAwaitingWorldSync(Method(forageSync, "get_Active")) &&
                GatesAwaitingWorldSync(Method(controls, "NotifyWheelInput")) &&
                GatesAwaitingWorldSync(Method(controls, "NotifyLocalWinchChanged")) &&
                GatesAwaitingWorldSync(Method(mooring, "NotifyLocal")) &&
                GatesAwaitingWorldSync(Method(interactions, "NotifyLocalInteract")) &&
                Calls(Method(windTotem, "Clear"), "ResetWindInputStream") &&
                Calls(Method(windTotem, "ResetWindInputStream"), "Reset"),
                "Gameplay Harmony hooks must stay gated during ClientAwaitingWorldSync and WindTotemSync.Clear must reset stream");
            Assert(Calls(Method(gameMenuPause, "get_InSession"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(coop, "HandleFastResumeCompleted"), "HandOffToSession"),
                "GameMenuPause must hand off Escape-menu clock ownership on fast resume");
            Assert(Method(sleep, "EndSoloSleepForRejoin").Body.Instructions.Count(i =>
                i.Operand is MethodReference m && m.Name == "StopAllCoroutines") >= 2,
                "EndSoloSleepForRejoin must stop Sleep.WakeUp's slow Blackout coroutine after waking");
            Assert(Calls(detach, "DisconnectHangable") &&
                Calls(detach, "RemoveJoint") &&
                Calls(detach, "TakeOutOfCooker"),
                "DetachFromContainersBeforeDestroy must disconnect HangableItem / ShipItemLampHook joints and StoveCookTrigger occupants");
            Assert(Calls(Method(recoveryPatches, "get_Client"), "get_IsDedicatedPlaying") &&
                GatesAwaitingWorldSync(Method(missions, "get_IsConnectedClient")) &&
                GatesAwaitingWorldSync(Method(interactions, "ShouldBlockLocally")) &&
                GatesAwaitingWorldSync(Method(vittles, "get_Guest")) &&
                GatesAwaitingWorldSync(Method(clothesline, "get_Guest")) &&
                GatesAwaitingWorldSync(Method(economyCompat, "get_IsClient")) &&
                GatesAwaitingWorldSync(Method(nandCompat, "BeforeSharedCommand")),
                "Remaining recovery, mission, interaction, and mod-compat client guards must check !ClientAwaitingWorldSync");
            var endSoloSleep = Method(sleep, "EndSoloSleepForRejoin");
            Assert(endSoloSleep.Body.Instructions.Count(i =>
                i.Operand is MethodReference m && m.Name == "StopAllCoroutines") >= 3 &&
                endSoloSleep.Body.Instructions.Any(i => i.Operand is FieldReference f &&
                    f.DeclaringType.Name == "Blackout" && f.Name == "currentAlpha"),
                "EndSoloSleepForRejoin must clear lingering WakeUp fade coroutines even when sleep flags already cleared");
            Assert(Calls(Method(coop, "EmoteWheelAllowed"), "get_PlayingCoop") &&
                diceInput.Methods.Where(m => m.Name == "Handle" && m.HasBody).Any(m => Calls(m, "get_PlayingCoop") && Calls(m, "Clear")) &&
                itemCatch.Methods.Where(m => m.Name == "CanCatchNow" && m.HasBody).Any(m => Calls(m, "get_PlayingCoop")),
                "EmoteWheelAllowed, DiceTableInput.Handle, and ItemCatchSync.CanCatchNow must gate on PlayingCoop");

            var coopStatus = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.CoopStatus");
            var furst = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.FurstMateCompat");
            var modSyncType = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ModSync");
            var savePatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SavePatches");
            var transferType = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SaveTransferSync");
            var prefabRegistry = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SharedPrefabRegistry");
            var shopPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShopPatches");
            var shipSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShipyardSync");
            var paintings = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.CustomPaintingsCompat");
            var coopStatusInSession = Method(coopStatus, "get_InSession");
            Assert(Calls(coopStatusInSession, "get_ClientAwaitingWorldSync") &&
                !Calls(coopStatusInSession, "get_PendingJoinLeavesHostCopy"),
                "CoopStatus.InSession must gate on !ClientAwaitingWorldSync without PendingJoinLeavesHostCopy bypass");
            Assert(Calls(Method(furst, "get_Guest"), "get_PlayingCoop") &&
                Calls(Method(furst, "GuestSkipPrefix"), "get_GuestWorld") &&
                Calls(Method(furst, "get_GuestWorld"), "get_LoadingHostWorld"),
                "FurstMateCompat.Guest must gate on PlayingCoop while GuestSkipPrefix suppresses host-world loads via GuestWorld");
            Assert(Calls(Method(modSyncType, "get_VerifiedIdenticalMods"), "AreModListsIdentical"),
                "ModSync.VerifiedIdenticalMods must use ModCatalog.AreModListsIdentical");
            var preSaveInst = Method(savePatches, "PreSaveGame").Body.Instructions.ToList();
            int guestConnIdx = preSaveInst.FindIndex(i => i.Operand is MethodReference m && m.Name == "GuestConnected");
            int playingIdx = preSaveInst.FindIndex(i => i.Operand is FieldReference f && f.DeclaringType.Name == "GameState" && f.Name == "playing");
            int saveProfileIdx = preSaveInst.FindIndex(i => i.Operand is MethodReference m && m.Name == "SaveFromGame");
            Assert(guestConnIdx >= 0 && playingIdx > guestConnIdx && saveProfileIdx > playingIdx &&
                Calls(Method(savePatches, "GuestConnected"), "get_PendingJoinLeavesHostCopy"),
                "SavePatches.PreSaveGame must protect unpromoted host-world copies and guard SaveFromGame on GameState.playing");
            Assert(Method(shipSync, "SendBaseline").Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld &&
                    i.Operand is FieldReference f && f.Name == "_ownershipPrimed"),
                "ShipyardSync.SendBaseline must set _ownershipPrimed after scanning boat ownership");
            Assert(Calls(Method(transferType, "ValidateLiveWorldCompatibility"), "get_VerifiedIdenticalMods") &&
                Calls(Method(transferType, "TryApplyVerifiedWorld"), "get_VerifiedIdenticalMods") &&
                Calls(Method(prefabRegistry, "LiveWorldItemProblem"), "CatalogProblem"),
                "SaveTransferSync and SharedPrefabRegistry must enforce exact catalog parity when mod sets match");
            Assert(Calls(Method(shopPatches, "FinishBuy"), "CanAuthorSharedPrefab") &&
                Calls(Method(missions, "RequestAccept"), "CanAuthorSharedPrefab"),
                "ShopPatches.FinishBuy and MissionSync.RequestAccept must guard against unauthorable guest-only prefabs");

            var updateInst = Method(coop, "Update").Body.Instructions.ToList();
            int awaitingIdx = updateInst.FindIndex(i => i.Operand is MethodReference m && m.Name == "get_ClientAwaitingWorldSync");
            int timeScaleIdx = awaitingIdx >= 0
                ? updateInst.FindIndex(awaitingIdx + 1, i => i.Operand is MethodReference m && m.Name == "get_timeScale")
                : -1;
            int preSyncAllowIdx = awaitingIdx >= 0 && timeScaleIdx > awaitingIdx
                ? updateInst.FindIndex(awaitingIdx + 1, timeScaleIdx - awaitingIdx - 1,
                    i => i.Operand is MethodReference m && m.Name == "AllowVoiceKeybinds")
                : -1;
            int preSyncPreviewIdx = preSyncAllowIdx >= 0
                ? updateInst.FindIndex(preSyncAllowIdx + 1, timeScaleIdx - preSyncAllowIdx - 1,
                    i => i.Operand is MethodReference m && m.Name == "TickIdlePreview")
                : -1;
            Assert(updateInst.Count(i => i.Operand is MethodReference m && m.Name == "TickIdlePreview") >= 3 &&
                preSyncPreviewIdx > preSyncAllowIdx,
                "CoopBehaviour.Update pre-sync ClientAwaitingWorldSync branch must call Voice.TickIdlePreview(AllowVoiceKeybinds())");

            Assert(Calls(Method(paintings, "get_CanReceive"), "get_Active") &&
                Calls(Method(paintings, "OnImageRequest"), "IsHostPeer") &&
                Calls(Method(paintings, "OnImageChunk"), "IsHostPeer") &&
                Method(paintings, "ClearRemoteActor").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "SourceNetId"),
                "CustomPaintingsCompat must gate CanReceive on Active, verify host peer, and clear stale SourceNetId references");

            var paintingSendSites = new[] { Method(paintings, "TickTransfers"), Method(paintings, "RequestImageFromPeer") };
            Assert(paintingSendSites.All(m =>
                {
                    var inst = m.Body.Instructions.ToList();
                    int hostIdx = inst.FindIndex(i => i.Operand is MethodReference r && r.Name == "get_Host");
                    int peerExtSendIdx = inst.FindIndex(i => i.Operand is MethodReference r &&
                        r.DeclaringType.Name == "PeerExt" && r.Name == "Send");
                    return Calls(m, "SendMod") && hostIdx >= 0 && peerExtSendIdx > hostIdx;
                }),
                "CustomPaintingsCompat client transfers and requests must guard PeerExt.Send on Host and route clients via Net.SendMod");

            var dedicated = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DedicatedClientSession");
            var cloneMgr = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.DynamicBoatCloneManager");
            var needsFps = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.NeedsFrameRatePatches");
            var handleMsg = Method(dedicated, "HandleMessage");
            var handleHelloAck = Method(dedicated, "HandleHelloExtAck");
            var handleBootstrapEnd = Method(dedicated, "HandleJoinBootstrapEnd");
            Assert(dedicated.Methods.Any(m => m.Name == "ArmInPlaceReconnect") &&
                dedicated.Methods.Any(m => m.Name == "get_InPlaceReconnectMode") &&
                Calls(handleMsg, "HandleHelloExtAck") &&
                Calls(handleMsg, "HandleJoinBootstrapEnd") &&
                Calls(handleBootstrapEnd, "ReconcileClonesInPlace") &&
                Calls(handleHelloAck, "DedicatedTemplateMatches") &&
                Calls(handleBootstrapEnd, "IsOfflineWindowOpen"),
                "DedicatedClientSession missing in-place fast reconnect wiring or ReconcileClonesInPlace");
            Assert(cloneMgr.Methods.Any(m => m.Name == "PruneClonesNotInManifests") &&
                Calls(Method(cloneMgr, "ReconcileClonesInPlace"), "PruneClonesNotInManifests"),
                "DynamicBoatCloneManager missing PruneClonesNotInManifests / ReconcileClonesInPlace");
            Assert(Calls(Method(cloneMgr, "CaptureAllVanillaStockRigsIfNeeded"), "EnsurePrototypeCaptured") &&
                Calls(Method(cloneMgr, "EnsureClone"), "CloneFromPrototype") &&
                Calls(Method(savePatches, "PreLoadGame"), "OnBeforeLoadGame"),
                "DynamicBoatCloneManager must capture pristine prototypes before LoadGame and clone from them");
            Assert(Calls(Method(coop, "StartDedicatedClientSessionCore"), "ArmInPlaceReconnect") &&
                Calls(Method(coop, "PrepareToLeaveWorld"), "RestoreDedicatedSlotState") &&
                coop.Methods.Any(m => m.Name == "HandleDedicatedInPlaceReconnectCompleted"),
                "CoopBehaviour missing Dedicated fast-reconnect arming/completion/slot-restore wiring");
            Assert(Calls(Method(needsFps, "FoodDebtStep"), "NeedsDeltaTime"),
                "NeedsFrameRatePatches.FoodDebtStep must check SleepSync.NeedsDeltaTime() to prevent AFK starvation");
            var detached = Method(coop, "get_DetachedFromDedicatedWorld");
            Assert(Calls(Method(needsFps, "NeedsTickAllowed"), "get_DetachedFromDedicatedWorld") &&
                Calls(detached, "get_IsDedicatedWorldContext") &&
                Calls(detached, "get_IsDedicatedPlaying") &&
                detached.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_loadedDedicatedWorldCopy"),
                "NeedsFrameRatePatches.NeedsTickAllowed must freeze needs in a detached dedicated world copy");
            var debugPanel = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DebugPanel");
            var hostGate = Method(debugPanel, "HostGateFail");
            var itemSyncType = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var notifyDebugSpawn = Method(itemSyncType, "NotifyLocalDebugSpawn");
            Assert(Calls(Method(debugPanel, "SpawnItem"), "HostGateFail") &&
                Calls(Method(debugPanel, "SpawnItem"), "NotifyLocalDebugSpawn") &&
                Calls(hostGate, "get_CanUseDebugTools") &&
                Calls(hostGate, "get_IsDedicatedPlaying") &&
                Calls(notifyDebugSpawn, "get_IsDedicatedPlaying") &&
                Calls(notifyDebugSpawn, "IsBubbleLeader") &&
                Calls(notifyDebugSpawn, "Add"),
                "DebugPanel.SpawnItem must allow dedicated admins regardless of bubble leader and notify ItemSync");
            Assert(Calls(Method(debugPanel, "AdvanceTime"), "SendAdminDebug") &&
                Calls(Method(debugPanel, "ForceStorm"), "SendAdminDebug") &&
                Calls(Method(debugPanel, "TeleportNearestPort"), "RequestAdminTeleport") &&
                Calls(Method(debugPanel, "TeleportToIsland"), "RequestAdminTeleport") &&
                Calls(Method(debugPanel, "TeleportPlayerToPort"), "RequestAdminTeleport") &&
                Calls(Method(debugPanel, "RequestAdminTeleport"), "SendAdminDebug") &&
                Calls(Method(coop, "HandleVesselLifecycleState"), "CompleteAdminTeleport") &&
                Calls(Method(debugPanel, "SendAdminDebug"), "TrySendDedicatedAdminCommand") &&
                Calls(Method(dedicated, "HandleWorldAdminReply"), "ForceStormAtRealPosition"),
                "DebugPanel world admin operations must run through the dedicated server admin channel");

            // Cycle 1 Unity client hardening invariants.
            var gameMenuUi = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.GameMenuUI");
            var envSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.EnvironmentSync");
            Assert(Calls(Method(coop, "get_ClientAwaitingWorldSync"), "get_IsDedicatedActive") &&
                Calls(Method(coop, "get_ClientAwaitingWorldSync"), "get_IsDedicatedPlaying"),
                "ClientAwaitingWorldSync must freeze sync steps while Dedicated session is active and not yet Playing");
            Assert(Calls(handleBootstrapEnd, "ReconcileVanillaVesselsInPlace") &&
                Calls(handleBootstrapEnd, "ApplyBootstrapPlayerInPlace") &&
                Calls(handleBootstrapEnd, "ReconcileDedicatedBootstrapItemsInPlace"),
                "DedicatedClientSession.HandleJoinBootstrapEnd must reconcile vanilla vessels, player needs/wallet/reputation, and items on in-place reconnect");
            Assert(Calls(Method(cloneMgr, "DestroyCloneEntry"), "EvacuateAndDisembarkVessel") &&
                Calls(Method(recoveryPatches, "ForceDisembarkAndPlacePlayer"), "EvacuateAndDisembarkVessel"),
                "Clone destroy and recovery disembark must use shared EvacuateAndDisembarkVessel");
            Assert(Calls(Method(gameMenuUi, "Hosting"), "get_ViewIsBubbleHosting") &&
                Calls(Method(gameMenuUi, "Hosting"), "BuildCrewSubPage"),
                "GameMenuUI.Hosting must expose Crew & Fleet sub-page when ViewIsBubbleHosting is active");
            Assert(Calls(Method(envSync, "OnWorldClockState"), "InvokeSunNewDayHandlers") &&
                Method(envSync, "OnWorldClockState").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_lastWorldClockLogicMs"),
                "EnvironmentSync.OnWorldClockState must track _lastWorldClockLogicMs and invoke Sun.OnNewDay handlers");
            Assert(Calls(Method(sleep, "UpdateLocalInputActivity"), "HasActivePointerControl"),
                "SleepSync.UpdateLocalInputActivity must detect active held GoPointer controls to avoid false AFK");

            // Cycle 2 Unity client hardening invariants.
            var itemSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var envPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MooringCarryPatches");
            var anchorPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.AnchorPatches");
            var refitPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShipyardRefitPatches");
            var farBoats = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.FarBoatRenderer");

            var tryCompleteCatchUp = Method(dedicated, "TryCompleteCatchUp");
            var applyCatchUp = Method(dedicated, "ApplyCatchUpProjection");
            Assert(Calls(tryCompleteCatchUp, "ApplyCatchUpProjection") &&
                !Calls(applyCatchUp, "FlushDeferredDedicatedBeltConsumes") &&
                Calls(tryCompleteCatchUp, "FlushDeferredDedicatedBeltConsumes") &&
                Calls(Method(itemSync, "ReconcileDedicatedBootstrapItemsInPlace"), "SpawnClientItem") &&
                Calls(Method(itemSync, "ReconcileDedicatedBootstrapItemsInPlace"), "BindClientSpawn") &&
                Calls(Method(itemSync, "PrepareInPlaceRejoin"), "SendReadyPing"),
                "Dedicated item in-place reconnect must spawn/update server items and flush deferred belt consumes after Playing");
            Assert(Calls(Method(itemSync, "PrepareInPlaceRejoin"), "get_IsDedicatedActive") &&
                Calls(Method(itemSync, "GetTrackedRevision"), "get_Version"),
                "PrepareInPlaceRejoin must gate SendReadyPing on !IsDedicatedActive and GetTrackedRevision must consider Gate.Version");
            bool EvacuatesWithDropFlag(string wrapper, bool expectDrop)
            {
                var instructions = Method(cloneMgr, wrapper).Body.Instructions.ToList();
                int call = instructions.FindIndex(i => i.Operand is MethodReference m && m.Name == "EvacuateVesselCore");
                return call > 0 && instructions[call - 1].OpCode.Code == (expectDrop ? Code.Ldc_I4_1 : Code.Ldc_I4_0);
            }
            Assert(Calls(Method(cloneMgr, "EnsureVesselFromManifest"), "ApplyVesselAppearanceAndDamage") &&
                Calls(Method(cloneMgr, "ReconcileVanillaVesselsInPlace"), "ApplyVesselAppearanceAndDamage") &&
                Calls(Method(cloneMgr, "ReconcileVanillaVesselsInPlace"), "UnownAndResetVanillaVessel") &&
                EvacuatesWithDropFlag("EvacuateAndDisembarkVessel", expectDrop: true) &&
                EvacuatesWithDropFlag("ProjectNativeRescueShore", expectDrop: false) &&
                Calls(Method(cloneMgr, "EvacuateVesselCore"), "DropHeldItemsForVessel") &&
                Calls(Method(cloneMgr, "EvacuateVesselCore"), "StandUp"),
                "Legacy evacuation still drops held items; only confirmed native shore recovery retains them. Both share safe disembark and StandUp.");
            var onClock = Method(envSync, "OnWorldClockState");
            int setGlobalIdx = -1;
            int newDayIdx = -1;
            for (int idx = 0; idx < onClock.Body.Instructions.Count; idx++)
            {
                var instr = onClock.Body.Instructions[idx];
                if (setGlobalIdx < 0 && instr.OpCode.Code == Code.Stfld &&
                    instr.Operand is FieldReference gf && gf.Name == "globalTime")
                    setGlobalIdx = idx;
                if (instr.Operand is MethodReference mr && mr.Name == "NewDaySheets")
                    newDayIdx = idx;
            }
            Assert(setGlobalIdx >= 0 && newDayIdx > setGlobalIdx,
                "EnvironmentSync.OnWorldClockState must update Sun.sun.globalTime before firing DayLogs.NewDaySheets");
            Assert(Calls(Method(envPatches, "PrePickup"), "Prefix") &&
                Calls(Method(envPatches, "PreDockItemClick"), "Prefix") &&
                Calls(Method(envPatches, "PreAdjusterAltActivate"), "Prefix") &&
                Calls(Method(anchorPatches, "PrePickup"), "Prefix") &&
                Calls(Method(refitPatches, "PreAdmit"), "Run"),
                "DedicatedBoatAccess Harmony prefixes must execute inside PatchGuard");
            Assert(Calls(Method(farBoats, "Remove"), "Remove") &&
                Method(farBoats, "Remove").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_nextCloneInstantiateRetry"),
                "FarBoatRenderer.Remove must clear _nextCloneInstantiateRetry");

            // Cycle 3 clean-room hardening invariants.
            var bubbleCtrl = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BubbleClientController");
            var synth = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ClientBootstrapSynthesizer");
            var dispatch = coop;
            Assert(Calls(Method(cloneMgr, "EnsureVesselFromManifest"), "Set") &&
                Calls(Method(cloneMgr, "MarkBootstrapApplied"), "Set") &&
                Calls(Method(cloneMgr, "ApplyManifestToVanillaVesselIfLoaded"), "ApplyVesselAppearanceAndDamage") &&
                Calls(Method(bubbleCtrl, "RegisterBootstrapVessels"), "Set") &&
                Calls(Method(bubbleCtrl, "RegisterPrewarmVessels"), "ApplyManifestToVanillaVesselIfLoaded") &&
                Calls(Method(bubbleCtrl, "RegisterPurchasedVessel"), "ApplyManifestToVanillaVesselIfLoaded") &&
                Calls(Method(dispatch, "HandleVesselLifecycleState"), "Set"),
                "Vessel Generation tracking must synchronize BoatGenerationBook.Session on bootstrap, prewarm, cold join, clone reconnect, and vanilla recovery");
            Assert(synth.Methods.Any(m => m.Name == "OnJoinBootstrapEnd" && Calls(m, "SeedBootstrapItemRevisions")) &&
                Calls(Method(bubbleCtrl, "ProcessPendingColdWakeups"), "ReconcileColdWakeupDeckItems") &&
                Calls(Method(itemSync, "OnBubbleAuthorityChanged"), "GetTrackedRevision"),
                "Cold join and cold wake-up must seed bootstrap item revisions and reconcile cached/live DeckItems");
            var reefControls = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ControlsSync");
            Assert(Calls(applyCatchUp, "ApplyBootstrapSailState") &&
                Calls(Method(cloneMgr, "EnsureVesselFromManifest"), "ApplyManifestReefState") &&
                Calls(Method(bubbleCtrl, "ApplyBoatSubsystems"), "ApplyReplicatedRopeLength") &&
                Calls(Method(farBoats, "ApplyCompactSails"), "ApplyReplicatedRopeLength") &&
                Method(reefControls, "ApplyReplicatedRopeLength").Body.Instructions.Any(i =>
                    i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "currentUnroll"),
                "Bootstrap, clone, handover and distant sails must use the shared reef visual update");

            // Post-merge review hardening invariants.
            var moneyHandUi = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.MoneyHandUI");
            var stopCore = Method(dedicated, "StopCore");
            Assert(Calls(Method(dedicated, "Stop"), "StopCore") &&
                Calls(Method(dedicated, "EndLink"), "StopCore") &&
                stopCore.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.DeclaringType.Name == "HouseOwnershipSync" && mr.Name == "Clear"),
                "Both cancellation and connection failure must reach HouseOwnershipSync.Clear(resetScene)");
            var teardownMethod = Method(coop, "TeardownSession");
            Assert(teardownMethod.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.DeclaringType.Name == "RecoveryPatches" && mr.Name == "Cancel"),
                "CoopBehaviour.TeardownSession must call RecoveryPatches.Cancel()");
            Assert(Calls(Method(moneyHandUi, "Update"), "CanHandTransferTo"),
                "MoneyHandUI.Update must gate initiation through WalletSync.CanHandTransferTo");
            Assert(Calls(Method(itemSync, "OnDespawnObject"), "get_IsDedicatedPlaying"),
                "ItemSync.OnDespawnObject must allow direct dedicated despawns on bubble leaders");

            var catchUpInst = tryCompleteCatchUp.Body.Instructions.ToList();
            var projectionInst = applyCatchUp.Body.Instructions.ToList();
            int stateSetIdx = projectionInst.FindIndex(i =>
                (i.Operand is MethodReference mr && mr.Name == "set_State") ||
                (i.Operand is FieldReference fr && fr.Name.IndexOf("<State>", StringComparison.Ordinal) >= 0));
            int modFlushIdx = projectionInst.FindIndex(i =>
                i.Operand is FieldReference fr && fr.Name == "_pendingModBaselines");
            int modCompleteIdx = catchUpInst.FindIndex(i =>
                i.Operand is MethodReference mr && mr.Name == "OnDedicatedCatchUpComplete");
            int projectIdx = catchUpInst.FindIndex(i =>
                i.Operand is MethodReference mr && mr.Name == "ApplyCatchUpProjection");
            Assert(stateSetIdx >= 0 && modFlushIdx > stateSetIdx && projectIdx >= 0 && modCompleteIdx > projectIdx,
                "Catch-up must enter Playing for projection, flush pending baselines, then report Mod API completion");

            Assert(Calls(Method(coop, "get_CanSaveActiveClientProfile"), "get_IsDedicatedWorldContext"),
                "CoopBehaviour.CanSaveActiveClientProfile must check IsDedicatedWorldContext");
            Assert(Calls(teardownMethod, "CleanupAbortedRecoveryState"),
                "CoopBehaviour.TeardownSession must call RecoveryPatches.CleanupAbortedRecoveryState when aborting recovery");
            Assert(Calls(Method(coop, "HandleVesselLifecycleState"), "OnDedicatedVesselRegistered") &&
                Calls(Method(coop, "HandleVesselLifecycleState"), "OnDedicatedVesselRemoved"),
                "CoopBehaviour.HandleVesselLifecycleState must notify ModApiRuntime on vessel add and remove");

            // Multi-repo Iteration 1 + Iteration 2 hardening invariants.
            var embeddedHost = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostController");
            var boatContexts = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatContexts`1");
            var anchorSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.AnchorSync");
            var mooringBinder = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatCloneMooringAnchorBinder");
            var handleMessage = Method(dedicated, "HandleMessage");
            Assert(!Calls(handleMessage, "ReconcileAllMooringsAndAnchorsInPlace") &&
                   !Calls(handleBootstrapEnd, "ReconcileAllMooringsAndAnchorsInPlace") &&
                   CalledBefore(applyCatchUp, "set_State", "ReconcileAllMooringsAndAnchorsInPlace"),
                "ReconcileAllMooringsAndAnchorsInPlace must run in catch-up projection after State becomes Playing, never in LoadingBootstrap HandleMessage");
            Assert(Calls(Method(savePatches, "WriteWorld"), "StripDynamicClonesFromSaveContainer") &&
                Calls(Method(savePatches, "WriteWorld"), "CollectRemotePersonalSaveExclusionIds") &&
                Calls(Method(savePatches, "PreSaveGame"), "PrepareEmbeddedBubbleWorldForVanillaSave") &&
                CalledBefore(Method(embeddedHost, "FlushNetworkAndWriteCheckpoint"), "FlushNetworkForCheckpoint", "WriteEmbeddedCheckpoint") &&
                Calls(Method(embeddedHost, "FlushNetworkForCheckpoint"), "ApplyDirectEmbeddedClientFlush") &&
                CalledBefore(Method(embeddedHost, "FlushNetworkForCheckpoint"), "TryCaptureEmbeddedOwnerCheckpoint", "ApplyDirectEmbeddedClientFlush") &&
                !Calls(Method(embeddedHost, "FlushNetworkForCheckpoint"), "GetEmbeddedClientFlushCounters") &&
                !Calls(Method(embeddedHost, "FlushNetworkForCheckpoint"), "FlushToServerNow") &&
                CalledBefore(Method(embeddedHost, "SyncWorldToSaveCore"), "FlushNetworkForCheckpoint", "ExportWorldToSave") &&
                CalledBefore(Method(embeddedHost, "SyncWorldToSaveCore"), "FlushNetworkAndWriteCheckpoint", "ExportWorldToSave") &&
                CalledBefore(Method(embeddedHost, "ExportWorldToSave"), "StageWorldToSave", "Publish") &&
                CalledBefore(Method(embeddedHost, "StageWorldToSave"), "CaptureVanillaExportSnapshot", "StageDatabaseToSave") &&
                Calls(Method(boatContexts, "Refresh"), "get_SetEpoch") &&
                Calls(Method(cloneMgr, "ReconcileAllMooringsAndAnchorsInPlace"), "ReconcileAllInPlace") &&
                Calls(Method(mooringBinder, "ReconcileVesselInPlace"), "ApplyAuthoritativeAnchorState") &&
                Calls(Method(anchorSync, "ApplyAuthoritativeAnchorState"), "IsAnchorStartComplete") &&
                Calls(Method(itemSync, "Tick"), "RetryPendingBootstrapMemberships"),
                "Iteration 1-3 fixes: WriteWorld clone+belt stripping, EmbeddedHost exact owner capture + direct application, BoatContexts SetEpoch, anchor pre-Start guard, and pending bootstrap item retries must be wired");
            Assert(!Calls(Method(itemSync, "ReconcileDedicatedBootstrapItemsInPlace"), "op_Multiply"),
                "ReconcileDedicatedBootstrapItemsInPlace must keep world-space house item rotations without double-multiplying by houseSo.transform.rotation");
            int getStateIdx = catchUpInst.FindIndex(i =>
                i.Operand is MethodReference mr && mr.Name == "get_State");
            Assert(getStateIdx >= 0 && getStateIdx + 1 < projectIdx &&
                   catchUpInst[getStateIdx + 1].OpCode == OpCodes.Ldc_I4_5,
                "TryCompleteCatchUp must require State == DedicatedClientState.WaitingCatchUp (5) before transitioning to Playing");
        }
    }

    private static void VerifyWorldPortCatalog(string repoDir, string isoRoot)
    {
        string pluginPath = ItemReliabilityTests.PluginPath();
        string pluginDir = Path.GetDirectoryName(pluginPath);
        string managedDir = Path.Combine(isoRoot, "Sailwind_Data", "Managed");
        string bepDir = Path.Combine(isoRoot, "BepInEx", "core");
        ResolveEventHandler resolver = (sender, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string dir in new[] { pluginDir, managedDir, bepDir, Path.Combine(repoDir, "libs") })
            {
                string cand = Path.Combine(dir, name);
                if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            }
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            Assembly asm = Assembly.Load(File.ReadAllBytes(pluginPath));
            Type catalogType = asm.GetType("SailwindCoop.WorldServer.WorldPortCatalog", throwOnError: true);
            Array ports = (Array)catalogType.GetField("Ports", BindingFlags.Public | BindingFlags.Static).GetValue(null);
            Assert(ports != null && ports.Length == 32, "Expected 32 canonical ports, found " + (ports?.Length ?? -1));

            MethodInfo tryGetPort = catalogType.GetMethod("TryGetPort", BindingFlags.Public | BindingFlags.Static);
            object[] portArgs = new object[] { 0, null };
            Assert((bool)tryGetPort.Invoke(null, portArgs), "TryGetPort(0) failed");
            Assert((string)portArgs[1].GetType().GetField("Name").GetValue(portArgs[1]) == "Gold Rock City", "Unexpected Port 0 name");

            MethodInfo isHouse = catalogType.GetMethod("IsHouseSceneIndex", BindingFlags.Public | BindingFlags.Static);
            for (ushort h = 201; h <= 206; h++)
                Assert((bool)isHouse.Invoke(null, new object[] { h }), "House scene missing: " + h);
            Assert(!(bool)isHouse.Invoke(null, new object[] { (ushort)200 }) &&
                !(bool)isHouse.Invoke(null, new object[] { (ushort)207 }) &&
                !(bool)isHouse.Invoke(null, new object[] { (ushort)10 }), "Non-house accepted as house");

            MethodInfo isShip = catalogType.GetMethod("IsPurchasableShipSceneIndex", BindingFlags.Public | BindingFlags.Static);
            foreach (ushort shipIdx in new ushort[] { 10, 20, 30, 40, 50, 70, 80, 90, 252 })
                Assert((bool)isShip.Invoke(null, new object[] { shipIdx }), "Purchasable ship missing: " + shipIdx);
            Assert(!(bool)isShip.Invoke(null, new object[] { (ushort)201 }) &&
                !(bool)isShip.Invoke(null, new object[] { (ushort)999 }), "Invalid ship scene accepted");

            MethodInfo sellRefund = catalogType.GetMethod("GetSellRefundGold", BindingFlags.Public | BindingFlags.Static);
            Assert((int)sellRefund.Invoke(null, new object[] { 20, 16000 }) == 8000, "Expected 50% refund for recorded price");
            Assert((int)sellRefund.Invoke(null, new object[] { 20, 0 }) == 37, "Expected 50% fallback catalog refund");

            Assembly unityCore = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase))
                ?? Assembly.Load("UnityEngine.CoreModule");
            Type vec3Type = unityCore.GetType("UnityEngine.Vector3", throwOnError: true);
            MethodInfo locHint = catalogType.GetMethod("FormatLocationHint", BindingFlags.Public | BindingFlags.Static);

            object atGoldRock = Activator.CreateInstance(vec3Type, -43634.7f, 0f, -44085.9f);
            Assert((string)locHint.Invoke(null, new object[] { atGoldRock }) == "at Gold Rock City", "Expected harbor LocationHint");

            object offshoreNorth = Activator.CreateInstance(vec3Type, -43634.7f, 0f, -42085.9f);
            Assert((string)locHint.Invoke(null, new object[] { offshoreNorth }) == "2.0 km N of Gold Rock City",
                "Expected offshore LocationHint '2.0 km N of Gold Rock City', got " + locHint.Invoke(null, new object[] { offshoreNorth }));

            // Cycle 1 JoinBootstrapCodec house crew ownership v3 round-trip via compiled assembly.
            Type codecType = asm.GetType("SailwindCoop.WorldServer.JoinBootstrapCodec", throwOnError: true);
            Type dataType = asm.GetType("SailwindCoop.WorldServer.JoinBootstrapData", throwOnError: true);
            Type playerType = asm.GetType("SailwindCoop.WorldServer.PlayerRecord", throwOnError: true);
            object bs = Activator.CreateInstance(dataType);
            dataType.GetField("WorldId").SetValue(bs, "rt-house-crew");
            object pl = Activator.CreateInstance(playerType);
            playerType.GetField("PlayerId").SetValue(pl, Guid.NewGuid());
            dataType.GetField("Player").SetValue(bs, pl);
            Guid houseCrewA = Guid.NewGuid();
            Guid houseCrewB = Guid.NewGuid();
            dataType.GetField("AllPurchasedHouses").SetValue(bs, new ushort[] { 201, 204 });
            dataType.GetField("AllPurchasedHouseCrewIds").SetValue(bs, new[] { houseCrewA, houseCrewB });
            byte[] encoded = (byte[])codecType.GetMethod("Encode").Invoke(null, new[] { bs });
            object decoded = codecType.GetMethod("Decode").Invoke(null, new object[] { encoded });
            ushort[] decHouses = (ushort[])dataType.GetField("AllPurchasedHouses").GetValue(decoded);
            Guid[] decCrews = (Guid[])dataType.GetField("AllPurchasedHouseCrewIds").GetValue(decoded);
            Assert(decHouses != null && decHouses.Length == 2 && decHouses[0] == 201 && decHouses[1] == 204,
                "AllPurchasedHouses v3 round-trip failed");
            Assert(decCrews != null && decCrews.Length == 2 && decCrews[0] == houseCrewA && decCrews[1] == houseCrewB,
                "AllPurchasedHouseCrewIds v3 round-trip failed");
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
        }
    }

    private static MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
    private static bool Calls(MethodDefinition method, string name) => method.Body.Instructions.Any(i =>
        i.Operand is MethodReference called && called.Name == name);
    private static bool GatesAwaitingWorldSync(MethodDefinition method) =>
        Calls(method, "get_ClientAwaitingWorldSync") ||
        Calls(method, "IsAwaitingWorldSync") ||
        Calls(method, "IsGameplayConnected") ||
        Calls(method, "IsBubbleMember") ||
        Calls(method, "get_IsDedicatedPlaying") ||
        Calls(method, "CanReceiveModState");
    private static IEnumerable<MethodDefinition> AllMethods(TypeDefinition type) =>
        type.Methods.Concat(type.NestedTypes.SelectMany(AllMethods));
    private static bool CalledBefore(MethodDefinition method, string first, string second)
    {
        var calls = method.Body.Instructions.Select(i => i.Operand as MethodReference).ToList();
        int a = calls.FindIndex(c => c?.Name == first);
        return a >= 0 && calls.FindIndex(c => c?.Name == second) > a;
    }
    private static void Assert(bool condition, string reason) { if (!condition) throw new Exception(reason); }
}
