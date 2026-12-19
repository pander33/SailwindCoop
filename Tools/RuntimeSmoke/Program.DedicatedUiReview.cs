using System.Linq;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void TestDedicatedUiReview()
    {
        const ulong FriendId = 76561198000000000UL;
        Assert(SteamJoinLink.TryResolveFriend(true, true, true, FriendId, "game.example", 7777, out var server) &&
            server.Kind == JoinLinkTargetKind.DedicatedServer && server.Host == "game.example" && server.Port == 7777,
            "a compatible friend's Dedicated endpoint must never route through their Steam peer");
        Assert(SteamJoinLink.TryResolveFriend(true, true, true, FriendId, "steam:76561198000000000", 7777, out var relay) &&
            relay.Host == "steam:76561198000000000", "compatible relay endpoint must remain Dedicated");
        Assert(!SteamJoinLink.TryResolveFriend(true, true, false, FriendId, "", 0, out var local) && !local.IsValid,
            "a Classic friend must never be treated as a Dedicated server");
        Assert(!SteamJoinLink.TryResolveFriend(true, false, true, FriendId, "game.example", 7777, out var version) &&
            !version.IsValid, "incompatible Dedicated advertisement must never fall back to Classic");
        Assert(!SteamJoinLink.TryResolveFriend(true, true, true, FriendId, "", 0, out var noAddress) && !noAddress.IsValid &&
            !SteamJoinLink.TryResolveFriend(true, true, true, FriendId, "bad host", 7777, out var invalid) && !invalid.IsValid,
            "Dedicated friend without a verified endpoint must stay disabled");
        Assert(!SteamJoinLink.IsCompatiblePresence("142", SteamJoinLink.Token + " srv:game.example",
            142, 143, out bool hosting, out bool dedicated, out _) && hosting && dedicated,
            "an unavailable Dedicated connect endpoint must not look like a Classic friend");
        Assert(!SteamJoinLink.IsCompatiblePresence("142|SRV:unavailable", SteamJoinLink.Format(FriendId),
            142, 143, out _, out dedicated, out _) && dedicated,
            "a Dedicated tag must not fall through to Classic when its endpoint is malformed");

        WithRuntimeAssembly(asm =>
        {
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            // Exercise the real transport-independent gate, without opening Steam or LAN sockets.
            var netType = asm.GetType("SailwindCoop.Net.CoopNet", true);
            var gateway = asm.GetType("SailwindCoop.Sync.SessionGateway", true);
            var tunnel = netType.GetField("_tunnel", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (bool steam in new[] { false, true })
            {
                var net = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(netType);
                if (steam) tunnel.SetValue(net, System.Runtime.Serialization.FormatterServices.GetUninitializedObject(tunnel.FieldType));
                void Set(string property, string value)
                {
                    var p = netType.GetProperty(property);
                    p.SetValue(net, System.Enum.Parse(p.PropertyType, value));
                }
                bool Gate(string name) => (bool)gateway.GetMethod(name).Invoke(null, new[] { net });
                Assert((bool)netType.GetProperty("OverSteam").GetValue(net) == steam, "wrong simulated transport");
                Set("State", "Connected");
                Set("Role", "Host");
                Assert(Gate("IsP2PHost") && !Gate("IsP2PClientOrDedicated"), "Classic host must retain native boat recovery");
                Set("Role", "Client");
                Assert(!Gate("IsP2PHost") && Gate("IsP2PClientOrDedicated"), "Classic guest must not recover host vessel locally");
                Set("State", "Handshaking");
                Assert(!Gate("IsGameplayConnected") && !Gate("IsP2PClientOrDedicated"), "Classic reconnect must wait for gameplay");
            }
            var recovery = asm.GetType("SailwindCoop.Sync.RecoveryPatches", true);
            var pending = recovery.GetField("_pendingDedicatedRequestId", Hidden);
            var resolved = recovery.GetField("_dedicatedBoatResolved", Hidden);
            var notify = recovery.GetMethod("NotifyDedicatedRecoveryResolved", Hidden);
            pending.SetValue(null, 37u);
            foreach (uint other in new[] { 0u, 36u, 0x80000025u })
                notify.Invoke(null, new object[] { other });
            Assert(!(bool)resolved.GetValue(null) && (uint)pending.GetValue(null) == 37u,
                "broadcast, unrelated or admin receipt completed a pending player recovery");
            notify.Invoke(null, new object[] { 37u });
            Assert((bool)resolved.GetValue(null) && (uint)pending.GetValue(null) == 0u,
                "only our receipt should consume the outstanding recovery");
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

            var controller = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
            foreach (string start in new[] { "StartHostSession", "StartStandaloneBubbleWorldSession", "StartEmbeddedBubbleHostSession" })
                Assert(Find("CoopBehaviour", start).Body.Instructions.Where(i => i.Operand is MethodReference)
                    .All(i => ((MethodReference)i.Operand).Name == "Notice"),
                    start + " must refuse without starting a transport or touching a save");
            foreach (string start in new[] { "StartHost", "StartClient", "StartSteamHost", "StartSteamClient" })
            {
                Assert(Find("CoopNet", start).IsPrivate, "retired peer transport must not be a public session entry: " + start);
                Assert(!controller.Methods.Any(m => m.HasBody && Calls(m, "CoopNet", start)),
                    "the player session must not dial the peer transport: " + start);
            }
            Assert(Calls(Find("CoopMenuUI", "JoinUniversal"), "CoopBehaviour", "StartDedicatedClientSession") &&
                Calls(Find("CoopBehaviour", "ConnectReconnectDirect"), "CoopBehaviour", "StartDedicatedClientSessionCore") &&
                Calls(Find("CoopBehaviour", "RetryJoin"), "CoopBehaviour", "StartDedicatedClientSession") &&
                !Calls(Find("CoopBehaviour", "TickSteamJoin"), "CoopBehaviour", "StartSteamClientSession"),
                "manual join, reconnect, failed retry and Steam invites have a single Dedicated route");
            var config = plugin.MainModule.Types.Single(t => t.Name == "CoopConfig");
            foreach (string retired in new[] { "SharedWallet", "DiceStakes", "KnockdownByItems", "CatchThrownItems" })
                Assert(config.Fields.All(f => f.Name != retired), retired + " must not select a local multiplayer rule");

            var tiltPreference = config.Fields.Single(f => f.Name == "ReduceKnockdownCameraMotion");
            var cameraEffect = Find("PlayerKnockdown", "Show");
            Assert(cameraEffect.Body.Instructions.Any(i => i.Operand is FieldReference f && f.FullName == tiltPreference.FullName) &&
                !plugin.MainModule.Types.Where(t => t != config).SelectMany(t => t.Methods)
                    .Any(m => m.HasBody && m != cameraEffect && m.Body.Instructions
                        .Any(i => i.Operand is FieldReference f && f.FullName == tiltPreference.FullName)),
                "the accessibility preference may change only the local rendering of a knockdown");
            Assert(Calls(Find("PlayerKnockdown", "Tick"), "SessionGateway", "IsConnected") &&
                Calls(Find("ItemCatchSync", "CanCatchNow"), "CoopBehaviour", "get_PlayingCoop"),
                "falling and catching must stay in the existing connected gameplay path");
            Assert(Calls(Find("WalletSync", "OnWalletState"), "WalletSync", "ApplyDedicatedSnapshot") &&
                Calls(Find("CoopMenuUI", "Snapshot"), "WalletSync", "get_Shared") &&
                controller.Methods.Where(m => m.HasBody).All(m => !Calls(m, "WalletSync", "OnWalletDelta")),
                "Dedicated owns its wallet policy and the menu cannot change that policy locally");
            Assert(Calls(Find("RecoveryPatches", "get_Client"), "SessionGateway", "IsP2PClientOrDedicated") &&
                Calls(Find("RecoveryPatches", "get_HostWithCrew"), "SessionGateway", "IsP2PHost") &&
                Calls(Find("RecoveryPatches", "get_InSession"), "SessionGateway", "IsGameplayConnected") &&
                Calls(Find("BoatTeleport", "TickTargetBoat"), "BoatTeleport", "JoinReadyDeck") &&
                Calls(Find("PlayerSync", "SendLocalPose"), "BoatTeleport", "get_JoiningCrewVessel") &&
                Calls(Find("DebugPanel", "RequestAdminTeleport"), "LocalEmbark", "Hull") &&
                !Calls(Find("DebugPanel", "RequestAdminTeleport"), "RecoveryPatches", "DebugPrepareTeleport") &&
                Calls(Find("DebugPanel", "CompleteAdminTeleport"), "RecoveryPatches", "DebugPrepareTeleport"),
                "Classic host/guest recovery separation and confirmed-only Dedicated join/teleport wiring");
            Assert(Calls(Find("CoopMenuUI", "JoinFriend"), "CoopMenuUI", "TryResolveSteamFriend") &&
                Calls(Find("CoopMenuUI", "TryResolveSteamFriend"), "SteamJoinLink", "TryResolveFriend"),
                "the shared action must check compatibility, not just the rendered button");
            Assert(Calls(Find("GameMenuUI", "RefreshPausePage"), "CoopBehaviour", "DedicatedAdminStatus") &&
                Calls(Find("CoopMenuUI", "Snapshot"), "CoopBehaviour", "DedicatedAdminStatus") &&
                Calls(Find("DedicatedClientSession", "HandleWorldAdminReply"), "DedicatedAdminReplyHistory", "CompleteCommand"),
                "F8 and native pause menus must use live request state from the ordered reply");
            Assert(Calls(Find("CoopReport", "Build"), "CoopReport", "ActiveProtocolVersion") &&
                Calls(Find("WaterDump", "Write"), "CoopReport", "ActiveProtocolVersion") &&
                Calls(Find("CoopReport", "ActiveProtocolVersion"), "Protocol", "VersionForHost"),
                "both reports must use the active mode rather than always reporting Dedicated");
        }
    }
}
