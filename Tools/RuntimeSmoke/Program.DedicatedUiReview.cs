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
        Assert(SteamJoinLink.TryResolveFriend(true, true, false, FriendId, "", 0, out var local) &&
            local.HostSteamId == FriendId && local.Kind == JoinLinkTargetKind.SteamPeer,
            "an ordinary compatible Classic Steam friend must remain joinable");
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
